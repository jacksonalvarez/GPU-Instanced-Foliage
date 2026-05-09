# Changelog

All notable changes to GPU Foliage will be documented here.

## [1.0.0] — 2026-05-02

### Added
- `GrassSystem` — GPU-instanced renderer for grass, ivy, and flowers
- `GrassInteractionManager` — Analytical and Compute RT interaction modes
- `GrassInteractor` — Per-object velocity-tracked interactor with impact burst
- `GrassPainterEditor` — Scene-view Brush / Path / Polygon / Terrain fill painter
- `GrassInstanced.shader` — URP grass shader with wind, interaction, color ramp, LOD debug
- `GrassInteraction.compute` — CSStamp + CSDecay kernels
- `GrassDemoBootstrap` — Runtime demo scene bootstrapper
- `GrassTestRunner` — WASD third-person controller for interaction testing
- Assembly definitions for Runtime, Editor, and Samples
