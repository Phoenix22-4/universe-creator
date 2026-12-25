# Universe Creator (UC) — Terrain World Engine (source only)

Universe Creator is a procedural world-building toolkit for Unity (Unity 6 / URP) by Phoenix22-4:
a node-graph terrain engine covering tectonics, noise, glacial carving, droplet & thermal
erosion, hydrology, rivers/lakes, climate, biomes and terrain splatting, plus lighting,
weather and astronomy nodes.

This public repository contains the **scripts and code only** (C# runtime/editor sources,
shaders, HLSL, graph templates, the native thermal-erosion source). The 600 MB of sample
content (photogrammetry surfaces, trees, shrubs, rocks, grass) is **not** included.

## Layout
- `Assets/UniverseCreator/Core/Runtime` — runtime nodes, terrain ChunkManager, hydrology, erosion, biome/climate, lighting, weather
- `Assets/UniverseCreator/Core/Editor` — inspectors, windows, diagnostics/self-tests
- `Assets/UniverseCreator/Core/Editor/Native~` — native thermal erosion (C++ source + built DLLs)
- `Assets/UniverseCreator/Shaders` — terrain, water, sky, vegetation shaders (URP)
- `Assets/UniverseCreator/Graphs` — node-graph templates (terrain, lighting, texture, vegetation)
- `Assets/UniverseCreator/Resources` — star catalogue data used by the astronomy nodes
- `Assets/UniverseCreator/Documentation.md`, `Manual.html` — documentation

## Build World First (20 km world from one graph)
`Window > Universe Creator > Build World First` (`Core/Editor/Windows/UCWorldFirstBuilderWindow.cs`)
evaluates the whole terrain graph as one height grid and cuts it into saved Unity terrains
(`Assets/UniverseCreatorGenerated/WorldFirst/<stamp>/Terrain_x_z.asset` + `WorldFirstScene.unity`).
Neighbouring tiles copy the same edge samples, so seams are 0 m. A tiny 65-sample probe tile
runs first to learn each node's ghost margin; the margins are cached in EditorPrefs
(`UC.WorldFirst.Margins.<graphHash>.<spacing>`) so a repeat build of the same graph and
spacing skips the probe. `UC_WORLDFIRST_SKIP_PROBE=1` skips it for testing and
`UC_WORLDFIRST_SKIP_MARGIN_CACHE=1` ignores the cache.

Batch driver (isolated snapshot project only): `UCWorldBuildDriver.RunWorldFirstBatch`
(`Core/Editor/Diagnostics/UCWorldBuildDriver.WorldFirstBench.cs`) builds the 20 km fixture,
logs per-node timings (`NODE ... inclusiveMs/exclusiveMs`, `PROBE node ...`, `PROBE TOTAL`),
ProductMemory live sets at each peak, heap before/after (`HEAP ...`), `TIMING probeMs=... tileMs=...`
and tile/seam hashes, and writes `Logs/UC_WORLDFIRST_BENCH_<stamp>_DATA.txt`.

## Performance focus
The terrain build is evaluated per chunk (`ChunkManager`) through the node graph. Open work in this
repository: profiling and improving the core/pipeline so a 20 x 20 km world (400 chunks x 513 samples)
builds in minutes instead of hours (see `PERFORMANCE_NOTES.md`).

## Changes (2026-12-25, World First v6–v11)
- **Terrain material persisted**: `TerrainBuilder.SavedTileMaterial` saves `UC_DefaultTerrain.mat`
  and assigns it to every tile; survives reopen.
- **Neighbour links restored after reopen**: `UCTerrainNeighborLink` (`ExecuteAlways`) relinks tiles
  by groupingID / position when the scene opens.
- **Build World First path**: 2x2 @513 and 10x10 @257 builds with 0 m seams and identical tile hashes
  across cold/warm runs; 10x10 @257 = 100 tiles in 326 s graph time (v9c).
- **Parallel rows**: `WorldParallel.Rows(WorldFirstContext.Spacing > 0f, ...)` in Biome Splat Output,
  Moisture, Temperature, Climate Baseline, River Fill, Multifractal, Tectonic, Voronoi, WorldShape,
  Droplet drops, Biome membership.
- **Lighting upgrade (GWTS L-01/L-02)**: solar position + air mass + irradiance + colour temperature
  (`SkyModel.cs`), trilight ambient (`AmbientLight.cs`), exposure EV (`ExposureModel.cs`), star
  opacity (`StarSky.cs`), Koschmieder constant (`AtmoConstants.cs`), six weather condition targets
  and classifier (`WeatherVisibility.cs`), day-cycle condition preview (`LightingDayCycleWindow.cs`).
- **Memory (v11)**: product-memory reservations in River Network (`384 -> 136 B/cell`), Lake nodes
  (`64 -> 24 B/cell`) and `WorldDrainage.Compute` (`48 -> 32 B/cell`) now match live arrays;
  builder drops tile outputs and releases the snapshot before saving; heap logged at
  afterEvaluate / beforeSave / afterRelease / afterBuild. 2x2 @513: ProductMemory peak
  579.7 -> 511.6 MB (probe phase 579.7 -> 302.7 MB), process max WS 3.13 GB / private 3.70 GB,
  CPU/wall 2.68 cores (was 1.77).
- **Probe cost (v11)**: probe has its own `UCGenerationMetrics` (per-node probe ms logged),
  margin cache in EditorPrefs, `TIMING probeMs/tileMs/saveMs` reported separately.
  Probe 66.9 s cold; margins learned = 21 nodes.

## Known open items
- Probe phase peak 302.7 MB (target ~150 MB): River Network reservation is still an upper bound
  (142.6 MB reserved vs 59.3 MB actual `WorldFields`).
- Tile-phase peak 511.6 MB: `WorldFields` 59.3 MB, `ChannelGraphPublication` 29.9 MB,
  `WorldDrainage` 16.8 MB, 9.4 MB matrices.
- CPU/wall 2.68 cores (target >= 4): hydrology nodes (River Network, Lake Basin, Lake Fill,
  River Banks, Water Bank Seat, River Fill, Hydrology Spawner, Thermal, Glacial) still sequential.
- Margin cache key uses the graph content hash; cold builds hash differs from warm builds in the
  batch driver (node ids are regenerated per fixture), so the warm-skip test is pending a stable key.
- Water surfaces (ocean/lake), trees and grass are not created by Build World First yet.

## License
© Phoenix22-4. All rights reserved. Published for review and development collaboration.

## Test logs and reports
`Reports/` holds the World First batch results for review: `worldfirst_v11_report.txt` (summary)
and the raw `UC_WORLDFIRST_V11*_BUILD.log`, `UC_WORLDFIRST_V11*_DATA.txt` (per-node timings,
ProductMemory live sets, heap before/after, tile and seam hashes) and the 1 Hz process-memory CSVs.
