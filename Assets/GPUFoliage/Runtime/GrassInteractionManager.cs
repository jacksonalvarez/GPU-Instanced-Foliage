using UnityEngine;
using System.Collections.Generic;

namespace GPUFoliage
{
    /// <summary>
    /// Manages grass interaction via two switchable modes:
    ///   Analytical – positions sent as global shader vectors (low overhead, no persistence)
    ///   ComputeRT  – compute shader stamps interactors into a small RT (persistence, trails, directional bend)
    /// </summary>
    [ExecuteAlways]
    public class GrassInteractionManager : MonoBehaviour
    {
        public enum InteractionMode { Analytical, ComputeRT }

        [Header("Mode")]
        public InteractionMode mode = InteractionMode.Analytical;

        [Header("Compute RT Settings")]
        [Tooltip("Resolution of the interaction render texture (NxN). Higher = crisper but costlier.")]
        public int rtResolution = 512;
        [Tooltip("World-space size the RT covers (centered on camera).")]
        public float rtWorldSize = 60f;
        [Tooltip("How quickly the interaction trail decays per second (0=instant, 1=never).")]
        [Range(0f, 0.99f)]
        public float trailPersistence = 0.92f;

        [Header("Compute Shader")]
        public ComputeShader interactionCompute;

        [Header("Debug")]
        public bool showDebugGizmos = false;
        public bool showRTPreview = false;

        // ─── Singleton-ish static access ───
        static GrassInteractionManager _instance;
        static readonly List<GrassInteractor> _interactors = new List<GrassInteractor>();

        public static void Register(GrassInteractor interactor)
        {
            if (!_interactors.Contains(interactor))
                _interactors.Add(interactor);
        }

        public static void Unregister(GrassInteractor interactor)
        {
            _interactors.Remove(interactor);
        }

        public static int InteractorCount => _interactors.Count;

        // ─── Analytical mode data ───
        const int MAX_ANALYTICAL = 64;
        static readonly int _InteractorCountID = Shader.PropertyToID("_GrassInteractorCount");
        static readonly int _InteractorPosID = Shader.PropertyToID("_GrassInteractorPositions");
        static readonly int _InteractorDataID = Shader.PropertyToID("_GrassInteractorData");

        Vector4[] _analyticalPositions = new Vector4[MAX_ANALYTICAL];
        Vector4[] _analyticalData = new Vector4[MAX_ANALYTICAL]; // x=radius, y=strength, z=velX, w=velZ

        // ─── Batch stamp arrays (reused each frame to avoid GC) ───
        Vector4[] _batchPositions = new Vector4[MAX_ANALYTICAL];
        Vector4[] _batchVelocities = new Vector4[MAX_ANALYTICAL];

        // ─── Compute RT mode data ───
        RenderTexture _interactionRT;
        int _kernelStamp;
        int _kernelDecay;
        Vector4 _rtParams;

        static readonly int _InteractionTexID = Shader.PropertyToID("_GrassInteractionTex");
        static readonly int _InteractionParamsID = Shader.PropertyToID("_GrassInteractionParams");
        static readonly int _InteractionModeID = Shader.PropertyToID("_GrassInteractionMode");

        void OnEnable()
        {
            _instance = this;

            // Auto-find compute shader if not assigned
            if (interactionCompute == null)
            {
                interactionCompute = Resources.Load<ComputeShader>("GrassInteraction");
#if UNITY_EDITOR
                if (interactionCompute == null)
                {
                    var guids = UnityEditor.AssetDatabase.FindAssets("GrassInteraction t:ComputeShader");
                    if (guids.Length > 0)
                    {
                        string path = UnityEditor.AssetDatabase.GUIDToAssetPath(guids[0]);
                        interactionCompute = UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>(path);
                        if (interactionCompute != null)
                        {
                            UnityEditor.EditorUtility.SetDirty(this);
                            Debug.Log($"[GrassInteractionManager] Auto-assigned compute shader from {path}");
                        }
                    }
                }
#endif
                if (interactionCompute == null && mode == InteractionMode.ComputeRT)
                    Debug.LogWarning("[GrassInteractionManager] ComputeRT mode but no compute shader found! Assign GrassInteraction.compute. Falling back to Analytical.");
            }

            if (mode == InteractionMode.ComputeRT)
                InitComputeRT();

            UpdateShaderMode();
        }

        void OnDisable()
        {
            ReleaseComputeRT();
            Shader.SetGlobalFloat(_InteractionModeID, 0f);
            Shader.SetGlobalFloat(_InteractorCountID, 0f);
            if (_instance == this) _instance = null;
        }

        void Update()
        {
            _interactors.RemoveAll(i => i == null);
            UpdateShaderMode();

            if (mode == InteractionMode.Analytical)
                UpdateAnalytical();
            else
                UpdateComputeRT();
        }

        void UpdateShaderMode()
        {
            Shader.SetGlobalFloat(_InteractionModeID, mode == InteractionMode.Analytical ? 1f : 2f);
        }

        // ═══════════════════════════════════════════
        //  ANALYTICAL MODE
        // ═══════════════════════════════════════════

        void UpdateAnalytical()
        {
            int count = Mathf.Min(_interactors.Count, MAX_ANALYTICAL);
            for (int i = 0; i < count; i++)
            {
                var inter = _interactors[i];
                Vector3 pos = inter.transform.position;
                _analyticalPositions[i] = new Vector4(pos.x, pos.y, pos.z, inter.EffectiveRadius);
                _analyticalData[i] = new Vector4(
                    inter.EffectiveRadius,
                    inter.strength,
                    inter.Velocity.x,
                    inter.Velocity.z
                );
            }
            for (int i = count; i < MAX_ANALYTICAL; i++)
            {
                _analyticalPositions[i] = Vector4.zero;
                _analyticalData[i] = Vector4.zero;
            }

            Shader.SetGlobalFloat(_InteractorCountID, count);
            Shader.SetGlobalVectorArray(_InteractorPosID, _analyticalPositions);
            Shader.SetGlobalVectorArray(_InteractorDataID, _analyticalData);
        }

        // ═══════════════════════════════════════════
        //  COMPUTE RT MODE
        // ═══════════════════════════════════════════

        void InitComputeRT()
        {
            if (_interactionRT != null && (_interactionRT.width != rtResolution))
                ReleaseComputeRT();

            if (_interactionRT == null)
            {
                _interactionRT = new RenderTexture(rtResolution, rtResolution, 0, RenderTextureFormat.ARGBHalf)
                {
                    enableRandomWrite = true,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    name = "GrassInteractionRT"
                };
                _interactionRT.Create();
            }

            if (interactionCompute != null)
            {
                _kernelStamp = interactionCompute.FindKernel("CSStamp");
                _kernelDecay = interactionCompute.FindKernel("CSDecay");
            }
        }

        void ReleaseComputeRT()
        {
            if (_interactionRT != null)
            {
                _interactionRT.Release();
                _interactionRT = null;
            }
        }

        void UpdateComputeRT()
        {
            if (interactionCompute == null)
            {
                UpdateAnalytical();
                Shader.SetGlobalFloat(_InteractionModeID, 1f);
                return;
            }

            Shader.SetGlobalFloat(_InteractorCountID, 0);

            if (_interactionRT == null || _interactionRT.width != rtResolution)
                InitComputeRT();

            if (_interactionRT == null || !_interactionRT.IsCreated())
            {
                Debug.LogError("[GrassInteractionManager] Failed to create interaction RT!");
                UpdateAnalytical();
                Shader.SetGlobalFloat(_InteractionModeID, 1f);
                return;
            }

            Camera cam = Camera.main;
            if (cam == null) cam = Camera.current;
            if (cam == null)
            {
                if (_interactors.Count > 0 && _interactors[0] != null)
                {
                    Vector3 pos = _interactors[0].transform.position;
                    float halfSize = rtWorldSize * 0.5f;
                    _rtParams = new Vector4(pos.x - halfSize, pos.z - halfSize, 1f / rtWorldSize, rtWorldSize);
                }
                else
                {
                    Shader.SetGlobalTexture(_InteractionTexID, _interactionRT);
                    Shader.SetGlobalVector(_InteractionParamsID, _rtParams);
                    return;
                }
            }
            else
            {
                Vector3 camPos = cam.transform.position;
                float halfSize = rtWorldSize * 0.5f;
                _rtParams = new Vector4(camPos.x - halfSize, camPos.z - halfSize, 1f / rtWorldSize, rtWorldSize);
            }

            int threadGroups = Mathf.CeilToInt(rtResolution / 8f);

            // 1) Decay pass
            interactionCompute.SetTexture(_kernelDecay, "_InteractionTex", _interactionRT);
            float dt = Application.isPlaying ? Time.deltaTime : 0.016f;
            float decayRate = Mathf.Pow(trailPersistence, dt * 60f);
            interactionCompute.SetFloat("_DecayRate", Mathf.Clamp01(decayRate));
            interactionCompute.Dispatch(_kernelDecay, threadGroups, threadGroups, 1);

            // 2) Batch stamp all interactors
            int count = Mathf.Min(_interactors.Count, MAX_ANALYTICAL);
            for (int i = 0; i < count; i++)
            {
                var inter = _interactors[i];
                if (inter == null) { count = i; break; }

                Vector3 pos = inter.transform.position;
                Vector3 vel = inter.Velocity;
                float r = inter.EffectiveRadius;
                float str = inter.strength;

                _batchPositions[i] = new Vector4(pos.x, pos.y, pos.z, r);
                float speed = new Vector2(vel.x, vel.z).magnitude;
                Vector2 velDir = speed > 0.1f ? new Vector2(vel.x, vel.z).normalized : Vector2.zero;
                _batchVelocities[i] = new Vector4(velDir.x, velDir.y, speed, str);
            }
            for (int i = count; i < MAX_ANALYTICAL; i++)
            {
                _batchPositions[i] = Vector4.zero;
                _batchVelocities[i] = Vector4.zero;
            }

            interactionCompute.SetTexture(_kernelStamp, "_InteractionTex", _interactionRT);
            interactionCompute.SetVector("_RTParams", _rtParams);
            interactionCompute.SetInt("_Resolution", rtResolution);
            interactionCompute.SetInt("_StampCount", count);
            interactionCompute.SetVectorArray("_StampPositions", _batchPositions);
            interactionCompute.SetVectorArray("_StampVelocities", _batchVelocities);
            interactionCompute.Dispatch(_kernelStamp, threadGroups, threadGroups, 1);

            Shader.SetGlobalTexture(_InteractionTexID, _interactionRT);
            Shader.SetGlobalVector(_InteractionParamsID, _rtParams);
        }

        // ─── Debug ───

        void OnDrawGizmos()
        {
            if (!showDebugGizmos) return;

            foreach (var inter in _interactors)
            {
                if (inter == null) continue;
                Gizmos.color = new Color(0f, 1f, 0.5f, 0.3f);
                Gizmos.DrawWireSphere(inter.transform.position, inter.EffectiveRadius);

                if (inter.Velocity.sqrMagnitude > 0.1f)
                {
                    Gizmos.color = Color.yellow;
                    Vector3 pos = inter.transform.position;
                    Gizmos.DrawLine(pos, pos + inter.Velocity.normalized * inter.EffectiveRadius * 1.5f);
                }
            }

            if (mode == InteractionMode.ComputeRT)
            {
                Camera cam = Camera.main;
                if (cam != null)
                {
                    Gizmos.color = new Color(0f, 0.5f, 1f, 0.15f);
                    Vector3 center = cam.transform.position;
                    center.y = 0;
                    Gizmos.DrawWireCube(center, new Vector3(rtWorldSize, 0.1f, rtWorldSize));
                }
            }
        }

        void OnGUI()
        {
            if (!showRTPreview) return;
            if (mode != InteractionMode.ComputeRT)
            {
                GUI.Label(new Rect(10, 10, 300, 20), "<color=yellow>Mode is Analytical — switch to ComputeRT for RT trails</color>");
                return;
            }
            if (interactionCompute == null)
            {
                GUI.Label(new Rect(10, 10, 400, 20), "<color=red>Compute Shader is NULL — assign GrassInteraction.compute!</color>");
                return;
            }
            if (_interactionRT == null)
            {
                GUI.Label(new Rect(10, 10, 300, 20), "<color=red>Interaction RT is NULL</color>");
                return;
            }

            GUI.DrawTexture(new Rect(10, 10, 200, 200), _interactionRT, ScaleMode.ScaleToFit, false);
            string info = $"RT {rtResolution}x{rtResolution} | {_interactors.Count} interactors | decay: {trailPersistence:F2}";
            GUI.Label(new Rect(10, 215, 400, 20), info);

            if (_interactors.Count > 0 && _interactors[0] != null)
            {
                var inter = _interactors[0];
                string details = $"[0] r={inter.EffectiveRadius:F2} str={inter.strength:F2} vel={inter.Velocity.magnitude:F1}";
                GUI.Label(new Rect(10, 235, 400, 20), details);
            }
        }
    }
}
