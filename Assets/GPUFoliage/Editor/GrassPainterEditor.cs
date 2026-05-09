using UnityEngine;
using UnityEditor;
using System.Collections.Generic;

namespace GPUFoliage.Editor
{
    /// <summary>
    /// Scene-view painter for GPU Foliage — grass, ivy, and flowers.
    /// Open via: GPU Foliage > Vegetation Painter
    /// </summary>
    public class GrassPainterEditor : EditorWindow
    {
        enum ToolMode { Brush, Path, Procedural, Terrain }
        enum PathAction { Paint, Erase }
        enum EraseFilter { AllTypes, ActiveProfileOnly }

        [SerializeField] GrassSystem target;
        [SerializeField] LayerMask groundMask = ~0;
        [SerializeField] bool isPainting;
        [SerializeField] ToolMode toolMode;
        PathAction pathAction = PathAction.Paint;
        EraseFilter eraseFilter = EraseFilter.AllTypes;
        Vector2 scrollPos;
        Terrain targetTerrain;

        // Terrain Tab
        readonly List<Terrain> selectedTerrains = new List<Terrain>();
        int _activeMaskTerrainIdx = -1;
        bool _terrainMaskPainting;
        bool _terrainMaskIsExclusion;
        float _terrainMaskBrushRadius = 5f;
        readonly Queue<Terrain> _terrainFillQueue = new Queue<Terrain>();
        GrassSystem.TerrainMaskEntry _batchMaskEntry;

        // Brush throttle
        float lastPaintTime;
        const float PAINT_INTERVAL = 0.05f;

        // Batched terrain fill
        bool _batchFilling;
        int _batchRow, _batchTotalRows, _batchPlaced, _batchRejected, _batchTickCount;
        float _batchZ, _batchMinX, _batchMaxX, _batchMinZ, _batchMaxZ;
        float _batchSpacing, _batchRowHeight, _batchJitter, _batchOccupyCell, _batchMaxSlope;
        Terrain _batchTerrain;
        Vector3 _batchTerrainPos, _batchTerrainSize;

        // Path points
        readonly List<Vector3> pathPoints = new List<Vector3>();

        [MenuItem("GPU Foliage/Vegetation Painter")]
        static void Open()
        {
            GetWindow<GrassPainterEditor>("Vegetation Painter");
        }

        void OnGUI()
        {
            scrollPos = EditorGUILayout.BeginScrollView(scrollPos);

            EditorGUILayout.LabelField("Vegetation Painting Tool", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            target = (GrassSystem)EditorGUILayout.ObjectField("Vegetation System", target, typeof(GrassSystem), true);

            if (target == null)
            {
                EditorGUILayout.HelpBox("Assign a GrassSystem from the scene.", MessageType.Info);
                if (GUILayout.Button("Auto-Find"))
                {
                    target = FindFirstObjectByType<GrassSystem>();
                    if (target == null)
                        Debug.Log("No GrassSystem found in scene.");
                }
                EditorGUILayout.EndScrollView();
                return;
            }

            EditorGUILayout.Space();
            groundMask = EditorGUILayout.MaskField("Ground Layer", groundMask, UnityEditorInternal.InternalEditorUtility.layers);

            DrawProfileSelector();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Tool Mode", EditorStyles.boldLabel);
            toolMode = (ToolMode)GUILayout.Toolbar((int)toolMode, new[] { "Brush", "Path / Polygon", "Procedural", "Terrain" });

            EditorGUILayout.Space();

            if (toolMode == ToolMode.Brush)
                DrawBrushUI();
            else if (toolMode == ToolMode.Path)
                DrawPathUI();
            else if (toolMode == ToolMode.Procedural)
                DrawProceduralUI();
            else
                DrawTerrainTabUI();

            EditorGUILayout.Space();
            DrawInstanceStats();

            EditorGUILayout.Space();
            eraseFilter = (EraseFilter)EditorGUILayout.EnumPopup("Erase Filter", eraseFilter);

            if (GUILayout.Button("Clear All Vegetation"))
            {
                if (EditorUtility.DisplayDialog("Clear Vegetation", "Remove ALL painted vegetation?", "Yes", "Cancel"))
                {
                    Undo.RecordObject(target, "Clear All");
                    target.ClearAll();
                    EditorUtility.SetDirty(target);
                }
            }

            if (target.profiles.Count > 0 && target.ActiveProfile != null)
            {
                string profileName = target.ActiveProfile.name;
                if (GUILayout.Button($"Clear \"{profileName}\" Only"))
                {
                    Undo.RecordObject(target, "Clear Profile");
                    target.ClearAll(target.activeProfileIndex);
                    EditorUtility.SetDirty(target);
                }
            }

            EditorGUILayout.EndScrollView();
        }

        // ─── Profile Selector ───

        void DrawProfileSelector()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Vegetation Profile", EditorStyles.boldLabel);

            if (target.profiles.Count == 0)
            {
                EditorGUILayout.HelpBox("No profiles configured. Add profiles on the GrassSystem component inspector.", MessageType.Warning);
                if (GUILayout.Button("Add Default Grass Profile"))
                {
                    Undo.RecordObject(target, "Add Profile");
                    target.profiles.Add(new GrassSystem.VegetationProfile { name = "Grass" });
                    target.activeProfileIndex = 0;
                    EditorUtility.SetDirty(target);
                }
                return;
            }

            string[] names = new string[target.profiles.Count];
            for (int i = 0; i < target.profiles.Count; i++)
            {
                var p = target.profiles[i];
                string icon = p.type == GrassSystem.VegetationType.Grass ? "G" :
                              p.type == GrassSystem.VegetationType.Ivy ? "I" : "F";
                names[i] = $"[{icon}] {p.name}";
            }

            target.activeProfileIndex = EditorGUILayout.Popup("Active Profile", target.activeProfileIndex, names);

            var profile = target.ActiveProfile;
            if (profile == null) return;

            EditorGUI.indentLevel++;
            EditorGUILayout.LabelField("Type", profile.type.ToString());

            if (profile.mesh == null)
                EditorGUILayout.HelpBox("No mesh assigned! Set mesh on the GrassSystem component.", MessageType.Error);
            if (profile.material == null)
                EditorGUILayout.HelpBox("No material assigned! Set material on the GrassSystem component.", MessageType.Error);

            if (ProfileHasInvalidScale(profile))
            {
                EditorGUILayout.HelpBox(
                    $"Invalid scale settings on '{profile.name}'. Range [{profile.minScale}-{profile.maxScale}] can create invisible grass.",
                    MessageType.Warning);
                if (GUILayout.Button("Repair Active Profile Scale"))
                {
                    Undo.RecordObject(target, "Repair Vegetation Profile Scale");
                    RepairProfileScale(target.activeProfileIndex);
                    EditorUtility.SetDirty(target);
                }
            }

            if (profile.type == GrassSystem.VegetationType.Flower && profile.randomColorTint && profile.flowerPalette != null)
            {
                EditorGUILayout.LabelField("Flower Palette:");
                EditorGUILayout.BeginHorizontal();
                for (int i = 0; i < Mathf.Min(profile.flowerPalette.Length, 10); i++)
                    EditorGUI.DrawRect(GUILayoutUtility.GetRect(20, 20, GUILayout.Width(20)), profile.flowerPalette[i]);
                EditorGUILayout.EndHorizontal();
            }

            if (profile.type == GrassSystem.VegetationType.Ivy)
            {
                EditorGUILayout.HelpBox(
                    "Ivy mode: painting casts rays horizontally to find walls.\nPosition your brush near walls for best results.",
                    MessageType.Info);
            }

            EditorGUI.indentLevel--;
        }

        void DrawInstanceStats()
        {
            int total = target.instances.Count;
            int budget = target.maxInstanceBudget;
            bool budgetFull = total >= budget;

            if (budgetFull)
                EditorGUILayout.HelpBox($"BUDGET FULL ({total:N0}/{budget:N0}) — new polygon/brush fills will place 0 instances until you erase or raise the budget.", MessageType.Error);
            else
                EditorGUILayout.LabelField($"Total instances: {total:N0} / {budget:N0}");

            if (target.profiles.Count > 1)
            {
                int[] counts = new int[target.profiles.Count];
                for (int i = 0; i < target.instances.Count; i++)
                {
                    int pi = target.instances[i].profileIndex;
                    if (pi >= 0 && pi < counts.Length)
                        counts[pi]++;
                }
                EditorGUI.indentLevel++;
                for (int i = 0; i < target.profiles.Count; i++)
                    EditorGUILayout.LabelField($"{target.profiles[i].name}: {counts[i]:N0}");
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.Space();

            // ── One-click render verification ──
            EditorGUILayout.LabelField("Quick Debug", EditorStyles.boldLabel);

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 0.8f, 1f);
            if (GUILayout.Button("Spawn 100 Test Instances At Camera", GUILayout.Height(28)))
                SpawnTestInstancesAtCamera();
            GUI.backgroundColor = prevBg;

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Set Max Distance → 9999"))
            {
                target.maxRenderDistance = 9999f;
                target.SyncDrawDistances();
                EditorUtility.SetDirty(target);
                SceneView.RepaintAll();
                Debug.Log("[GrassSystem] maxRenderDistance → 9999 (distance culling disabled).");
            }
            if (GUILayout.Button("Force Rebuild + Sync"))
            {
                target.SyncDrawDistances();
                target.RebuildBatches();
                EditorUtility.SetDirty(target);
                SceneView.RepaintAll();
                Debug.Log($"[GrassSystem] Forced rebuild. maxRenderDistance={target.maxRenderDistance:F1}");
            }
            EditorGUILayout.EndHorizontal();

            if (GUILayout.Button("Log Diagnostics"))
                LogDiagnostics();
        }

        void LogDiagnostics()
        {
            if (target == null) return;
            var sceneView = SceneView.lastActiveSceneView;
            Camera cam = sceneView != null ? sceneView.camera : Camera.main;

            string camInfo = cam != null
                ? $"Camera: {cam.transform.position:F1}  (XZ: {cam.transform.position.x:F1}, {cam.transform.position.z:F1})"
                : "No camera found";

            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            float nearestXZDist = float.MaxValue;
            Vector3 nearestPos = Vector3.zero;
            for (int i = 0; i < target.instances.Count; i++)
            {
                var p = target.instances[i].position;
                if (p.x < minX) minX = p.x; if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y; if (p.y > maxY) maxY = p.y;
                if (p.z < minZ) minZ = p.z; if (p.z > maxZ) maxZ = p.z;
                if (cam != null)
                {
                    float dx = p.x - cam.transform.position.x;
                    float dz = p.z - cam.transform.position.z;
                    float d = Mathf.Sqrt(dx*dx + dz*dz);
                    if (d < nearestXZDist) { nearestXZDist = d; nearestPos = p; }
                }
            }

            string boundsInfo = target.instances.Count > 0
                ? $"Instance bounds  X[{minX:F0}..{maxX:F0}]  Y[{minY:F0}..{maxY:F0}]  Z[{minZ:F0}..{maxZ:F0}]"
                : "No instances placed.";

            string distInfo = "";
            if (target.instances.Count > 0 && cam != null)
            {
                float fadeStart = target.maxRenderDistance * 0.8f;
                float distFade = 1f - Mathf.Clamp01((nearestXZDist - fadeStart) / Mathf.Max(target.maxRenderDistance - fadeStart, 0.01f));
                distInfo = $"\n  Nearest instance XZ dist: {nearestXZDist:F1}m  pos={nearestPos:F1}" +
                           $"\n  Shader distFade at nearest: {distFade:F3}  (fade starts at {fadeStart:F0}m, clips at {target.maxRenderDistance:F0}m)" +
                           $"\n  >> {(distFade < 0.001f ? "GRASS WOULD BE CLIPPED! Raise maxRenderDistance or move camera closer." : "Distance OK — grass should NOT be clipped by distance.")}";
            }

            Debug.Log($"[GrassSystem Diagnostics]\n" +
                      $"  Instances: {target.instances.Count:N0} / {target.maxInstanceBudget:N0}\n" +
                      $"  profileChunks groups: {target.profileChunks_Count}\n" +
                      $"  maxRenderDistance: {target.maxRenderDistance}\n" +
                      $"  editModeDebugView: {target.editModeDebugView}\n" +
                      $"  {boundsInfo}" +
                      distInfo + "\n" +
                      $"  {camInfo}");
        }

        void SpawnTestInstancesAtCamera()
        {
            if (target == null || target.profiles.Count == 0)
            {
                Debug.LogWarning("[GrassSystem] No target or profiles set.");
                return;
            }
            var sv = SceneView.lastActiveSceneView;
            if (sv == null) { Debug.LogWarning("[GrassSystem] No active scene view."); return; }

            Camera cam = sv.camera;
            Vector3 origin = cam.transform.position;

            // Find a ground point: physics raycast first, then active terrain, then Y=0
            Vector3 spawnCenter;
            if (Physics.Raycast(new Ray(origin + Vector3.up * 300f, Vector3.down), out RaycastHit hit, 2000f))
                spawnCenter = hit.point;
            else if (Terrain.activeTerrain != null)
            {
                float y = Terrain.activeTerrain.SampleHeight(origin) + Terrain.activeTerrain.transform.position.y;
                spawnCenter = new Vector3(origin.x, y, origin.z);
            }
            else
                spawnCenter = new Vector3(origin.x, 0f, origin.z);

            Undo.RecordObject(target, "Spawn Test Grass");

            int added = 0;
            for (int i = 0; i < 100; i++)
            {
                Vector2 offset = UnityEngine.Random.insideUnitCircle * 10f;
                Vector3 pos = spawnCenter + new Vector3(offset.x, 0f, offset.y);
                // Snap Y to terrain if available
                if (Terrain.activeTerrain != null)
                    pos.y = Terrain.activeTerrain.SampleHeight(pos) + Terrain.activeTerrain.transform.position.y;
                target.instances.Add(new GrassSystem.VegInstance
                {
                    position    = pos,
                    normal      = Vector3.up,
                    rotationY   = UnityEngine.Random.Range(0f, 360f),
                    scale       = 1f,
                    profileIndex = target.activeProfileIndex,
                    colorTint   = new Color32(255, 255, 255, 255)
                });
                added++;
            }

            target.ForceEnsureRendering();
            EditorUtility.SetDirty(target);

            // Frame scene view on spawn point so it's immediately visible
            sv.Frame(new Bounds(spawnCenter, Vector3.one * 25f), false);

            Debug.Log($"[GrassSystem] Spawned {added} test instances at {spawnCenter:F1}. Scene view framed on them.");
        }

        // ─── Brush Mode UI ───

        void DrawBrushUI()
        {
            EditorGUILayout.LabelField("Brush Settings", EditorStyles.boldLabel);
            target.brushRadius = EditorGUILayout.Slider("Radius", target.brushRadius, 0.5f, 20f);
            target.brushDensity = EditorGUILayout.IntSlider("Density", target.brushDensity, 1, 30);

            EditorGUILayout.Space();
            Color prevColor = GUI.backgroundColor;
            GUI.backgroundColor = isPainting ? Color.green : prevColor;
            if (GUILayout.Button(isPainting ? "PAINTING (click to stop)" : "Start Painting", GUILayout.Height(30)))
            {
                isPainting = !isPainting;
                SceneView.RepaintAll();
            }
            GUI.backgroundColor = prevColor;

            if (isPainting)
            {
                EditorGUILayout.HelpBox(
                    "Left-click + drag = Paint\n" +
                    "Shift + click = Erase\n" +
                    "Scroll = Resize brush",
                    MessageType.Info);
            }
        }

        // ─── Path / Polygon Mode UI ───

        void DrawPathUI()
        {
            EditorGUILayout.LabelField("Path / Polygon Settings", EditorStyles.boldLabel);
            target.fillSpacing = EditorGUILayout.Slider("Fill Spacing", target.fillSpacing, 0.2f, 5f);
            target.pathWidth = EditorGUILayout.Slider("Path Stroke Width", target.pathWidth, 0.5f, 20f);

            pathAction = (PathAction)EditorGUILayout.EnumPopup("Action", pathAction);

            EditorGUILayout.Space();
            Color prevColor = GUI.backgroundColor;
            GUI.backgroundColor = isPainting ? Color.cyan : prevColor;
            if (GUILayout.Button(isPainting ? "PLACING POINTS (click to stop)" : "Start Drawing Path", GUILayout.Height(30)))
            {
                isPainting = !isPainting;
                if (!isPainting) pathPoints.Clear();
                SceneView.RepaintAll();
            }
            GUI.backgroundColor = prevColor;

            if (isPainting)
            {
                EditorGUILayout.HelpBox(
                    "Left-click = Place point\n" +
                    "Right-click = Remove last point\n" +
                    "Scroll = Adjust path width\n\n" +
                    $"Points placed: {pathPoints.Count}",
                    MessageType.Info);
            }

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(pathPoints.Count < 2))
            {
                string paintLabel = pathAction == PathAction.Paint ? "Fill Path (Stroke)" : "Erase Along Path";
                Color btnColor = pathAction == PathAction.Paint ? new Color(0.4f, 0.9f, 0.4f) : new Color(0.9f, 0.4f, 0.4f);
                GUI.backgroundColor = btnColor;
                if (GUILayout.Button(paintLabel, GUILayout.Height(25))) ExecutePathStroke();
                GUI.backgroundColor = prevColor;
            }

            using (new EditorGUI.DisabledScope(pathPoints.Count < 3))
            {
                string areaLabel = pathAction == PathAction.Paint ? "Fill Area (Polygon)" : "Erase Area (Polygon)";
                Color btnColor = pathAction == PathAction.Paint ? new Color(0.4f, 0.7f, 1f) : new Color(1f, 0.6f, 0.3f);
                GUI.backgroundColor = btnColor;
                if (GUILayout.Button(areaLabel, GUILayout.Height(25))) ExecutePolygonFill();
                GUI.backgroundColor = prevColor;
            }

            EditorGUILayout.Space();
            if (GUILayout.Button("Clear Points"))
            {
                pathPoints.Clear();
                SceneView.RepaintAll();
            }
        }

        int GetEraseProfileFilter() =>
            eraseFilter == EraseFilter.ActiveProfileOnly ? target.activeProfileIndex : -1;

        void ExecutePathStroke()
        {
            Undo.RecordObject(target, pathAction == PathAction.Paint ? "Paint Path" : "Erase Path");
            var pts = pathPoints.ToArray();
            int count;
            if (pathAction == PathAction.Paint)
                count = target.PaintAlongPath(pts, groundMask);
            else
                count = target.EraseAlongPath(pts, GetEraseProfileFilter());

            Debug.Log($"Vegetation: {(pathAction == PathAction.Paint ? "Painted" : "Erased")} {count} instances along path.");
            EditorUtility.SetDirty(target);
            pathPoints.Clear();
            SceneView.RepaintAll();
        }

        void ExecutePolygonFill()
        {
            Undo.RecordObject(target, pathAction == PathAction.Paint ? "Paint Polygon" : "Erase Polygon");
            var pts = pathPoints.ToArray();
            int count;
            if (pathAction == PathAction.Paint)
                count = target.PaintInPolygon(pts, groundMask);
            else
                count = target.EraseInPolygon(pts, GetEraseProfileFilter());

            Debug.Log($"Vegetation: {(pathAction == PathAction.Paint ? "Filled" : "Erased")} {count} instances in polygon.");
            EditorUtility.SetDirty(target);
            pathPoints.Clear();
            SceneView.RepaintAll();
        }

        // ─── Scene Events ───

        void OnEnable()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            // Restore target after domain reload if it got cleared
            if (target == null)
                target = UnityEngine.Object.FindFirstObjectByType<GrassSystem>();
            // Restore terrain ref after domain reload (not serialized to avoid stale refs)
            if (targetTerrain == null)
                targetTerrain = Terrain.activeTerrain ?? UnityEngine.Object.FindFirstObjectByType<Terrain>();
        }

        void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            isPainting = false;
            if (_batchFilling)
                FinishBatchFill(true);
        }

        void OnSceneGUI(SceneView sceneView)
        {
            if (target == null) return;

            if (toolMode == ToolMode.Procedural)
                DrawProceduralSceneVisuals(sceneView);

            if (toolMode == ToolMode.Terrain)
                HandleTerrainTabScene(sceneView);

            if (!isPainting) return;

            if (toolMode == ToolMode.Brush)
                HandleBrushScene(sceneView);
            else if (toolMode == ToolMode.Path)
                HandlePathScene(sceneView);
        }

        // ─── Brush Scene Handling ───

        void HandleBrushScene(SceneView sceneView)
        {
            Event e = Event.current;
            int controlID = GUIUtility.GetControlID(FocusType.Passive);

            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            bool hitGround = TryGetPaintHit(ray, out RaycastHit hit);

            if (hitGround)
            {
                Handles.color = e.shift ? new Color(1, 0.3f, 0.3f, 0.5f) : new Color(0.3f, 1, 0.3f, 0.5f);
                Handles.DrawWireDisc(hit.point, hit.normal, target.brushRadius);
                Handles.color = e.shift ? new Color(1, 0.3f, 0.3f, 0.1f) : new Color(0.3f, 1, 0.3f, 0.1f);
                Handles.DrawSolidDisc(hit.point, hit.normal, target.brushRadius);

                var profile = target.ActiveProfile;
                if (profile != null && !e.shift)
                {
                    Handles.Label(hit.point + Vector3.up * 1.5f, profile.name,
                        new GUIStyle(GUI.skin.label) { normal = { textColor = Color.white }, fontStyle = FontStyle.Bold });
                }
            }

            if (e.type == EventType.ScrollWheel)
            {
                target.brushRadius = Mathf.Clamp(target.brushRadius - e.delta.y * 0.3f, 0.5f, 20f);
                e.Use();
                Repaint();
            }

            if ((e.type == EventType.MouseDown || e.type == EventType.MouseDrag) && e.button == 0 && hitGround)
            {
                GUIUtility.hotControl = controlID;

                if (Time.realtimeSinceStartup - lastPaintTime > PAINT_INTERVAL || e.type == EventType.MouseDown)
                {
                    lastPaintTime = Time.realtimeSinceStartup;

                    if (e.shift)
                    {
                        Undo.RecordObject(target, "Erase Vegetation");
                        target.EraseAt(hit.point, target.brushRadius, GetEraseProfileFilter());
                    }
                    else
                    {
                        Undo.RecordObject(target, "Paint Vegetation");
                        target.PaintAt(hit.point, groundMask);
                    }

                    EditorUtility.SetDirty(target);
                    Repaint();
                }
                e.Use();
            }

            if (e.type == EventType.MouseUp && e.button == 0)
            {
                GUIUtility.hotControl = 0;
                e.Use();
            }

            if (e.type == EventType.Layout)
                HandleUtility.AddDefaultControl(controlID);

            sceneView.Repaint();
        }

        // ─── Path Scene Handling ───

        void HandlePathScene(SceneView sceneView)
        {
            Event e = Event.current;
            int controlID = GUIUtility.GetControlID(FocusType.Passive);

            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            bool hitGround = TryGetPaintHit(ray, out RaycastHit hit);

            if (pathPoints.Count > 0)
            {
                bool isErase = pathAction == PathAction.Erase;
                Color lineColor = isErase ? new Color(1, 0.3f, 0.3f, 0.8f) : new Color(0.3f, 1, 0.3f, 0.8f);
                Color nodeColor = isErase ? new Color(1, 0.2f, 0.2f, 1f) : new Color(0.2f, 1, 0.2f, 1f);

                Handles.color = lineColor;
                for (int i = 0; i < pathPoints.Count - 1; i++)
                {
                    Handles.DrawLine(pathPoints[i], pathPoints[i + 1], 2f);
                    Vector3 mid = (pathPoints[i] + pathPoints[i + 1]) * 0.5f;
                    Vector3 dir = (pathPoints[i + 1] - pathPoints[i]).normalized;
                    Vector3 perp = Vector3.Cross(dir, Vector3.up).normalized;
                    Handles.DrawLine(mid - perp * target.pathWidth * 0.5f, mid + perp * target.pathWidth * 0.5f);
                }

                if (hitGround)
                {
                    Handles.color = new Color(lineColor.r, lineColor.g, lineColor.b, 0.4f);
                    Handles.DrawDottedLine(pathPoints[pathPoints.Count - 1], hit.point, 4f);
                }

                for (int i = 0; i < pathPoints.Count; i++)
                {
                    Handles.color = nodeColor;
                    Handles.SphereHandleCap(0, pathPoints[i], Quaternion.identity,
                        HandleUtility.GetHandleSize(pathPoints[i]) * 0.12f, EventType.Repaint);
                    Handles.Label(pathPoints[i] + Vector3.up * 0.5f, (i + 1).ToString(),
                        new GUIStyle(GUI.skin.label) { normal = { textColor = nodeColor }, fontStyle = FontStyle.Bold });
                }

                if (pathPoints.Count >= 3)
                {
                    Handles.color = new Color(lineColor.r, lineColor.g, lineColor.b, 0.05f);
                    Handles.DrawAAConvexPolygon(pathPoints.ToArray());
                }
            }

            if (e.type == EventType.ScrollWheel)
            {
                target.pathWidth = Mathf.Clamp(target.pathWidth - e.delta.y * 0.5f, 0.5f, 20f);
                e.Use();
                Repaint();
            }

            if (e.type == EventType.MouseDown && e.button == 0 && hitGround)
            {
                GUIUtility.hotControl = controlID;
                pathPoints.Add(hit.point);
                e.Use();
                Repaint();
            }

            if (e.type == EventType.MouseDown && e.button == 1 && pathPoints.Count > 0)
            {
                GUIUtility.hotControl = controlID;
                pathPoints.RemoveAt(pathPoints.Count - 1);
                e.Use();
                Repaint();
            }

            if (e.type == EventType.MouseUp)
            {
                GUIUtility.hotControl = 0;
                e.Use();
            }

            if (e.type == EventType.Layout)
                HandleUtility.AddDefaultControl(controlID);

            sceneView.Repaint();
        }

        bool TryGetPaintHit(Ray ray, out RaycastHit hit)
        {
            if (targetTerrain != null && targetTerrain.terrainData != null)
            {
                TerrainCollider terrainCollider = targetTerrain.GetComponent<TerrainCollider>();
                if (terrainCollider != null && terrainCollider.Raycast(ray, out hit, 5000f))
                    return true;

                Vector3 terrainPos = targetTerrain.transform.position;
                Vector3 terrainSize = targetTerrain.terrainData.size;
                Plane terrainPlane = new Plane(Vector3.up, new Vector3(0f, terrainPos.y, 0f));
                if (terrainPlane.Raycast(ray, out float enter))
                {
                    Vector3 point = ray.GetPoint(enter);
                    if (point.x >= terrainPos.x && point.x <= terrainPos.x + terrainSize.x &&
                        point.z >= terrainPos.z && point.z <= terrainPos.z + terrainSize.z)
                    {
                        float nx = Mathf.InverseLerp(terrainPos.x, terrainPos.x + terrainSize.x, point.x);
                        float nz = Mathf.InverseLerp(terrainPos.z, terrainPos.z + terrainSize.z, point.z);
                        float y = targetTerrain.SampleHeight(point) + terrainPos.y;
                        hit = new RaycastHit
                        {
                            point = new Vector3(point.x, y, point.z),
                            normal = targetTerrain.terrainData.GetInterpolatedNormal(nx, nz)
                        };
                        return true;
                    }
                }
            }

            return Physics.Raycast(ray, out hit, 500f, groundMask);
        }

        // ─── Procedural Mode UI ───

        void DrawProceduralUI()
        {
            EditorGUILayout.LabelField("Procedural Fill", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Fills a circular area with the active vegetation profile.\n" +
                "Use the handles in Scene view to move/resize the area.",
                MessageType.Info);

            EditorGUILayout.Space();
            target.proceduralCenter = EditorGUILayout.Vector3Field("Center", target.proceduralCenter);

            if (GUILayout.Button("Use Transform Position"))
            {
                Undo.RecordObject(target, "Set Procedural Center");
                target.proceduralCenter = target.transform.position;
                EditorUtility.SetDirty(target);
            }

            EditorGUILayout.Space();
            target.proceduralRadius = EditorGUILayout.Slider("Radius", target.proceduralRadius, 1f, 500f);
            target.proceduralSpacing = EditorGUILayout.Slider("Spacing", target.proceduralSpacing, 0.2f, 5f);
            target.proceduralGroundMask = EditorGUILayout.MaskField("Ground Layer", target.proceduralGroundMask, UnityEditorInternal.InternalEditorUtility.layers);

            EditorGUILayout.Space();
            target.showDebugGizmos = EditorGUILayout.Toggle("Show Debug Gizmos", target.showDebugGizmos);

            float area = Mathf.PI * target.proceduralRadius * target.proceduralRadius;
            float cellArea = target.proceduralSpacing * target.proceduralSpacing * 0.866f;
            int estimated = Mathf.RoundToInt(area / cellArea);
            EditorGUILayout.LabelField($"Estimated instances: ~{estimated:N0}");

            EditorGUILayout.Space();

            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 0.9f, 0.4f);
            if (GUILayout.Button("Generate", GUILayout.Height(35)))
            {
                Undo.RecordObject(target, "Procedural Fill");
                Vector3 center = target.proceduralCenter;
                if (center == Vector3.zero) center = target.transform.position;
                int count = target.ProceduralFill(center, target.proceduralRadius, target.proceduralGroundMask, target.proceduralSpacing);
                Debug.Log($"Vegetation: Procedural fill placed {count:N0} instances.");
                EditorUtility.SetDirty(target);
            }
            GUI.backgroundColor = prev;

            GUI.backgroundColor = new Color(0.9f, 0.4f, 0.3f);
            if (GUILayout.Button("Erase In Radius", GUILayout.Height(25)))
            {
                Undo.RecordObject(target, "Procedural Erase");
                Vector3 center = target.proceduralCenter;
                if (center == Vector3.zero) center = target.transform.position;
                int count = target.ProceduralErase(center, target.proceduralRadius, GetEraseProfileFilter());
                Debug.Log($"Vegetation: Erased {count:N0} instances in radius.");
                EditorUtility.SetDirty(target);
            }
            GUI.backgroundColor = prev;
        }

        void DrawTerrainUI()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Terrain Fill", EditorStyles.boldLabel);

            targetTerrain = (Terrain)EditorGUILayout.ObjectField("Target Terrain", targetTerrain, typeof(Terrain), true);

            if (targetTerrain == null)
            {
                if (GUILayout.Button("Use Active Terrain"))
                    targetTerrain = Terrain.activeTerrain != null ? Terrain.activeTerrain : FindFirstObjectByType<Terrain>();

                if (targetTerrain == null)
                {
                    EditorGUILayout.HelpBox("Assign a Terrain to fill or erase vegetation across its bounds.", MessageType.Info);
                    return;
                }
            }

            Vector3 terrainPos = targetTerrain.transform.position;
            Vector3 terrainSize = targetTerrain.terrainData != null ? targetTerrain.terrainData.size : Vector3.zero;
            EditorGUILayout.LabelField($"Terrain Origin: {terrainPos}");
            EditorGUILayout.LabelField($"Terrain Size: {terrainSize}");

            EditorGUILayout.Space();
            target.editModeDebugView = EditorGUILayout.Toggle("Edit Mode Debug View", target.editModeDebugView);
            int budgetUsed = target.instances.Count;
            int budgetMax = target.maxInstanceBudget;
            float budgetPct = budgetMax > 0 ? (float)budgetUsed / budgetMax : 0f;
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(false, 18f), budgetPct,
                $"Budget: {budgetUsed:N0} / {budgetMax:N0}");
            target.maxInstanceBudget = EditorGUILayout.IntField("Max Instances", target.maxInstanceBudget);
            target.maxInstanceBudget = Mathf.Max(10000, target.maxInstanceBudget);
            if (budgetPct > 0.9f)
                EditorGUILayout.HelpBox("Instance budget nearly full! Raise limit or erase before painting more.", MessageType.Warning);

            EditorGUILayout.Space();
            target.fillSpacing = EditorGUILayout.Slider("Terrain Spacing", target.fillSpacing, 0.2f, 5f);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel("Density Preset");
            if (GUILayout.Button("Sparse", EditorStyles.miniButtonLeft))   target.fillSpacing = 3f;
            if (GUILayout.Button("Normal", EditorStyles.miniButtonMid))    target.fillSpacing = 1.5f;
            if (GUILayout.Button("Dense",  EditorStyles.miniButtonMid))    target.fillSpacing = 0.8f;
            if (GUILayout.Button("Ultra",  EditorStyles.miniButtonRight))  target.fillSpacing = 0.4f;
            EditorGUILayout.EndHorizontal();

            if (target.ActiveProfile != null)
            {
                target.ActiveProfile.maxSlopeAngle = EditorGUILayout.Slider("Terrain Max Slope", target.ActiveProfile.maxSlopeAngle, 0f, 60f);

                if (target.ActiveProfile.maxSlopeAngle < 15f)
                {
                    EditorGUILayout.HelpBox("Low max slope creates island-like patches (only near-flat terrain gets grass).", MessageType.Warning);
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("Set 35")) target.ActiveProfile.maxSlopeAngle = 35f;
                    if (GUILayout.Button("Set 45")) target.ActiveProfile.maxSlopeAngle = 45f;
                    if (GUILayout.Button("Set 60")) target.ActiveProfile.maxSlopeAngle = 60f;
                    EditorGUILayout.EndHorizontal();
                }
            }

            if (target.ActiveProfile != null && target.ActiveProfile.mesh != null)
            {
                var meshExt = target.ActiveProfile.mesh.bounds.extents;
                float meshMaxDim = Mathf.Max(meshExt.x, Mathf.Max(meshExt.y, meshExt.z));
                float worldSize = meshMaxDim * 2f * target.ActiveProfile.baseScale;
                if (worldSize < 3f)
                {
                    float recommended = Mathf.CeilToInt(3f / Mathf.Max(0.001f, meshMaxDim * 2f));
                    EditorGUILayout.HelpBox(
                        $"Grass is very small! World height ~{worldSize:F1}u. Raise Base Scale to ~{recommended}.",
                        MessageType.Warning);
                    if (GUILayout.Button($"Set Base Scale to {recommended}"))
                    {
                        Undo.RecordObject(target, "Fix Base Scale");
                        target.ActiveProfile.baseScale = recommended;
                        EditorUtility.SetDirty(target);
                    }
                }
            }

            float terrainArea = Mathf.Max(terrainSize.x * terrainSize.z, 0f);
            float hexCellArea = Mathf.Max(target.fillSpacing * target.fillSpacing * 0.866f, 0.001f);
            int estimatedTerrainInstances = Mathf.RoundToInt(terrainArea / hexCellArea);
            EditorGUILayout.LabelField($"Estimated terrain instances: ~{estimatedTerrainInstances:N0}");

            if (estimatedTerrainInstances > target.maxInstanceBudget)
                EditorGUILayout.HelpBox($"Estimated {estimatedTerrainInstances:N0} exceeds budget of {target.maxInstanceBudget:N0}!", MessageType.Warning);

            if (((groundMask.value >> targetTerrain.gameObject.layer) & 1) == 0)
                EditorGUILayout.HelpBox("Ground Layer mask does not include the terrain's layer.", MessageType.Warning);

            EditorGUILayout.Space();
            Color prev = GUI.backgroundColor;

            using (new EditorGUI.DisabledScope(_batchFilling))
            {
                GUI.backgroundColor = new Color(0.35f, 0.8f, 0.35f);
                string fillLabel = _batchFilling
                    ? $"Filling... {_batchPlaced:N0} placed ({_batchRow}/{_batchTotalRows} rows)"
                    : "Paint Entire Terrain";
                if (GUILayout.Button(fillLabel, GUILayout.Height(28)))
                    StartBatchedTerrainFill();

                GUI.backgroundColor = new Color(0.9f, 0.45f, 0.3f);
                if (GUILayout.Button("Erase From Entire Terrain", GUILayout.Height(24)))
                    ExecuteTerrainErase();
            }

            GUI.backgroundColor = prev;
        }

        void StartBatchedTerrainFill(Terrain terrain = null)
        {
            if (terrain == null) terrain = targetTerrain;
            if (_batchFilling) return;
            if (terrain == null || terrain.terrainData == null) return;
            if (target.ActiveProfile == null) return;

            // Use any existing mask for this terrain
            _batchMaskEntry = target.GetMaskEntry(terrain);

            if (ProfileHasInvalidScale(target.ActiveProfile))
            {
                Undo.RecordObject(target, "Repair Vegetation Profile Scale");
                RepairProfileScale(target.activeProfileIndex);
            }

            Vector3 terrainSize = terrain.terrainData.size;
            float recommendedDist = Mathf.Sqrt(terrainSize.x * terrainSize.x + terrainSize.z * terrainSize.z) * 0.5f;
            target.maxRenderDistance = Mathf.Max(target.maxRenderDistance, recommendedDist);
            target.lodMidDistance = Mathf.Max(target.lodMidDistance, target.maxRenderDistance * 0.4f);
            target.lodFarDistance = Mathf.Max(target.lodFarDistance, target.maxRenderDistance * 0.7f);

            Undo.RecordObject(target, "Paint Terrain (Batched)");

            _batchTerrain = terrain;
            _batchTerrainPos = terrain.transform.position;
            _batchTerrainSize = terrain.terrainData.size;
            _batchSpacing = target.fillSpacing;
            _batchRowHeight = _batchSpacing * 0.866f;
            _batchJitter = _batchSpacing * 0.18f;
            _batchOccupyCell = _batchSpacing * 0.7f;
            _batchMaxSlope = target.ActiveProfile.maxSlopeAngle;

            _batchMinX = _batchTerrainPos.x;
            _batchMaxX = _batchTerrainPos.x + _batchTerrainSize.x;
            _batchMinZ = _batchTerrainPos.z;
            _batchMaxZ = _batchTerrainPos.z + _batchTerrainSize.z;
            _batchZ = _batchMinZ;
            _batchRow = 0;
            _batchTotalRows = Mathf.CeilToInt((_batchMaxZ - _batchMinZ) / _batchRowHeight);
            _batchPlaced = 0;
            _batchRejected = 0;
            _batchTickCount = 0;

            _batchFilling = true;
            EditorApplication.update += BatchFillTick;
        }

        void BatchFillTick()
        {
            if (!_batchFilling || _batchTerrain == null || target == null)
            {
                FinishBatchFill(false);
                return;
            }

            int budget = target.InstanceBudgetRemaining;

            // Cap instances per tick (not rows) to prevent ALLOC_TEMP_TLS overflow.
            // GetInterpolatedNormal leaks into TempTLS; capping total calls per frame keeps it bounded.
            const int kMaxInstancesPerTick = 300;
            int instancesThisTick = 0;

            // Periodically force GC to release native temp allocator pressure.
            _batchTickCount++;
            if (_batchTickCount % 20 == 0)
                System.GC.Collect(0, System.GCCollectionMode.Optimized, false);

            int rowsThisTick = _batchTotalRows - _batchRow; // process rows until instance cap hit

            for (int r = 0; r < rowsThisTick && budget > 0 && instancesThisTick < kMaxInstancesPerTick; r++)
            {
                float xOffset = (_batchRow % 2 == 0) ? 0f : _batchSpacing * 0.5f;

                for (float x = _batchMinX + xOffset; x <= _batchMaxX && instancesThisTick < kMaxInstancesPerTick; x += _batchSpacing)
                {
                    if (budget <= 0) break;

                    float jx = x + Random.Range(-_batchJitter, _batchJitter);
                    float jz = _batchZ + Random.Range(-_batchJitter, _batchJitter);

                    if (jx < _batchTerrainPos.x || jx > _batchTerrainPos.x + _batchTerrainSize.x ||
                        jz < _batchTerrainPos.z || jz > _batchTerrainPos.z + _batchTerrainSize.z)
                        continue;

                    float nx = Mathf.InverseLerp(_batchTerrainPos.x, _batchTerrainPos.x + _batchTerrainSize.x, jx);
                    float nz = Mathf.InverseLerp(_batchTerrainPos.z, _batchTerrainPos.z + _batchTerrainSize.z, jz);
                    Vector3 normal = _batchTerrain.terrainData.GetInterpolatedNormal(nx, nz);
                    instancesThisTick++; // count every GetInterpolatedNormal call (the allocating op)
                    float slopeAngle = Vector3.Angle(normal, Vector3.up);
                    if (slopeAngle > _batchMaxSlope) { _batchRejected++; continue; }

                    float y = _batchTerrain.SampleHeight(new Vector3(jx, _batchTerrainPos.y, jz)) + _batchTerrainPos.y;
                    Vector3 point = new Vector3(jx, y, jz);

                    if (_batchMaskEntry != null && !target.IsPointAllowedByMask(point, _batchMaskEntry))
                    { _batchRejected++; continue; }

                    if (target.TryAddInstance(point, normal, _batchOccupyCell))
                    {
                        _batchPlaced++;
                        budget--;
                    }
                    else
                        _batchRejected++;
                }

                _batchZ += _batchRowHeight;
                _batchRow++;
            }

            float progress = (float)_batchRow / Mathf.Max(1, _batchTotalRows);
            bool cancelled = EditorUtility.DisplayCancelableProgressBar(
                "Painting Terrain",
                $"Row {_batchRow}/{_batchTotalRows} | Placed: {_batchPlaced:N0} | Budget left: {budget:N0}",
                progress);

            if (cancelled || _batchRow >= _batchTotalRows || budget <= 0)
                FinishBatchFill(cancelled);

            Repaint();
        }

        void FinishBatchFill(bool wasCancelled)
        {
            EditorApplication.update -= BatchFillTick;
            EditorUtility.ClearProgressBar();
            _batchFilling = false;

            target.FinalizePlacement();
            EditorUtility.SetDirty(target);
            SceneView.RepaintAll();

            string status = wasCancelled ? "CANCELLED" : "Complete";
            Debug.Log($"[Terrain Fill] {status}: {_batchPlaced:N0} placed, {_batchRejected:N0} rejected, {target.instances.Count:N0} total");

            if (!wasCancelled && _terrainFillQueue.Count > 0)
                StartNextTerrainInQueue();
        }

        static bool ProfileHasInvalidScale(GrassSystem.VegetationProfile profile)
        {
            if (profile == null) return false;
            return profile.minScale <= 0.001f || profile.maxScale <= 0.001f || profile.maxScale < profile.minScale;
        }

        void RepairProfileScale(int profileIndex)
        {
            if (profileIndex < 0 || profileIndex >= target.profiles.Count) return;
            var profile = target.profiles[profileIndex];
            if (profile.minScale <= 0.001f) profile.minScale = 0.8f;
            if (profile.maxScale <= 0.001f) profile.maxScale = Mathf.Max(1.2f, profile.minScale);
            if (profile.maxScale < profile.minScale) profile.maxScale = profile.minScale;
            target.profiles[profileIndex] = profile;
        }

        void ExecuteTerrainErase()
        {
            if (targetTerrain == null || targetTerrain.terrainData == null) return;
            Undo.RecordObject(target, "Erase Terrain Vegetation");
            int count = target.EraseInPolygon(GetTerrainPolygon(targetTerrain), GetEraseProfileFilter());
            Debug.Log($"Vegetation: Erased {count:N0} instances across terrain '{targetTerrain.name}'.");
            EditorUtility.SetDirty(target);
            SceneView.RepaintAll();
        }

        static Vector3[] GetTerrainPolygon(Terrain terrain)
        {
            Vector3 pos = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            return new[]
            {
                new Vector3(pos.x, pos.y, pos.z),
                new Vector3(pos.x + size.x, pos.y, pos.z),
                new Vector3(pos.x + size.x, pos.y, pos.z + size.z),
                new Vector3(pos.x, pos.y, pos.z + size.z),
            };
        }

        // ─── Procedural Scene Visuals (Handles) ───

        void DrawProceduralSceneVisuals(SceneView sceneView)
        {
            Vector3 center = target.proceduralCenter;
            if (center == Vector3.zero) center = target.transform.position;

            EditorGUI.BeginChangeCheck();
            Vector3 newCenter = Handles.PositionHandle(center, Quaternion.identity);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(target, "Move Procedural Center");
                target.proceduralCenter = newCenter;
                EditorUtility.SetDirty(target);
            }

            EditorGUI.BeginChangeCheck();
            float newRadius = Handles.RadiusHandle(Quaternion.identity, center, target.proceduralRadius);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(target, "Resize Procedural Radius");
                target.proceduralRadius = newRadius;
                EditorUtility.SetDirty(target);
            }

            Handles.color = new Color(0.2f, 1f, 0.3f, 0.15f);
            Handles.DrawSolidDisc(center, Vector3.up, target.proceduralRadius);
            Handles.color = new Color(0.2f, 1f, 0.3f, 0.8f);
            Handles.DrawWireDisc(center, Vector3.up, target.proceduralRadius, 2f);
            Handles.color = new Color(1f, 0.6f, 0.2f, 0.4f);
            Handles.DrawWireDisc(center, Vector3.up, target.maxRenderDistance, 1f);
            Handles.Label(center + Vector3.forward * target.maxRenderDistance + Vector3.up,
                "Max Render Dist", new GUIStyle(GUI.skin.label) { normal = { textColor = new Color(1f, 0.6f, 0.2f) } });

            Handles.Label(center + Vector3.up * 2f,
                $"R: {target.proceduralRadius:F1}  Spacing: {target.proceduralSpacing:F2}\nInstances: {target.instances.Count:N0}",
                new GUIStyle(GUI.skin.label)
                {
                    normal = { textColor = Color.white },
                    fontSize = 12,
                    fontStyle = FontStyle.Bold
                });

            if (target.showDebugGizmos)
            {
                float previewR = Mathf.Min(target.proceduralRadius, 15f);
                float sp = target.proceduralSpacing;
                float rh = sp * 0.866f;
                Handles.color = new Color(1f, 1f, 0.5f, 0.3f);
                int row = 0;
                for (float z = -previewR; z <= previewR; z += rh)
                {
                    float xOff = (row % 2 == 0) ? 0f : sp * 0.5f;
                    row++;
                    for (float x = -previewR + xOff; x <= previewR; x += sp)
                    {
                        if (x * x + z * z > previewR * previewR) continue;
                        Vector3 p = center + new Vector3(x, 0.1f, z);
                        Handles.DrawSolidDisc(p, Vector3.up, 0.06f);
                    }
                }
            }

            sceneView.Repaint();
        }

        // ─── Terrain Tab ───

        void DrawTerrainTabUI()
        {
            // ── Terrain List ──
            EditorGUILayout.LabelField("Terrains", EditorStyles.boldLabel);

            if (selectedTerrains.Count == 0)
                EditorGUILayout.HelpBox("No terrains added. Click '+ Add Terrain' or 'Auto-Find All'.", MessageType.Info);

            for (int i = 0; i < selectedTerrains.Count; i++)
            {
                EditorGUILayout.BeginHorizontal();
                bool isActive = _activeMaskTerrainIdx == i;
                Color prevBg = GUI.backgroundColor;
                GUI.backgroundColor = isActive ? new Color(0.3f, 0.8f, 1f) : prevBg;
                if (GUILayout.Button(isActive ? "▶" : "○", GUILayout.Width(26)))
                {
                    _activeMaskTerrainIdx = isActive ? -1 : i;
                    _terrainMaskPainting = false;
                    SceneView.RepaintAll();
                }
                GUI.backgroundColor = prevBg;
                selectedTerrains[i] = (Terrain)EditorGUILayout.ObjectField(selectedTerrains[i], typeof(Terrain), true);
                if (GUILayout.Button("✕", GUILayout.Width(24)))
                {
                    selectedTerrains.RemoveAt(i);
                    if (_activeMaskTerrainIdx >= selectedTerrains.Count)
                        _activeMaskTerrainIdx = selectedTerrains.Count - 1;
                    _terrainMaskPainting = false;
                    SceneView.RepaintAll();
                    break;
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("+ Add Terrain"))
                selectedTerrains.Add(null);
            if (GUILayout.Button("Auto-Find All"))
            {
                selectedTerrains.Clear();
                foreach (var t in FindObjectsByType<Terrain>(FindObjectsSortMode.None))
                    if (t != null) selectedTerrains.Add(t);
                if (selectedTerrains.Count > 0 && _activeMaskTerrainIdx < 0)
                    _activeMaskTerrainIdx = 0;
                SceneView.RepaintAll();
            }
            EditorGUILayout.EndHorizontal();

            // Sync targetTerrain so TryGetPaintHit works for the active terrain
            targetTerrain = (_activeMaskTerrainIdx >= 0 && _activeMaskTerrainIdx < selectedTerrains.Count)
                ? selectedTerrains[_activeMaskTerrainIdx]
                : null;

            // ── Mask Painting ──
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Mask Painting", EditorStyles.boldLabel);

            if (targetTerrain == null)
            {
                EditorGUILayout.HelpBox("Click ▶ next to a terrain to select it as the active paint target.", MessageType.Info);
            }
            else
            {
                EditorGUILayout.LabelField($"Active terrain: {targetTerrain.name}", EditorStyles.miniLabel);
                EditorGUILayout.Space(2);

                EditorGUILayout.BeginHorizontal();
                Color prev = GUI.backgroundColor;
                GUI.backgroundColor = (_terrainMaskPainting && !_terrainMaskIsExclusion) ? new Color(0.3f, 1f, 0.3f) : prev;
                if (GUILayout.Button("● Paint Include (green)", GUILayout.Height(26)))
                {
                    _terrainMaskIsExclusion = false;
                    _terrainMaskPainting = true;
                    SceneView.RepaintAll();
                }
                GUI.backgroundColor = (_terrainMaskPainting && _terrainMaskIsExclusion) ? new Color(1f, 0.3f, 0.3f) : prev;
                if (GUILayout.Button("✕ Paint Exclude (red)", GUILayout.Height(26)))
                {
                    _terrainMaskIsExclusion = true;
                    _terrainMaskPainting = true;
                    SceneView.RepaintAll();
                }
                GUI.backgroundColor = prev;
                EditorGUILayout.EndHorizontal();

                if (_terrainMaskPainting)
                {
                    EditorGUILayout.HelpBox(
                        $"Painting {(_terrainMaskIsExclusion ? "EXCLUDE (red) — no grass here" : "INCLUDE (green) — grass only here")}.\n" +
                        "Left-click drag = paint  |  Scroll = brush size",
                        MessageType.Info);
                    Color stopBg = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(1f, 0.8f, 0.2f);
                    if (GUILayout.Button("⏹ Stop Painting", GUILayout.Height(24)))
                    {
                        _terrainMaskPainting = false;
                        SceneView.RepaintAll();
                    }
                    GUI.backgroundColor = stopBg;
                }

                _terrainMaskBrushRadius = EditorGUILayout.Slider("Brush Radius", _terrainMaskBrushRadius, 0.5f, 100f);

                var maskEntry = target.GetOrCreateMaskEntry(targetTerrain);
                int inclCount = 0, exclCount = 0;
                for (int i = 0; i < maskEntry.zones.Count; i++)
                    if (maskEntry.zones[i].isExclusion) exclCount++; else inclCount++;

                EditorGUILayout.LabelField($"Zones on '{targetTerrain.name}': {inclCount} include, {exclCount} exclude");

                if (inclCount > 0)
                    EditorGUILayout.HelpBox("Whitelist mode — grass only fills inside green zones (then slope filter applies).", MessageType.Info);
                else if (exclCount > 0)
                    EditorGUILayout.HelpBox("Blacklist mode — grass fills everywhere except red zones (then slope filter applies).", MessageType.Info);

                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Clear Include"))
                {
                    Undo.RecordObject(target, "Clear Include Zones");
                    maskEntry.zones.RemoveAll(z => !z.isExclusion);
                    EditorUtility.SetDirty(target);
                    SceneView.RepaintAll();
                }
                if (GUILayout.Button("Clear Exclude"))
                {
                    Undo.RecordObject(target, "Clear Exclude Zones");
                    maskEntry.zones.RemoveAll(z => z.isExclusion);
                    EditorUtility.SetDirty(target);
                    SceneView.RepaintAll();
                }
                if (GUILayout.Button("Clear All Zones"))
                {
                    Undo.RecordObject(target, "Clear All Mask Zones");
                    maskEntry.zones.Clear();
                    EditorUtility.SetDirty(target);
                    SceneView.RepaintAll();
                }
                EditorGUILayout.EndHorizontal();
            }

            // ── Fill Settings ──
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Fill Settings", EditorStyles.boldLabel);

            int budgetUsed = target.instances.Count;
            int budgetMax = target.maxInstanceBudget;
            float budgetPct = budgetMax > 0 ? (float)budgetUsed / budgetMax : 0f;
            EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(false, 18f), budgetPct,
                $"Budget: {budgetUsed:N0} / {budgetMax:N0}");
            target.maxInstanceBudget = EditorGUILayout.IntField("Max Instances", target.maxInstanceBudget);
            target.maxInstanceBudget = Mathf.Max(10000, target.maxInstanceBudget);
            if (budgetPct > 0.9f)
                EditorGUILayout.HelpBox("Budget nearly full!", MessageType.Warning);

            target.fillSpacing = EditorGUILayout.Slider("Spacing", target.fillSpacing, 0.2f, 5f);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel("Density Preset");
            if (GUILayout.Button("Sparse", EditorStyles.miniButtonLeft))  target.fillSpacing = 3f;
            if (GUILayout.Button("Normal", EditorStyles.miniButtonMid))   target.fillSpacing = 1.5f;
            if (GUILayout.Button("Dense",  EditorStyles.miniButtonMid))   target.fillSpacing = 0.8f;
            if (GUILayout.Button("Ultra",  EditorStyles.miniButtonRight)) target.fillSpacing = 0.4f;
            EditorGUILayout.EndHorizontal();

            if (target.ActiveProfile != null)
            {
                target.ActiveProfile.maxSlopeAngle = EditorGUILayout.Slider("Max Slope", target.ActiveProfile.maxSlopeAngle, 0f, 60f);
                if (target.ActiveProfile.maxSlopeAngle < 15f)
                {
                    EditorGUILayout.HelpBox("Low max slope = sparse placement on near-flat terrain only.", MessageType.Warning);
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("35°")) target.ActiveProfile.maxSlopeAngle = 35f;
                    if (GUILayout.Button("45°")) target.ActiveProfile.maxSlopeAngle = 45f;
                    if (GUILayout.Button("60°")) target.ActiveProfile.maxSlopeAngle = 60f;
                    EditorGUILayout.EndHorizontal();
                }
            }

            target.editModeDebugView = EditorGUILayout.Toggle("Debug View", target.editModeDebugView);

            // ── Fill / Erase ──
            EditorGUILayout.Space();
            int validCount = 0;
            for (int i = 0; i < selectedTerrains.Count; i++)
                if (selectedTerrains[i] != null) validCount++;

            if (validCount == 0)
            {
                EditorGUILayout.HelpBox("Add at least one terrain to fill.", MessageType.Warning);
                return;
            }

            EditorGUILayout.LabelField($"Will process {validCount} terrain(s)", EditorStyles.miniLabel);

            Color btnPrev = GUI.backgroundColor;
            using (new EditorGUI.DisabledScope(_batchFilling))
            {
                GUI.backgroundColor = new Color(0.35f, 0.8f, 0.35f);
                string fillLabel = _batchFilling
                    ? $"Filling... {_batchPlaced:N0} placed ({_batchRow}/{_batchTotalRows} rows)"
                    : $"Fill {validCount} Terrain(s)";
                if (GUILayout.Button(fillLabel, GUILayout.Height(30)))
                    StartMultiTerrainFill();

                GUI.backgroundColor = new Color(0.9f, 0.45f, 0.3f);
                if (GUILayout.Button($"Erase From {validCount} Terrain(s)", GUILayout.Height(24)))
                    ExecuteMultiTerrainErase();
            }
            GUI.backgroundColor = btnPrev;
        }

        void StartMultiTerrainFill()
        {
            if (_batchFilling) return;
            _terrainFillQueue.Clear();
            for (int i = 0; i < selectedTerrains.Count; i++)
                if (selectedTerrains[i] != null && selectedTerrains[i].terrainData != null)
                    _terrainFillQueue.Enqueue(selectedTerrains[i]);
            if (_terrainFillQueue.Count == 0) return;
            StartNextTerrainInQueue();
        }

        void StartNextTerrainInQueue()
        {
            if (_terrainFillQueue.Count == 0) return;
            var terrain = _terrainFillQueue.Dequeue();
            _batchMaskEntry = target.GetMaskEntry(terrain);
            StartBatchedTerrainFill(terrain);
        }

        void ExecuteMultiTerrainErase()
        {
            Undo.RecordObject(target, "Erase Multi-Terrain Vegetation");
            int total = 0;
            for (int i = 0; i < selectedTerrains.Count; i++)
            {
                if (selectedTerrains[i] == null || selectedTerrains[i].terrainData == null) continue;
                total += target.EraseInPolygon(GetTerrainPolygon(selectedTerrains[i]), GetEraseProfileFilter());
            }
            Debug.Log($"Vegetation: Erased {total:N0} instances from {selectedTerrains.Count} terrain(s).");
            EditorUtility.SetDirty(target);
            SceneView.RepaintAll();
        }

        void HandleTerrainTabScene(SceneView sceneView)
        {
            // Draw outlines for each selected terrain
            for (int i = 0; i < selectedTerrains.Count; i++)
            {
                var t = selectedTerrains[i];
                if (t == null || t.terrainData == null) continue;
                Vector3 pos = t.transform.position;
                Vector3 sz = t.terrainData.size;
                bool isActive = i == _activeMaskTerrainIdx;
                Handles.color = isActive ? new Color(0.3f, 0.8f, 1f, 0.9f) : new Color(0.6f, 0.6f, 0.6f, 0.4f);
                Handles.DrawPolyLine(
                    new Vector3(pos.x,        pos.y + 0.5f, pos.z),
                    new Vector3(pos.x + sz.x, pos.y + 0.5f, pos.z),
                    new Vector3(pos.x + sz.x, pos.y + 0.5f, pos.z + sz.z),
                    new Vector3(pos.x,        pos.y + 0.5f, pos.z + sz.z),
                    new Vector3(pos.x,        pos.y + 0.5f, pos.z)
                );
                if (isActive)
                    Handles.Label(pos + new Vector3(sz.x * 0.5f, 2f, sz.z * 0.5f), t.name,
                        new GUIStyle(GUI.skin.label)
                        {
                            normal = { textColor = new Color(0.3f, 0.8f, 1f) },
                            fontStyle = FontStyle.Bold
                        });
            }

            // Draw mask zones for all terrains
            if (target != null)
            {
                for (int ei = 0; ei < target.terrainMaskEntries.Count; ei++)
                {
                    var entry = target.terrainMaskEntries[ei];
                    if (entry == null || entry.terrain == null) continue;
                    for (int zi = 0; zi < entry.zones.Count; zi++)
                    {
                        var zone = entry.zones[zi];
                        Handles.color = zone.isExclusion
                            ? new Color(1f, 0.2f, 0.2f, 0.2f)
                            : new Color(0.2f, 1f, 0.2f, 0.2f);
                        Handles.DrawSolidDisc(zone.center, Vector3.up, zone.radius);
                        Handles.color = zone.isExclusion
                            ? new Color(1f, 0.2f, 0.2f, 0.7f)
                            : new Color(0.2f, 1f, 0.2f, 0.7f);
                        Handles.DrawWireDisc(zone.center, Vector3.up, zone.radius);
                    }
                }
            }

            if (!_terrainMaskPainting || targetTerrain == null)
            {
                sceneView.Repaint();
                return;
            }

            Event e = Event.current;
            int controlID = GUIUtility.GetControlID(FocusType.Passive);
            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            bool hitTerrain = TryGetPaintHit(ray, out RaycastHit hit);

            if (hitTerrain)
            {
                Color brushCol = _terrainMaskIsExclusion
                    ? new Color(1f, 0.2f, 0.2f, 0.35f)
                    : new Color(0.2f, 1f, 0.2f, 0.35f);
                Handles.color = brushCol;
                Handles.DrawSolidDisc(hit.point, Vector3.up, _terrainMaskBrushRadius);
                Handles.color = new Color(brushCol.r, brushCol.g, brushCol.b, 0.9f);
                Handles.DrawWireDisc(hit.point, Vector3.up, _terrainMaskBrushRadius);
                Handles.Label(hit.point + Vector3.up * 2f,
                    _terrainMaskIsExclusion ? "Exclude" : "Include",
                    new GUIStyle(GUI.skin.label)
                    {
                        normal = { textColor = _terrainMaskIsExclusion ? Color.red : Color.green },
                        fontStyle = FontStyle.Bold
                    });
            }

            if (e.type == EventType.ScrollWheel)
            {
                _terrainMaskBrushRadius = Mathf.Clamp(_terrainMaskBrushRadius - e.delta.y * 0.5f, 0.5f, 100f);
                e.Use();
                Repaint();
            }

            if ((e.type == EventType.MouseDown || e.type == EventType.MouseDrag) && e.button == 0 && hitTerrain)
            {
                GUIUtility.hotControl = controlID;
                if (Time.realtimeSinceStartup - lastPaintTime > PAINT_INTERVAL || e.type == EventType.MouseDown)
                {
                    lastPaintTime = Time.realtimeSinceStartup;
                    Undo.RecordObject(target, _terrainMaskIsExclusion ? "Paint Exclude Zone" : "Paint Include Zone");
                    var maskEntry = target.GetOrCreateMaskEntry(targetTerrain);
                    maskEntry.zones.Add(new GrassSystem.TerrainMaskZone
                    {
                        isExclusion = _terrainMaskIsExclusion,
                        center      = hit.point,
                        radius      = _terrainMaskBrushRadius
                    });
                    EditorUtility.SetDirty(target);
                    Repaint();
                }
                e.Use();
            }

            if (e.type == EventType.MouseUp && e.button == 0)
            {
                GUIUtility.hotControl = 0;
                e.Use();
            }

            if (e.type == EventType.Layout)
                HandleUtility.AddDefaultControl(controlID);

            sceneView.Repaint();
        }
    }
}
