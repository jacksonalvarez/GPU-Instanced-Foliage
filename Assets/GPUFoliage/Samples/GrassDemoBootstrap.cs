using UnityEngine;

namespace GPUFoliage.Samples
{
    /// <summary>
    /// Minimal scene bootstrap for GPU Foliage demos.
    /// Creates a ground plane (or uses an existing Terrain), a GrassSystem profile,
    /// optional interaction manager, and fills a circular patch of grass.
    /// Attach to any GameObject and call BuildDemo() or enable rebuildOnStart.
    /// </summary>
    public class GrassDemoBootstrap : MonoBehaviour
    {
        [Header("Scene Setup")]
        public bool createGroundIfMissing = true;
        public float groundSize = 40f;
        public Material groundMaterial;
        public LayerMask groundMask = ~0;
        public bool useTerrainBounds = true;

        [Header("Grass")]
        public Material grassMaterial;
        public float grassRadius = 18f;
        public float grassSpacing = 0.45f;
        public float baseScale = 24f;
        public float minScale = 0.8f;
        public float maxScale = 1.35f;
        public float maxRenderDistance = 90f;

        [Header("Interaction")]
        public bool createInteractionManager = true;
        public GrassInteractionManager.InteractionMode interactionMode = GrassInteractionManager.InteractionMode.ComputeRT;
        public ComputeShader interactionCompute;
        public bool createDemoCube = true;

        [Header("Actions")]
        public bool rebuildOnStart = true;

        void Start()
        {
            if (Application.isPlaying && rebuildOnStart)
                BuildDemo();
        }

        [ContextMenu("Build Demo")]
        public void BuildDemo()
        {
            GameObject ground = EnsureGround();
            Terrain terrain = FindFirstObjectByType<Terrain>();
            Vector3 fillCenter = GetFillCenter(ground, terrain);
            float fillRadius = GetFillRadius(terrain);

            GrassSystem grassSystem = EnsureGrassSystem();
            EnsureGrassProfile(grassSystem);

            grassSystem.ClearAll();
            grassSystem.activeProfileIndex = 0;
            grassSystem.fillSpacing = grassSpacing;
            grassSystem.maxRenderDistance = maxRenderDistance;

            int added;
            if (terrain != null)
                added = ApplyGrassToTerrain(grassSystem, terrain);
            else
                added = grassSystem.ProceduralFill(fillCenter, fillRadius, groundMask, grassSpacing);

            grassSystem.ForceEnsureRendering();

            if (createInteractionManager)
                EnsureInteractionManager();

            if (createDemoCube)
                EnsureDemoCube(ground, terrain, fillCenter);

            Debug.Log($"[GrassDemoBootstrap] Build complete. Added {added} grass instances at center={fillCenter}, radius={fillRadius}.");
        }

        GameObject EnsureGround()
        {
            if (FindFirstObjectByType<Terrain>() != null)
                return null;

            GameObject ground = GameObject.Find("GrassDemoGround");
            if (ground != null) return ground;
            if (!createGroundIfMissing) return null;

            ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "GrassDemoGround";
            ground.transform.position = Vector3.zero;
            ground.transform.localScale = new Vector3(groundSize / 10f, 1f, groundSize / 10f);

            if (groundMaterial != null)
            {
                var renderer = ground.GetComponent<MeshRenderer>();
                if (renderer != null) renderer.sharedMaterial = groundMaterial;
            }

            return ground;
        }

        Vector3 GetFillCenter(GameObject ground, Terrain terrain)
        {
            if (terrain != null && useTerrainBounds)
            {
                Vector3 size = terrain.terrainData.size;
                Vector3 pos = terrain.transform.position;
                float centerX = pos.x + size.x * 0.5f;
                float centerZ = pos.z + size.z * 0.5f;
                float centerY = terrain.SampleHeight(new Vector3(centerX, pos.y, centerZ)) + pos.y;
                return new Vector3(centerX, centerY, centerZ);
            }
            if (ground != null) return ground.transform.position;
            return Vector3.zero;
        }

        float GetFillRadius(Terrain terrain)
        {
            if (terrain != null && useTerrainBounds)
            {
                Vector3 size = terrain.terrainData.size;
                float radius = Mathf.Min(size.x, size.z) * 0.45f;
                return Mathf.Max(radius, grassRadius);
            }
            return grassRadius;
        }

        int ApplyGrassToTerrain(GrassSystem grassSystem, Terrain terrain)
        {
            Vector3 pos = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            Vector3[] polygon = new[]
            {
                new Vector3(pos.x, pos.y, pos.z),
                new Vector3(pos.x + size.x, pos.y, pos.z),
                new Vector3(pos.x + size.x, pos.y, pos.z + size.z),
                new Vector3(pos.x, pos.y, pos.z + size.z),
            };
            return grassSystem.PaintInPolygon(polygon, groundMask);
        }

        GrassSystem EnsureGrassSystem()
        {
            GrassSystem grassSystem = FindFirstObjectByType<GrassSystem>();
            if (grassSystem != null) return grassSystem;

            var go = new GameObject("GrassSystem");
            grassSystem = go.AddComponent<GrassSystem>();
            grassSystem.showDebugGizmos = true;
            grassSystem.showLODStats = true;
            grassSystem.lodMidDistance = maxRenderDistance * 0.4f;
            grassSystem.lodFarDistance = maxRenderDistance * 0.7f;
            return grassSystem;
        }

        void EnsureGrassProfile(GrassSystem grassSystem)
        {
            if (grassSystem.profiles.Count > 0)
            {
                var existing = grassSystem.profiles[0];
                existing.baseScale = baseScale;
                existing.minScale = minScale;
                existing.maxScale = maxScale;
                if (grassMaterial != null) existing.material = grassMaterial;
                if (existing.mesh == null) existing.mesh = BuildGrassBladeMesh();
                grassSystem.profiles[0] = existing;
                return;
            }

            var profile = new GrassSystem.VegetationProfile
            {
                name = "Demo Grass",
                type = GrassSystem.VegetationType.Grass,
                mesh = BuildGrassBladeMesh(),
                material = grassMaterial != null ? grassMaterial : CreateFallbackGrassMaterial(),
                baseScale = baseScale,
                minScale = minScale,
                maxScale = maxScale,
                maxSlopeAngle = 25f,
                surfaceOffset = 0f,
                alignToSurface = false,
                randomColorTint = false,
            };
            grassSystem.profiles.Add(profile);
        }

        void EnsureInteractionManager()
        {
            GrassInteractionManager manager = FindFirstObjectByType<GrassInteractionManager>();
            if (manager == null)
            {
                var go = new GameObject("GrassInteraction");
                manager = go.AddComponent<GrassInteractionManager>();
            }
            manager.mode = interactionMode;
            manager.interactionCompute = interactionCompute;
            manager.showDebugGizmos = true;
            manager.showRTPreview = true;
        }

        void EnsureDemoCube(GameObject ground, Terrain terrain, Vector3 fillCenter)
        {
            GameObject cube = GameObject.Find("GrassDemoCube");
            if (cube == null)
            {
                cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cube.name = "GrassDemoCube";
                cube.transform.position = new Vector3(fillCenter.x, fillCenter.y + 0.75f, fillCenter.z);
                cube.transform.localScale = new Vector3(1.5f, 1.5f, 1.5f);
                cube.AddComponent<Rigidbody>().constraints = RigidbodyConstraints.FreezeRotation;
            }

            if (cube.GetComponent<GrassInteractor>() == null)
            {
                var interactor = cube.AddComponent<GrassInteractor>();
                interactor.radius = 3f;
                interactor.strength = 1f;
            }

            if (terrain != null)
            {
                float y = terrain.SampleHeight(fillCenter) + terrain.transform.position.y;
                cube.transform.position = new Vector3(fillCenter.x, y + 0.75f, fillCenter.z);
                return;
            }

            if (ground != null)
                cube.transform.position = new Vector3(fillCenter.x, ground.transform.position.y + 0.75f, fillCenter.z);
        }

        static Mesh BuildGrassBladeMesh()
        {
            float width = 0.04f;
            float height = 0.12f;
            var mesh = new Mesh { name = "GrassDemoBlade" };
            mesh.vertices = new[]
            {
                new Vector3(-width, 0, 0), new Vector3(width, 0, 0), new Vector3(width, height, 0), new Vector3(-width, height, 0),
                new Vector3(0, 0, -width), new Vector3(0, 0, width), new Vector3(0, height, width), new Vector3(0, height, -width),
            };
            mesh.triangles = new[]
            {
                0,2,1, 0,3,2, 0,1,2, 0,2,3,
                4,6,5, 4,7,6, 4,5,6, 4,6,7,
            };
            mesh.uv = new[]
            {
                new Vector2(0,0), new Vector2(1,0), new Vector2(1,1), new Vector2(0,1),
                new Vector2(0,0), new Vector2(1,0), new Vector2(1,1), new Vector2(0,1),
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        static Material CreateFallbackGrassMaterial()
        {
            Shader shader = Shader.Find("Custom/Grass Instanced");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Lit");

            Material material = new Material(shader);
            material.name = "GrassDemoMaterial";
            material.enableInstancing = true;
            if (material.HasProperty("_TopColor"))
                material.SetColor("_TopColor", new Color(0.45f, 0.75f, 0.2f, 1f));
            if (material.HasProperty("_BottomColor"))
                material.SetColor("_BottomColor", new Color(0.1f, 0.25f, 0.05f, 1f));
            if (material.HasProperty("_MaxDrawDistance"))
                material.SetFloat("_MaxDrawDistance", 120f);
            if (material.HasProperty("_FadeStartDistance"))
                material.SetFloat("_FadeStartDistance", 80f);
            return material;
        }
    }
}
