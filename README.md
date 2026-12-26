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
(`UC.WorldFirst.Margins.<graphHash>.<spacing>`, stable graph hash via `EditorJsonUtility` in the
Editor) so a repeat build of the same graph and spacing skips the probe. On the probe-skipped
path a 33 x 33 drainage warm-up runs first so the shared whole-world drainage solves are cached
before the big tile (`drainageSolves=0`, same peak and hashes as the cold path; v11q).
`UC_WORLDFIRST_SKIP_PROBE=1` skips the probe for testing and `UC_WORLDFIRST_SKIP_MARGIN_CACHE=1`
ignores the cache. `UC_CLASSIC_EROSION=1` switches the erosion branches for A/B comparison.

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
- **Warm-build skip fixed (v11m–v11r)**: stable graph content hash (`EditorJsonUtility` in the
  Editor) + stable fixture node ids, so a repeat build reuses 21 cached margins and skips the
  probe. Warm-skip regression (tile 111.4 s / 605.7 MB, drainageSolves=6) traced to the six
  whole-world drainage solves running inside the big tile; fixed with a 33 x 33 drainage warm-up
  before the tile (v11q: drainage 56.5 s + tile 66.7 s, peak 511,370,123 B, computes 167,
  drainageSolves=0, hashes identical to v10, seams 0 m). `UC_TRACE_WINDOWS=1` window trace kept.
  Classic-erosion compare (v11r): hashes change, time/memory/seams unchanged.
- **Row parallelism (v12, output-identical)**: five nodes now run independent rows/columns on the
  CPU pool during World First only (`WorldFirstContext.Spacing > 0f`; normal chunk builds stay
  sequential): noise creators (`NoiseCreatorBase`), Glacial Carve (per-line sliding windows with a
  per-worker queue), `WorldDrainage.ReadAtChunkCancellable`/`ReadLabelsAtChunk`, Lake Basin bed loop,
  River Banks band loop. Warm 2x2 @513: graph 123.1 -> 91.9 s (warm-up 56.5 -> 46.4 s, tile
  66.7 -> 45.4 s, bench wall 128.5 -> 96.8 s), managed peak unchanged 511,370,123 B, tile hashes
  identical to v10, seams 0 m, compile 0 errors / 0 warnings. Detail:
  `Reports/worldfirst_v12_report.txt`.
- **Reopen persistence (verified)**: `-Step reopen` reopens `WorldFirstScene.unity` with `roots=1`,
  `dirty=False`; all 4 tiles reload from disk with the same hashes, min/max/mean, 0 m seams and restored
  neighbour links, material, grouping and `autoConnect`. A hydrology row-parallel attempt (v13) was
  output-identical but gave no time gain (River Network is domino-limited by priority flood / topological
  accumulation) and was reverted; detail in `Reports/worldfirst_v13_report.txt`.

## Known open items
- Probe phase peak 302.7 MB (target ~150 MB): River Network reservation is still an upper bound
  (142.6 MB reserved vs 59.3 MB actual `WorldFields`).
- Tile-phase peak 511.6 MB: `WorldFields` 59.3 MB, `ChannelGraphPublication` 29.9 MB,
  `WorldDrainage` 16.8 MB, 9.4 MB matrices.
- CPU/wall: row parallelism (v12) cut tile time 32 % and graph time 25 %; still sequential:
  Droplet Erosion rounds (deterministic schedule; 2x2 bins on the warm-up/probe grids make the
  colour phases single-block), `SpreadLinear` chamfer, `WaterBankSeat.Apply` sweeps,
  `Hydrology.FillDepressions`/`FlowAccumulation`, Thermal Erosion native pass. v12 is the maximum
  parallelism that keeps every tile hash and seam bit-identical.
- Updated 20 x 20 km estimates from v12: 100 tiles of 2 km @513 ~20 min (was ~30 min);
  400 tiles of 1 km @513 ~76 min (was ~2 h).
- Water surfaces (ocean/lake), trees and grass are not created by Build World First yet
  (plan: `Reports/` and the World First fix plan).

## License
© Phoenix22-4. All rights reserved. Published for review and development collaboration.

## Test logs and reports
`Reports/` holds the World First batch results for review: `worldfirst_v11_report.txt` (v11 cold/warm
summary), `worldfirst_v11m_v11r_report.txt` (warm-build fix, v11r screenshots, classic-erosion compare),
`worldfirst_v12_report.txt` (row parallelism: timings, per-node before/after, memory),
`worldfirst_v13_report.txt` (hydrology attempt reverted + reopen persistence check) and the raw `UC_WORLDFIRST_V11*_BUILD.log`, `UC_WORLDFIRST_V11*_DATA.txt` (per-node timings,
ProductMemory live sets, heap before/after, tile and seam hashes), the 1 Hz process-memory CSVs and
the four build screenshots `worldfirst_build_{top,tilt,corner,edge}.png` in `worldfirst_v11r_20261226/`.
