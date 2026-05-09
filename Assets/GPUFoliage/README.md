# GPU Foliage — Instanced Vegetation System

**Version 1.0.0 | Unity 2022.3+ | URP**

GPU-instanced grass, ivy, and flowers with frustum/distance culling, interactive bending, a full Scene-view painter, terrain fill, and 3-tier LOD. Zero dependencies beyond URP.

---

## Features

- **GPU Instancing** — up to 200 000 instances per `GrassSystem` with `Graphics.DrawMeshInstanced`
- **3-tier LOD** — near / mid / far distance density reduction; configurable radii
- **Frustum + distance culling** — spatial chunks, no per-instance CPU tests
- **Multiple vegetation types** — Grass, Ivy (wall-climbing), Flower (per-instance color tint)
- **Multiple profiles per system** — mix grass types, flowers, and ivy in one renderer
- **Interactive bending** — two modes:
  - **Analytical** — up to 64 interactors, zero RT overhead
  - **Compute RT** — persistent trail texture, directional bend, adjustable decay
- **Vegetation Painter window** — Brush, Path / Polygon, Procedural fill modes, Terrain fill with cancelable batch progress
- **Terrain-aware** — samples height and normal from Unity Terrain for slope rejection and correct placement
- **Edit-mode debug view** — lightweight billboard markers in edit mode so the scene stays fast

---

## Quick Start

### 1. Add a GrassSystem

1. Create an empty `GameObject` → `Add Component` → **GrassSystem**
2. In the Inspector, add a **Vegetation Profile**
3. Assign a mesh (e.g. a simple quad / blade) and a material using the **GrassInstanced** shader

### 2. Open the Painter

`GPU Foliage > Vegetation Painter`

Select your `GrassSystem`, pick a Ground Layer, then switch to **Brush** mode and click **Start Painting**.

### 3. Enable Interaction (optional)

1. Add a **GrassInteractionManager** to any scene GameObject
2. Assign `GrassInteraction.compute` to the **Interaction Compute** field (or leave it blank for Analytical-only)
3. Add a **GrassInteractor** to your player / character — it auto-registers

---

## Package Contents

```
GPUFoliage/
  Runtime/
    GrassSystem.cs              — GPU instancing renderer + placement API
    GrassInteractionManager.cs  — Singleton interaction manager (Analytical / ComputeRT)
    GrassInteractor.cs          — Per-object interactor with velocity + impact burst
    GPUFoliage.Runtime.asmdef
  Editor/
    GrassPainterEditor.cs       — Scene-view vegetation painter window
    GPUFoliage.Editor.asmdef
  Shaders/
    GrassInstanced.shader       — URP grass shader (wind, interaction, LOD debug, color ramp)
    GrassInteraction.compute    — CSStamp + CSDecay kernels for ComputeRT mode
  Samples/
    GrassDemoBootstrap.cs       — Runtime auto-setup script for demo scenes
    GrassTestRunner.cs          — WASD third-person controller for testing interaction
    GPUFoliage.Samples.asmdef
  package.json
  README.md
  CHANGELOG.md
  LICENSE.md
```

---

## Shader Properties (GrassInstanced)

| Property | Description |
|---|---|
| `_TopColor` / `_BottomColor` | Vertical gradient colors |
| `_AltTopColor` / `_AltBottomColor` | Second palette for variation |
| `_PaletteMix` | Blend between the two palettes |
| `_HueShift` / `_SaturationRange` / `_BrightnessRange` | HSV per-instance variation |
| `_WindSpeed` / `_WindStrength` | World-space wind |
| `_MaxDrawDistance` / `_FadeStartDistance` | Distance-based fade |
| `_InteractionBendStrength` / `_InteractionFlatten` | Interaction response |
| `_LODMidDistance` / `_LODDebug` | LOD debug tint (green→yellow→red) |

---

## GrassSystem Public API

```csharp
// Placement
void PaintAt(Vector3 center, LayerMask groundMask)
int  PaintAlongPath(Vector3[] path, LayerMask groundMask)
int  PaintInPolygon(Vector3[] polygon, LayerMask groundMask)
int  PaintOnTerrain(Terrain terrain, Vector3[] polygon = null)
int  ProceduralFill(Vector3 center, float radius, LayerMask groundMask, float spacing)

// Erasure
void EraseAt(Vector3 center, float radius, int profileFilter = -1)
int  EraseAlongPath(Vector3[] path, int profileFilter = -1)
int  EraseInPolygon(Vector3[] polygon, int profileFilter = -1)
int  ProceduralErase(Vector3 center, float radius, int profileFilter = -1)
void ClearAll(int profileFilter = -1)

// Bulk placement
bool TryAddInstance(Vector3 position, Vector3 normal, float occupyCellSize = -1f)
void FinalizePlacement()
void ForceEnsureRendering()

// Properties
int  InstanceBudgetRemaining { get; }
VegetationProfile ActiveProfile { get; }
```

---

## Interaction Shader Globals

Set automatically by `GrassInteractionManager` each frame:

| Global | Description |
|---|---|
| `_GrassInteractionMode` | 0=off, 1=analytical, 2=computeRT |
| `_GrassInteractorCount` | Number of active analytical interactors |
| `_GrassInteractorPositions[64]` | xyz=world pos, w=radius |
| `_GrassInteractorData[64]` | x=radius, y=strength, z=velX, w=velZ |
| `_GrassInteractionTex` | ComputeRT interaction texture |
| `_GrassInteractionParams` | x=worldMinX, y=worldMinZ, z=1/size, w=size |

---

## Requirements

- Unity 2022.3 LTS or newer
- Universal Render Pipeline (URP) 14.x+
- Compute shader support (most desktop / console / modern mobile)
- For `GrassTestRunner`: Unity Input System package

---

## License

See [LICENSE.md](LICENSE.md).

---

## Changelog

See [CHANGELOG.md](CHANGELOG.md).
