using UnityEngine;
using UnityEngine.Rendering;
using System.Collections.Generic;

namespace GPUFoliage
{
    /// <summary>
    /// Unified vegetation renderer: grass (multiple types), ivy (wall-climbing), flowers (with color tinting).
    /// GPU-instanced with spatial chunking, frustum + distance culling.
    /// Supports brush, path, polygon, and procedural placement modes.
    /// </summary>
    [ExecuteAlways]
    public class GrassSystem : MonoBehaviour
    {
        // ─── Vegetation Profile ───

        public enum VegetationType { Grass, Ivy, Flower }

        [System.Serializable]
        public class VegetationProfile
        {
            public string name = "New Profile";
            public VegetationType type = VegetationType.Grass;
            public Mesh mesh;
            public Material material;

            [Header("Scale")]
            [Range(1f, 100f)]
            public float baseScale = 20f;
            [Range(0.3f, 5f)]
            public float minScale = 0.7f;
            [Range(0.5f, 5f)]
            public float maxScale = 1.4f;

            [Header("Placement")]
            [Tooltip("For Ivy: max wall angle from vertical (0=perfectly vertical only). For Grass/Flower: max ground slope.")]
            [Range(0f, 60f)]
            public float maxSlopeAngle = 45f;
            [Tooltip("Embed depth into surface (useful for ivy)")]
            [Range(-0.5f, 0.5f)]
            public float surfaceOffset = 0f;
            [Tooltip("Align mesh rotation to surface normal")]
            public bool alignToSurface = false;

            [Header("Flower Colors (Flower type only)")]
            [Tooltip("Enable random color tinting (use white/grey base texture)")]
            public bool randomColorTint = false;
            public Color[] flowerPalette = new Color[]
            {
                new Color(1f, 0.3f, 0.35f),   // Red
                new Color(1f, 0.85f, 0.2f),    // Yellow
                new Color(0.6f, 0.3f, 0.9f),   // Purple
                new Color(1f, 0.55f, 0.7f),    // Pink
                new Color(0.3f, 0.7f, 1f),     // Blue
                new Color(1f, 0.65f, 0.2f),    // Orange
                Color.white                     // White
            };
        }

        [Header("Profiles")]
        public List<VegetationProfile> profiles = new List<VegetationProfile>();
        [Tooltip("Index of the currently active profile for painting")]
        public int activeProfileIndex = 0;

        [Header("Brush Settings")]
        [Range(0.5f, 20f)]
        public float brushRadius = 3f;
        [Range(1, 30)]
        public int brushDensity = 8;

        [Header("Fill Settings")]
        [Range(0.2f, 5f)]
        public float fillSpacing = 0.8f;
        [Range(0.5f, 20f)]
        public float pathWidth = 4f;

        [Header("LOD")]
        public float maxRenderDistance = 500f;
        [Tooltip("Distance at which density starts reducing (skip every other instance)")]
        public float lodMidDistance = 50f;
        [Tooltip("Distance at which density is further reduced (skip 3/4 instances)")]
        public float lodFarDistance = 90f;
        [Tooltip("Show LOD debug stats on screen")]
        public bool showLODStats = false;

        // LOD runtime stats
        int _lodNearCount, _lodMidCount, _lodFarCount, _lodCulledCount, _lodDrawCalls;

        [Header("Editor Debug")]
        [Tooltip("Show lightweight debug markers instead of full grass rendering in edit mode")]
        public bool editModeDebugView = false;
        [Tooltip("Max instances shown in debug view (sampled evenly)")]
        [Range(1000, 100000)]
        public int debugViewMaxInstances = 20000;

        [Header("Budget")]
        [Tooltip("Maximum total instances. Placement stops when reached.")]
        public int maxInstanceBudget = 50000;

        [Header("Procedural Fill")]
        public Vector3 proceduralCenter;
        [Range(1f, 500f)]
        public float proceduralRadius = 50f;
        public LayerMask proceduralGroundMask = ~0;
        [Range(0.2f, 5f)]
        public float proceduralSpacing = 0.8f;
        public bool showDebugGizmos = true;

        // ─── Terrain Masks ───

        [System.Serializable]
        public class TerrainMaskZone
        {
            public bool isExclusion; // true = no grass here, false = grass allowed here
            public Vector3 center;
            public float radius;
        }

        [System.Serializable]
        public class TerrainMaskEntry
        {
            public Terrain terrain;
            public List<TerrainMaskZone> zones = new List<TerrainMaskZone>();
        }

        [Header("Terrain Masks")]
        public List<TerrainMaskEntry> terrainMaskEntries = new List<TerrainMaskEntry>();

        [Header("Instance Data")]
        [SerializeField, HideInInspector]
        public List<VegInstance> instances = new List<VegInstance>();

        // ─── Instance Data ───

        [System.Serializable]
        public struct VegInstance
        {
            public Vector3 position;
            public Vector3 normal;       // Surface normal (for ivy alignment)
            public float rotationY;
            public float scale;
            public int profileIndex;
            public Color32 colorTint;    // For flowers; white = no tint (Color32 = 4 bytes vs Color = 16 bytes)
        }

        // ─── Rendering Data ───

        const float CHUNK_SIZE = 30f;
        const int BATCH_SIZE = 1023;
        const float HASH_CELL = 0.5f;

        HashSet<long> occupiedCells = new HashSet<long>();

        // Per-profile, per-chunk render batches
        class ProfileChunkData
        {
            public Bounds bounds;
            public List<Matrix4x4[]> batches = new List<Matrix4x4[]>();
            public List<MaterialPropertyBlock[]> propBlocks = new List<MaterialPropertyBlock[]>();
        }

        bool _loggedFirstRender;
        // Tracks cameras we've already logged in play mode so every unique camera gets one log entry
        [System.NonSerialized] readonly HashSet<int> _loggedCameraIds = new HashSet<int>();

        // Debug rendering (edit mode)
        [System.NonSerialized] Material _debugMat;
        [System.NonSerialized] Mesh _debugMesh;
        [System.NonSerialized] List<Matrix4x4[]> _debugBatches;
        [System.NonSerialized] bool _debugBatchesDirty = true;

        // profileIndex -> chunkKey -> chunk data
        readonly Dictionary<int, Dictionary<Vector2Int, ProfileChunkData>> profileChunks
            = new Dictionary<int, Dictionary<Vector2Int, ProfileChunkData>>();

        /// <summary>Number of profile groups with built render batches. 0 means RebuildBatches hasn't run or instances are empty.</summary>
        public int profileChunks_Count => profileChunks.Count;

        static readonly int ColorPropID            = Shader.PropertyToID("_InstanceColor");
        static readonly int MaxDrawDistancePropID   = Shader.PropertyToID("_MaxDrawDistance");
        static readonly int FadeStartDistancePropID = Shader.PropertyToID("_FadeStartDistance");
        static readonly int GrassSunDirID           = Shader.PropertyToID("_GrassSunDirection");
        static readonly int GrassSunColorID         = Shader.PropertyToID("_GrassSunColor");
        [System.NonSerialized] float _syncedRenderDist = -1f;

        // ─── Lifecycle ───

        void OnEnable()
        {
            foreach (var p in profiles)
                if (p.material != null && !p.material.enableInstancing)
                    p.material.enableInstancing = true;

            // Prevent duplicate callback registration
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            SyncDrawDistances();
            RebuildSpatialHash();
            RebuildBatches();
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            if (_debugMat != null) { DestroyImmediate(_debugMat); _debugMat = null; }
            if (_debugMesh != null) { DestroyImmediate(_debugMesh); _debugMesh = null; }
        }

        /// <summary>
        /// Call after externally modifying instances to ensure rendering is active.
        /// Re-registers the camera callback, enables instancing on materials, and rebuilds batches.
        /// </summary>
        public void ForceEnsureRendering()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;

            foreach (var p in profiles)
                if (p.material != null && !p.material.enableInstancing)
                    p.material.enableInstancing = true;

            RebuildSpatialHash();
            RebuildBatches();

            Debug.Log($"[GrassSystem] ForceEnsureRendering: {instances.Count} instances, " +
                      $"{profileChunks.Count} profile groups, maxRenderDistance={maxRenderDistance}");
        }

        // Sets _GrassSunDirection/_GrassSunColor globals from the scene directional light so the
        // ForwardOnly pass has valid lighting without depending on HDRP's _DirectionalLightDatas
        // structured buffer (which is not guaranteed to be bound for Graphics.DrawMeshInstanced).
        void SetupSunGlobals()
        {
            var sun = RenderSettings.sun;
            if (sun != null)
            {
                Shader.SetGlobalVector(GrassSunDirID, -sun.transform.forward);
                Shader.SetGlobalVector(GrassSunColorID, new Vector4(
                    sun.color.r * sun.intensity,
                    sun.color.g * sun.intensity,
                    sun.color.b * sun.intensity, 1f));
            }
            else
            {
                Vector3 d = new Vector3(0.3f, 1f, 0.5f).normalized;
                Shader.SetGlobalVector(GrassSunDirID,   new Vector4(d.x, d.y, d.z, 0f));
                Shader.SetGlobalVector(GrassSunColorID, new Vector4(1f, 0.95f, 0.8f, 1f));
            }
        }

        // Sets _MaxDrawDistance/_FadeStartDistance on every profile material AND on every
        // already-built prop block so the shader stops clipping grass beyond 120 m.
        public void SyncDrawDistances()
        {
            _syncedRenderDist = maxRenderDistance;
            float fadeStart = maxRenderDistance * 0.8f;

            foreach (var p in profiles)
            {
                if (p.material == null) continue;
                p.material.SetFloat(MaxDrawDistancePropID,   maxRenderDistance);
                p.material.SetFloat(FadeStartDistancePropID, fadeStart);
            }

            foreach (var pkvp in profileChunks)
                foreach (var chunk in pkvp.Value.Values)
                    for (int b = 0; b < chunk.propBlocks.Count; b++)
                        if (chunk.propBlocks[b] != null && chunk.propBlocks[b][0] != null)
                        {
                            chunk.propBlocks[b][0].SetFloat(MaxDrawDistancePropID,   maxRenderDistance);
                            chunk.propBlocks[b][0].SetFloat(FadeStartDistancePropID, fadeStart);
                        }
        }

        // ─── Spatial Hash ───

        void RebuildSpatialHash()
        {
            occupiedCells = new HashSet<long>(instances.Count);
            for (int i = 0; i < instances.Count; i++)
                occupiedCells.Add(SpatialKey(instances[i].position));
        }

        static long SpatialKey(Vector3 pos)
        {
            int cx = Mathf.FloorToInt(pos.x / HASH_CELL);
            int cz = Mathf.FloorToInt(pos.z / HASH_CELL);
            return ((long)cx << 32) | (uint)cz;
        }

        static long SpatialKey(Vector3 pos, float cellSize)
        {
            float safeCell = Mathf.Max(0.05f, cellSize);
            int cx = Mathf.FloorToInt(pos.x / safeCell);
            int cz = Mathf.FloorToInt(pos.z / safeCell);
            return ((long)cx << 32) | (uint)cz;
        }

        bool TryOccupy(Vector3 pos)
        {
            if (occupiedCells == null) RebuildSpatialHash();
            long key = SpatialKey(pos);
            if (occupiedCells.Contains(key))
                return false;
            occupiedCells.Add(key);
            return true;
        }

        bool TryOccupy(Vector3 pos, float cellSize)
        {
            if (occupiedCells == null) RebuildSpatialHash();
            long key = SpatialKey(pos, cellSize);
            if (occupiedCells.Contains(key))
                return false;
            occupiedCells.Add(key);
            return true;
        }

        static Vector2Int ChunkKey(Vector3 pos)
        {
            return new Vector2Int(
                Mathf.FloorToInt(pos.x / CHUNK_SIZE),
                Mathf.FloorToInt(pos.z / CHUNK_SIZE)
            );
        }

        // ─── Batch Building ───

        public void RebuildBatches()
        {
            _debugBatchesDirty = true;
            profileChunks.Clear();
            if (instances == null || instances.Count == 0) return;

            // Bin instances by profile -> chunk
            var bins = new Dictionary<int, Dictionary<Vector2Int, List<int>>>();

            for (int i = 0; i < instances.Count; i++)
            {
                var inst = instances[i];
                int pi = inst.profileIndex;
                if (pi < 0 || pi >= profiles.Count) continue;

                if (!bins.TryGetValue(pi, out var chunkMap))
                {
                    chunkMap = new Dictionary<Vector2Int, List<int>>();
                    bins[pi] = chunkMap;
                }

                var key = ChunkKey(inst.position);
                if (!chunkMap.TryGetValue(key, out var idxList))
                {
                    idxList = new List<int>();
                    chunkMap[key] = idxList;
                }
                idxList.Add(i);
            }

            // Build matrices + property blocks per bin
            foreach (var profileKvp in bins)
            {
                int pi = profileKvp.Key;
                var profile = profiles[pi];
                if (profile.mesh == null || profile.material == null) continue;

                float meshYOffset = -profile.mesh.bounds.min.y;
                bool needsColor = profile.randomColorTint;

                var chunkDict = new Dictionary<Vector2Int, ProfileChunkData>();

                foreach (var chunkKvp in profileKvp.Value)
                {
                    var cKey = chunkKvp.Key;
                    var idxList = chunkKvp.Value;

                    float cx = (cKey.x + 0.5f) * CHUNK_SIZE;
                    float cz = (cKey.y + 0.5f) * CHUNK_SIZE;

                    // Compute actual Y extent so frustum culling works on tall terrain
                    float minY = float.MaxValue, maxY = float.MinValue;
                    for (int ii = 0; ii < idxList.Count; ii++)
                    {
                        float y = instances[idxList[ii]].position.y;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                    const float kGrassPad = 15f; // account for grass mesh height above pivot
                    float bCenterY = (minY + maxY) * 0.5f + kGrassPad * 0.5f;
                    float bHeight  = Mathf.Max(maxY - minY + kGrassPad * 2f, 10f);

                    var chunk = new ProfileChunkData
                    {
                        bounds = new Bounds(
                            new Vector3(cx, bCenterY, cz),
                            new Vector3(CHUNK_SIZE, bHeight, CHUNK_SIZE)
                        )
                    };

                    // Build matrices
                    var matrices = new List<Matrix4x4>(idxList.Count);
                    var colors = needsColor ? new List<Vector4>(idxList.Count) : null;

                    for (int ii = 0; ii < idxList.Count; ii++)
                    {
                        var inst = instances[idxList[ii]];
                        float safeInstanceScale = GetSafeInstanceScale(profile, inst.scale);
                        float s = safeInstanceScale * profile.baseScale;

                        Quaternion rot;
                        Vector3 pos;

                        if (profile.type == VegetationType.Ivy && profile.alignToSurface)
                        {
                            rot = Quaternion.LookRotation(inst.normal) * Quaternion.Euler(90, inst.rotationY, 0);
                            pos = inst.position + inst.normal * profile.surfaceOffset;
                        }
                        else if (profile.alignToSurface && inst.normal != Vector3.zero)
                        {
                            rot = Quaternion.FromToRotation(Vector3.up, inst.normal) * Quaternion.Euler(0, inst.rotationY, 0);
                            pos = inst.position + Vector3.up * (meshYOffset * s) + inst.normal * profile.surfaceOffset;
                        }
                        else
                        {
                            rot = Quaternion.Euler(0f, inst.rotationY, 0f);
                            pos = inst.position + Vector3.up * (meshYOffset * s);
                        }

                        matrices.Add(Matrix4x4.TRS(pos, rot, new Vector3(s, s, s)));
                        if (colors != null)
                            colors.Add((Color)inst.colorTint);
                    }

                    // Split into 1023-max batches
                    for (int start = 0; start < matrices.Count; start += BATCH_SIZE)
                    {
                        int count = Mathf.Min(BATCH_SIZE, matrices.Count - start);
                        var batch = new Matrix4x4[count];
                        matrices.CopyTo(start, batch, 0, count);
                        chunk.batches.Add(batch);

                        // Always create a prop block — distance uniforms must override the
                        // 120-unit default baked into the .mat files, otherwise the shader
                        // clips every vertex beyond 120 m from the camera.
                        var block = new MaterialPropertyBlock();
                        block.SetFloat(MaxDrawDistancePropID,   maxRenderDistance);
                        block.SetFloat(FadeStartDistancePropID, maxRenderDistance * 0.8f);

                        if (colors != null)
                        {
                            var batchColors = new Vector4[count];
                            colors.CopyTo(start, batchColors, 0, count);
                            block.SetVectorArray(ColorPropID, batchColors);
                        }

                        chunk.propBlocks.Add(new[] { block });
                    }

                    chunkDict[cKey] = chunk;
                }

                profileChunks[pi] = chunkDict;
            }

            int totalChunks = 0, totalBatches = 0;
            foreach (var pd in profileChunks.Values)
                foreach (var cd in pd.Values)
                {
                    totalChunks++;
                    totalBatches += cd.batches.Count;
                }
            Debug.Log($"[GrassSystem] RebuildBatches: {instances.Count} instances -> {profileChunks.Count} profiles, {totalChunks} chunks, {totalBatches} batches");

            _loggedFirstRender = false;
            _loggedCameraIds.Clear();
        }

        // ─── Rendering ───

        void OnBeginCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (instances.Count == 0 || cam == null) return;

            // Skip cameras that are never the player's game view
            if (cam.cameraType == CameraType.Preview)    return;
            if (cam.cameraType == CameraType.Reflection) return;

            // Keep shader draw distance in sync with our C# maxRenderDistance.
            if (_syncedRenderDist != maxRenderDistance) SyncDrawDistances();

            SetupSunGlobals();

            if (editModeDebugView && !Application.isPlaying)
            {
                RenderDebugView(cam);
                return;
            }

            if (profileChunks.Count == 0) return;

            Vector3 camPos = cam.transform.position;
            float maxDist2 = maxRenderDistance * maxRenderDistance;
            Plane[] frustum = GeometryUtility.CalculateFrustumPlanes(cam);

            _lodNearCount = 0; _lodMidCount = 0; _lodFarCount = 0; _lodCulledCount = 0; _lodDrawCalls = 0;

            Shader.SetGlobalFloat("_LODMidDistance", lodMidDistance);

            // Log each unique camera once so the user can see ALL cameras that fire this callback
            int camId = cam.GetInstanceID();
            if (!_loggedCameraIds.Contains(camId))
            {
                _loggedCameraIds.Add(camId);
                int visChunks = 0, distCulled = 0, frustCulled = 0, drawCalls = 0;
                float nearestChunkDist = float.MaxValue;
                foreach (var pKvp in profileChunks)
                    foreach (var cKvp in pKvp.Value)
                    {
                        Vector3 cc = cKvp.Value.bounds.center;
                        float ddx = cc.x - camPos.x, ddz = cc.z - camPos.z;
                        float d2 = ddx * ddx + ddz * ddz;
                        if (d2 < nearestChunkDist) nearestChunkDist = d2;
                        if (d2 > maxDist2) { distCulled++; continue; }
                        if (!GeometryUtility.TestPlanesAABB(frustum, cKvp.Value.bounds)) { frustCulled++; continue; }
                        visChunks++;
                        drawCalls += cKvp.Value.batches.Count;
                    }
                nearestChunkDist = Mathf.Sqrt(nearestChunkDist);
                Debug.Log($"[GrassSystem] OnBeginCamera: cam={cam.name} type={cam.cameraType} tag={cam.tag} " +
                          $"pos={camPos:F1} maxRenderDist={maxRenderDistance:F1} " +
                          $"visible={visChunks} distCulled={distCulled} frustCulled={frustCulled} " +
                          $"drawCalls={drawCalls} nearestChunk={nearestChunkDist:F1}");
            }

            foreach (var profileKvp in profileChunks)
            {
                int pi = profileKvp.Key;
                if (pi < 0 || pi >= profiles.Count) continue;
                var profile = profiles[pi];
                if (profile.mesh == null || profile.material == null) continue;

                foreach (var chunk in profileKvp.Value.Values)
                {
                    Vector3 cc = chunk.bounds.center;
                    float dx = cc.x - camPos.x;
                    float dz = cc.z - camPos.z;
                    float chunkDist2 = dx * dx + dz * dz;
                    if (chunkDist2 > maxDist2) { _lodCulledCount++; continue; }
                    if (!GeometryUtility.TestPlanesAABB(frustum, chunk.bounds)) { _lodCulledCount++; continue; }

                    float chunkDist = Mathf.Sqrt(chunkDist2);

                    int batchStride = 1;
                    if (chunkDist > lodFarDistance)
                    {
                        batchStride = 4;
                        _lodFarCount++;
                    }
                    else if (chunkDist > lodMidDistance)
                    {
                        batchStride = 2;
                        _lodMidCount++;
                    }
                    else
                    {
                        _lodNearCount++;
                    }

                    for (int b = 0; b < chunk.batches.Count; b += batchStride)
                    {
                        var propBlock = chunk.propBlocks[b] != null ? chunk.propBlocks[b][0] : null;
                        var rp = new RenderParams(profile.material)
                        {
                            matProps          = propBlock,
                            shadowCastingMode = ShadowCastingMode.On,
                            receiveShadows    = true,
                            worldBounds       = chunk.bounds  // required for HDRP render graph scheduling
                        };
                        Graphics.RenderMeshInstanced(rp, profile.mesh, 0,
                            chunk.batches[b], chunk.batches[b].Length);
                        _lodDrawCalls++;
                    }
                }
            }
        }

        // ─── Debug Rendering (Edit Mode) ───

        void EnsureDebugResources()
        {
            if (_debugMat == null)
            {
                // Try HDRP first, then URP, then legacy fallback
                var shader = Shader.Find("HDRP/Unlit");
                if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (shader == null) shader = Shader.Find("Unlit/Color");
                if (shader == null) shader = Shader.Find("Hidden/InternalErrorShader");
                _debugMat = new Material(shader);
                _debugMat.SetColor("_BaseColor", new Color(0.3f, 0.85f, 0.3f, 1f));
                _debugMat.color = new Color(0.3f, 0.85f, 0.3f, 1f);
                _debugMat.enableInstancing = true;
            }
            if (_debugMesh == null)
            {
                _debugMesh = new Mesh { name = "GrassDebugMarker" };
                _debugMesh.vertices = new[]
                {
                    new Vector3(-0.3f, 0, 0), new Vector3(0.3f, 0, 0),
                    new Vector3(0.3f, 1f, 0), new Vector3(-0.3f, 1f, 0)
                };
                _debugMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
                _debugMesh.RecalculateNormals();
                _debugMesh.RecalculateBounds();
            }
        }

        void RebuildDebugBatches()
        {
            _debugBatchesDirty = false;
            EnsureDebugResources();

            int total = instances.Count;
            if (total == 0) { _debugBatches = null; return; }

            int maxShow = Mathf.Min(total, debugViewMaxInstances);
            int stride = Mathf.Max(1, Mathf.CeilToInt((float)total / maxShow));

            var matrices = new List<Matrix4x4>(maxShow);
            for (int i = 0; i < total && matrices.Count < maxShow; i += stride)
            {
                var inst = instances[i];
                float s = 0.5f;
                int pi = inst.profileIndex;
                if (pi >= 0 && pi < profiles.Count)
                    s = Mathf.Clamp(profiles[pi].baseScale * 0.015f, 0.2f, 1.5f);

                matrices.Add(Matrix4x4.TRS(
                    inst.position + Vector3.up * s * 0.4f,
                    Quaternion.Euler(0, inst.rotationY, 0),
                    new Vector3(s, s, s)
                ));
            }

            _debugBatches = new List<Matrix4x4[]>();
            for (int i = 0; i < matrices.Count; i += BATCH_SIZE)
            {
                int count = Mathf.Min(BATCH_SIZE, matrices.Count - i);
                var batch = new Matrix4x4[count];
                matrices.CopyTo(i, batch, 0, count);
                _debugBatches.Add(batch);
            }
        }

        void RenderDebugView(Camera cam)
        {
            if (_debugBatchesDirty || _debugBatches == null)
                RebuildDebugBatches();
            if (_debugBatches == null || _debugBatches.Count == 0) return;

            for (int i = 0; i < _debugBatches.Count; i++)
            {
                Graphics.DrawMeshInstanced(
                    _debugMesh, 0, _debugMat,
                    _debugBatches[i], _debugBatches[i].Length,
                    null, ShadowCastingMode.Off, false
                );
            }
        }

        // ─── Incremental Placement API ───

        public int InstanceBudgetRemaining => Mathf.Max(0, maxInstanceBudget - instances.Count);

        /// <summary>
        /// Add a single instance without rebuilding batches.
        /// Call FinalizePlacement() when done with bulk additions.
        /// </summary>
        public bool TryAddInstance(Vector3 position, Vector3 normal, float occupyCellSize = -1f)
        {
            if (instances.Count >= maxInstanceBudget) return false;
            var profile = ActiveProfile;
            if (profile == null) return false;

            bool occupied = occupyCellSize > 0f
                ? !TryOccupy(position, occupyCellSize)
                : !TryOccupy(position);
            if (occupied) return false;

            instances.Add(CreateInstance(position, normal, profile, activeProfileIndex));
            return true;
        }

        /// <summary>
        /// Rebuild render batches after bulk TryAddInstance calls.
        /// </summary>
        public void FinalizePlacement()
        {
            RebuildBatches();
            SyncDrawDistances();
            // Release the occupancy hash after a bulk fill — it will be lazily rebuilt
            // on the next painting operation, freeing memory between sessions.
            occupiedCells = null;
        }

        // ─── Active Profile Helper ───

        public VegetationProfile ActiveProfile =>
            (activeProfileIndex >= 0 && activeProfileIndex < profiles.Count)
            ? profiles[activeProfileIndex]
            : null;

        static float GetSafeMinScale(VegetationProfile profile)
        {
            if (profile == null) return 0.5f;
            return profile.minScale > 0.001f ? profile.minScale : 0.8f;
        }

        static float GetSafeMaxScale(VegetationProfile profile)
        {
            if (profile == null) return 1.2f;
            float minScale = GetSafeMinScale(profile);
            if (profile.maxScale > 0.001f)
                return Mathf.Max(profile.maxScale, minScale);
            return Mathf.Max(1.2f, minScale);
        }

        static float GetSafeInstanceScale(VegetationProfile profile, float instanceScale)
        {
            float minScale = GetSafeMinScale(profile);
            float maxScale = GetSafeMaxScale(profile);
            if (instanceScale <= 0.001f) return minScale;
            return Mathf.Clamp(instanceScale, minScale, maxScale);
        }

        VegInstance CreateInstance(Vector3 position, Vector3 normal, VegetationProfile profile, int profileIdx)
        {
            Color tint = Color.white;
            if (profile.randomColorTint && profile.flowerPalette != null && profile.flowerPalette.Length > 0)
                tint = profile.flowerPalette[Random.Range(0, profile.flowerPalette.Length)];

            return new VegInstance
            {
                position = position,
                normal = normal,
                rotationY = Random.Range(0f, 360f),
                scale = Random.Range(GetSafeMinScale(profile), GetSafeMaxScale(profile)),
                profileIndex = profileIdx,
                colorTint = (Color32)tint
            };
        }

        // ─── Brush Painting ───

        public void PaintAt(Vector3 center, LayerMask groundMask)
        {
            var profile = ActiveProfile;
            if (profile == null || profile.mesh == null) return;

            bool isIvy = profile.type == VegetationType.Ivy;

            for (int i = 0; i < brushDensity; i++)
            {
                if (isIvy)
                {
                    Vector2 dir2D = Random.insideUnitCircle.normalized;
                    Vector3 origin = center + new Vector3(
                        Random.Range(-brushRadius, brushRadius),
                        Random.Range(-brushRadius, brushRadius),
                        Random.Range(-brushRadius, brushRadius)
                    );
                    Vector3 dir = new Vector3(dir2D.x, 0, dir2D.y);

                    if (Physics.Raycast(origin, dir, out RaycastHit hit, brushRadius * 2f, groundMask))
                    {
                        float wallAngle = Vector3.Angle(hit.normal, Vector3.up);
                        if (wallAngle < (90f - profile.maxSlopeAngle)) continue;
                        if (!TryOccupy(hit.point)) continue;
                        instances.Add(CreateInstance(hit.point, hit.normal, profile, activeProfileIndex));
                    }
                }
                else
                {
                    Vector2 offset = Random.insideUnitCircle * brushRadius;
                    Vector3 origin = center + new Vector3(offset.x, 50f, offset.y);

                    if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 200f, groundMask))
                    {
                        float slopeAngle = Vector3.Angle(hit.normal, Vector3.up);
                        if (slopeAngle > profile.maxSlopeAngle) continue;
                        if (!TryOccupy(hit.point)) continue;
                        instances.Add(CreateInstance(hit.point, hit.normal, profile, activeProfileIndex));
                    }
                }
            }
            RebuildBatches();
        }

        public void EraseAt(Vector3 center, float radius, int profileFilter = -1)
        {
            float r2 = radius * radius;
            instances.RemoveAll(inst =>
            {
                if (profileFilter >= 0 && inst.profileIndex != profileFilter) return false;
                float dx = inst.position.x - center.x;
                float dz = inst.position.z - center.z;
                float dy = inst.position.y - center.y;
                return (dx * dx + dy * dy + dz * dz) <= r2;
            });
            RebuildSpatialHash();
            RebuildBatches();
        }

        public void ClearAll(int profileFilter = -1)
        {
            if (profileFilter < 0)
                instances.Clear();
            else
                instances.RemoveAll(inst => inst.profileIndex == profileFilter);
            RebuildSpatialHash();
            RebuildBatches();
        }

        // ─── Terrain Mask Helpers ───

        public TerrainMaskEntry GetMaskEntry(Terrain terrain)
        {
            for (int i = 0; i < terrainMaskEntries.Count; i++)
                if (terrainMaskEntries[i].terrain == terrain)
                    return terrainMaskEntries[i];
            return null;
        }

        public TerrainMaskEntry GetOrCreateMaskEntry(Terrain terrain)
        {
            var entry = GetMaskEntry(terrain);
            if (entry != null) return entry;
            entry = new TerrainMaskEntry { terrain = terrain };
            terrainMaskEntries.Add(entry);
            return entry;
        }

        public bool IsPointAllowedByMask(Vector3 point, TerrainMaskEntry entry)
        {
            if (entry == null || entry.zones == null || entry.zones.Count == 0) return true;

            // Exclusion zones always block
            for (int i = 0; i < entry.zones.Count; i++)
            {
                var z = entry.zones[i];
                if (!z.isExclusion) continue;
                float dx = point.x - z.center.x, dz = point.z - z.center.z;
                if (dx * dx + dz * dz <= z.radius * z.radius) return false;
            }

            // If inclusion zones exist, point must be inside at least one
            bool hasInclusion = false;
            for (int i = 0; i < entry.zones.Count; i++)
                if (!entry.zones[i].isExclusion) { hasInclusion = true; break; }

            if (!hasInclusion) return true;

            for (int i = 0; i < entry.zones.Count; i++)
            {
                var z = entry.zones[i];
                if (z.isExclusion) continue;
                float dx = point.x - z.center.x, dz = point.z - z.center.z;
                if (dx * dx + dz * dz <= z.radius * z.radius) return true;
            }
            return false;
        }

        // ─── Path Stroke ───

        public int PaintAlongPath(Vector3[] path, LayerMask groundMask)
        {
            var profile = ActiveProfile;
            if (profile == null || path == null || path.Length < 2) return 0;
            if (occupiedCells == null) occupiedCells = new HashSet<long>();

            int added = 0;
            float halfW = pathWidth * 0.5f;
            float spacing = fillSpacing;

            for (int seg = 0; seg < path.Length - 1; seg++)
            {
                Vector3 a = path[seg], b = path[seg + 1];
                Vector3 dir = b - a;
                float segLen = dir.magnitude;
                if (segLen < 0.01f) continue;
                dir /= segLen;

                Vector3 perp = Vector3.Cross(dir, Vector3.up).normalized;
                int lengthSteps = Mathf.CeilToInt(segLen / spacing);
                int widthSteps = Mathf.Max(1, Mathf.CeilToInt(pathWidth / spacing));

                for (int li = 0; li <= lengthSteps; li++)
                {
                    float lt = (float)li / lengthSteps;
                    Vector3 center = Vector3.Lerp(a, b, lt);
                    float rowOffset = (li % 2 == 0) ? 0f : 0.5f;

                    for (int wi = -widthSteps; wi <= widthSteps; wi++)
                    {
                        float wt = ((float)wi / widthSteps + rowOffset) * halfW;
                        float jx = Random.Range(-spacing * 0.5f, spacing * 0.5f);
                        float jz = Random.Range(-spacing * 0.5f, spacing * 0.5f);
                        Vector3 pos = center + perp * wt + dir * jx + new Vector3(0, 0, jz);

                        Vector3 origin = new Vector3(pos.x, pos.y + 50f, pos.z);
                        if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 200f, groundMask))
                        {
                            float slopeAngle = Vector3.Angle(hit.normal, Vector3.up);
                            if (slopeAngle > profile.maxSlopeAngle) continue;
                            if (!TryOccupy(hit.point)) continue;
                            instances.Add(CreateInstance(hit.point, hit.normal, profile, activeProfileIndex));
                            added++;
                        }
                    }
                }
            }

            RebuildBatches();
            return added;
        }

        public int EraseAlongPath(Vector3[] path, int profileFilter = -1)
        {
            if (path == null || path.Length < 2) return 0;
            float halfW = pathWidth * 0.5f;
            float halfW2 = halfW * halfW;
            int before = instances.Count;

            instances.RemoveAll(inst =>
            {
                if (profileFilter >= 0 && inst.profileIndex != profileFilter) return false;
                for (int seg = 0; seg < path.Length - 1; seg++)
                    if (DistanceToSegmentSq(inst.position, path[seg], path[seg + 1]) <= halfW2)
                        return true;
                return false;
            });

            RebuildSpatialHash();
            RebuildBatches();
            return before - instances.Count;
        }

        // ─── Polygon Fill ───

        public int PaintInPolygon(Vector3[] polygon, LayerMask groundMask)
        {
            var profile = ActiveProfile;
            if (profile == null || polygon == null || polygon.Length < 3) return 0;
            if (instances.Count >= maxInstanceBudget) return 0;

            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            float maxY = float.MinValue;
            for (int i = 0; i < polygon.Length; i++)
            {
                minX = Mathf.Min(minX, polygon[i].x); maxX = Mathf.Max(maxX, polygon[i].x);
                minZ = Mathf.Min(minZ, polygon[i].z); maxZ = Mathf.Max(maxZ, polygon[i].z);
                maxY = Mathf.Max(maxY, polygon[i].y);
            }
            float castOriginY = maxY + 1000f;
            float castMaxDist = castOriginY + 200f;

            // Pre-estimate total grid points vs remaining budget so instances are
            // spread uniformly across the polygon rather than filling one edge densely.
            float spacing = fillSpacing;
            float rowHeight = spacing * 0.866f;
            float polyArea  = (maxX - minX) * (maxZ - minZ);
            float cellArea  = spacing * rowHeight;
            int   estimated = Mathf.Max(1, Mathf.RoundToInt(polyArea / cellArea));
            int   remaining = InstanceBudgetRemaining;
            float acceptRate = remaining >= estimated ? 1f : (float)remaining / estimated;

            int added = 0;
            int row = 0;

            for (float z = minZ; z <= maxZ; z += rowHeight)
            {
                float xOffset = (row % 2 == 0) ? 0f : spacing * 0.5f;
                row++;

                for (float x = minX + xOffset; x <= maxX; x += spacing)
                {
                    if (instances.Count >= maxInstanceBudget) goto done;

                    // Uniform subsampling so budget is spread across the whole polygon
                    if (acceptRate < 0.9999f && Random.value > acceptRate) continue;

                    float jx = x + Random.Range(-spacing * 0.5f, spacing * 0.5f);
                    float jz = z + Random.Range(-spacing * 0.5f, spacing * 0.5f);
                    if (!PointInPolygon2D(jx, jz, polygon)) continue;

                    Vector3 origin = new Vector3(jx, castOriginY, jz);
                    if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, castMaxDist, groundMask))
                    {
                        float slopeAngle = Vector3.Angle(hit.normal, Vector3.up);
                        if (slopeAngle > profile.maxSlopeAngle) continue;
                        if (!TryOccupy(hit.point)) continue;
                        instances.Add(CreateInstance(hit.point, hit.normal, profile, activeProfileIndex));
                        added++;
                    }
                }
            }
            done:
            RebuildBatches();
            return added;
        }

        public int PaintOnTerrain(Terrain terrain, Vector3[] polygon = null, TerrainMaskEntry maskEntry = null)
        {
            var profile = ActiveProfile;
            if (profile == null || terrain == null || terrain.terrainData == null) return 0;

            Vector3 terrainPos = terrain.transform.position;
            Vector3 terrainSize = terrain.terrainData.size;

            float minX = terrainPos.x, maxX = terrainPos.x + terrainSize.x;
            float minZ = terrainPos.z, maxZ = terrainPos.z + terrainSize.z;

            if (polygon != null && polygon.Length >= 3)
            {
                minX = float.MaxValue; maxX = float.MinValue;
                minZ = float.MaxValue; maxZ = float.MinValue;
                for (int i = 0; i < polygon.Length; i++)
                {
                    minX = Mathf.Min(minX, polygon[i].x); maxX = Mathf.Max(maxX, polygon[i].x);
                    minZ = Mathf.Min(minZ, polygon[i].z); maxZ = Mathf.Max(maxZ, polygon[i].z);
                }
            }

            int added = 0;
            float spacing = fillSpacing;
            float rowHeight = spacing * 0.866f;
            float jitter = spacing * 0.18f;
            float occupyCellSize = spacing * 0.7f;
            int row = 0;

            for (float z = minZ; z <= maxZ; z += rowHeight)
            {
                if (instances.Count >= maxInstanceBudget) break;
                float xOffset = (row % 2 == 0) ? 0f : spacing * 0.5f;
                row++;

                for (float x = minX + xOffset; x <= maxX; x += spacing)
                {
                    float jx = x + Random.Range(-jitter, jitter);
                    float jz = z + Random.Range(-jitter, jitter);

                    if (jx < terrainPos.x || jx > terrainPos.x + terrainSize.x ||
                        jz < terrainPos.z || jz > terrainPos.z + terrainSize.z)
                        continue;

                    if (polygon != null && polygon.Length >= 3 && !PointInPolygon2D(jx, jz, polygon))
                        continue;

                    float normalizedX = Mathf.InverseLerp(terrainPos.x, terrainPos.x + terrainSize.x, jx);
                    float normalizedZ = Mathf.InverseLerp(terrainPos.z, terrainPos.z + terrainSize.z, jz);
                    Vector3 normal = terrain.terrainData.GetInterpolatedNormal(normalizedX, normalizedZ);
                    float slopeAngle = Vector3.Angle(normal, Vector3.up);
                    if (slopeAngle > profile.maxSlopeAngle) continue;

                    float y = terrain.SampleHeight(new Vector3(jx, terrainPos.y, jz)) + terrainPos.y;
                    Vector3 point = new Vector3(jx, y, jz);

                    if (maskEntry != null && !IsPointAllowedByMask(point, maskEntry)) continue;
                    if (!TryOccupy(point, occupyCellSize)) continue;
                    instances.Add(CreateInstance(point, normal, profile, activeProfileIndex));
                    added++;
                }
            }

            RebuildBatches();
            return added;
        }

        public int EraseInPolygon(Vector3[] polygon, int profileFilter = -1)
        {
            if (polygon == null || polygon.Length < 3) return 0;
            int before = instances.Count;
            instances.RemoveAll(inst =>
            {
                if (profileFilter >= 0 && inst.profileIndex != profileFilter) return false;
                return PointInPolygon2D(inst.position.x, inst.position.z, polygon);
            });
            RebuildSpatialHash();
            RebuildBatches();
            return before - instances.Count;
        }

        // ─── Procedural Fill ───

        public int ProceduralFill(Vector3 center, float radius, LayerMask groundMask, float spacing)
        {
            var profile = ActiveProfile;
            if (profile == null) return 0;

            int added = 0;
            float r2 = radius * radius;
            float rowHeight = spacing * 0.866f;
            int row = 0;

            for (float z = center.z - radius; z <= center.z + radius; z += rowHeight)
            {
                float xOffset = (row % 2 == 0) ? 0f : spacing * 0.5f;
                row++;

                for (float x = center.x - radius + xOffset; x <= center.x + radius; x += spacing)
                {
                    float jx = x + Random.Range(-spacing * 0.5f, spacing * 0.5f);
                    float jz = z + Random.Range(-spacing * 0.5f, spacing * 0.5f);

                    float dx = jx - center.x, dz = jz - center.z;
                    if (dx * dx + dz * dz > r2) continue;

                    Vector3 origin = new Vector3(jx, center.y + 1000f, jz);
                    if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, center.y + 1200f, groundMask))
                    {
                        float slopeAngle = Vector3.Angle(hit.normal, Vector3.up);
                        if (slopeAngle > profile.maxSlopeAngle) continue;
                        if (!TryOccupy(hit.point)) continue;
                        instances.Add(CreateInstance(hit.point, hit.normal, profile, activeProfileIndex));
                        added++;
                    }
                }
            }

            RebuildBatches();
            return added;
        }

        public int ProceduralErase(Vector3 center, float radius, int profileFilter = -1)
        {
            float r2 = radius * radius;
            int before = instances.Count;
            instances.RemoveAll(inst =>
            {
                if (profileFilter >= 0 && inst.profileIndex != profileFilter) return false;
                float dx = inst.position.x - center.x;
                float dz = inst.position.z - center.z;
                return (dx * dx + dz * dz) <= r2;
            });
            RebuildSpatialHash();
            RebuildBatches();
            return before - instances.Count;
        }

        // ─── Geometry Helpers ───

        static bool PointInPolygon2D(float px, float pz, Vector3[] poly)
        {
            bool inside = false;
            int j = poly.Length - 1;
            for (int i = 0; i < poly.Length; j = i++)
            {
                if ((poly[i].z > pz) != (poly[j].z > pz) &&
                    px < (poly[j].x - poly[i].x) * (pz - poly[i].z) / (poly[j].z - poly[i].z) + poly[i].x)
                    inside = !inside;
            }
            return inside;
        }

        static float DistanceToSegmentSq(Vector3 point, Vector3 a, Vector3 b)
        {
            float dx = b.x - a.x, dz = b.z - a.z;
            float lenSq = dx * dx + dz * dz;
            if (lenSq < 0.0001f)
            {
                float ex = point.x - a.x, ez = point.z - a.z;
                return ex * ex + ez * ez;
            }
            float t = Mathf.Clamp01(((point.x - a.x) * dx + (point.z - a.z) * dz) / lenSq);
            float closestX = a.x + t * dx, closestZ = a.z + t * dz;
            float fx = point.x - closestX, fz = point.z - closestZ;
            return fx * fx + fz * fz;
        }

        // ─── Debug Stats Overlay ───

        void OnGUI()
        {
            if (!showLODStats) return;

            GUIStyle style = new GUIStyle(GUI.skin.label);
            style.richText = true;
            style.fontSize = 12;

            float x = Screen.width - 310;
            float y = 10;
            float w = 300;
            float lineH = 18;

            GUI.Box(new Rect(x - 5, y - 5, w + 10, lineH * 9 + 10), "");
            GUI.Label(new Rect(x, y, w, lineH), "<b>Grass LOD Debug</b>", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"Total instances: {instances.Count}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"<color=green>Near chunks (full):</color> {_lodNearCount}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"<color=yellow>Mid chunks (1/2 density):</color> {_lodMidCount}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"<color=red>Far chunks (1/4 density):</color> {_lodFarCount}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"Culled chunks: {_lodCulledCount}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"Draw calls: {_lodDrawCalls}", style); y += lineH;
            GUI.Label(new Rect(x, y, w, lineH), $"Interactors: {GrassInteractionManager.InteractorCount}", style);
        }

        // ─── Debug Gizmos ───

        void OnDrawGizmosSelected()
        {
            if (!showDebugGizmos) return;

            Vector3 center = proceduralCenter;
            if (center == Vector3.zero) center = transform.position;

            Gizmos.color = new Color(0.2f, 1f, 0.3f, 0.3f);
            DrawCircleGizmo(center, proceduralRadius, 64);
            Gizmos.color = new Color(0.2f, 1f, 0.3f, 0.05f);
            Gizmos.DrawSphere(center, proceduralRadius);
            Gizmos.color = Color.yellow;
            Gizmos.DrawSphere(center, 0.5f);
            Gizmos.color = new Color(1f, 0.6f, 0.2f, 0.2f);
            DrawCircleGizmo(center, maxRenderDistance, 64);

            // LOD tier rings
            Gizmos.color = new Color(0f, 1f, 0f, 0.25f);
            DrawCircleGizmo(center, lodMidDistance, 48);
            Gizmos.color = new Color(1f, 1f, 0f, 0.25f);
            DrawCircleGizmo(center, lodFarDistance, 48);
            Gizmos.color = new Color(1f, 0f, 0f, 0.25f);
            DrawCircleGizmo(center, maxRenderDistance, 48);
        }

        static void DrawCircleGizmo(Vector3 center, float radius, int segments)
        {
            float step = 360f / segments;
            Vector3 prev = center + new Vector3(radius, 0, 0);
            for (int i = 1; i <= segments; i++)
            {
                float angle = i * step * Mathf.Deg2Rad;
                Vector3 next = center + new Vector3(Mathf.Cos(angle) * radius, 0, Mathf.Sin(angle) * radius);
                Gizmos.DrawLine(prev, next);
                prev = next;
            }
        }
    }
}
