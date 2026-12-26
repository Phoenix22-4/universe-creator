# Performance notes — terrain build (20 x 20 km, 400 chunks, 513 samples)

## Measured (owner's open Unity Editor, 16 GB laptop)

| Item | Value |
|---|---|
| World | 400 chunks, each 513 x 513 height samples (263,169 samples/chunk), 1 km tiles |
| Full build wall clock | 11,700 s for 95 % of chunks (~380 chunks) -> 30.8 s per chunk |
| Per-cell cost | ~117 microseconds per height sample |
| Throughput | ~8,500 samples/s wall clock |
| Active workers | `maxConcurrentChunks = 2` (each chunk chain single-threaded on a Task.Run worker) |
| Peak process memory | ~7.2 GB (managed heap peak ~2.5 GB) on a 16 GB machine + 8 GB pagefile |
| Reference: same grid, heights + 2 talus sweeps only, Parallel.For over all cores | 431 s total (~1.08 s per tile) |

## Known cost centres (read from the node sources; per-node ms split not yet instrumented)

- The whole 30-node chain is evaluated per chunk, with ghost-margin padding re-solved at borders.
- Droplet erosion: 30,000 raindrops x up to 48 steps per chunk.
- Thermal erosion: 8 iterations x 8 neighbours; Glacial carve: 3 iterations.
- Hydrology (256 drainage), river solve/courses, lake fill/basin, 2x water bank seat.
- Biome classifier + 8-layer splat + native TerrainData allocation/upload on the main thread.
- Only 2 chunks run concurrently.

## Goal

Profile per node, then restructure the core/pipeline (shared whole-world fields, parallel chunk
application, right-sized erosion/hydrology) so a full 20 x 20 km build takes minutes, not hours.

## Measured 2026-12-25 — World First 2 x 2 tiles @ 513 (20 km, seed 55117, isolated batch)

| Item | v10_final | v11 |
|---|---|---|
| Graph wall | 112.6 s (probe 53.9, tile 58.8) | 116.8–136.5 s (probe 58.3–66.9, tile 58.5–69.6) |
| ProductMemory peak | 579,682,829 B | 511,649,503 B |
| Probe-phase peak | 579,682,829 B | 302,724,173 B |
| Process max WS (1 Hz sampler) | 3,116,146,688 B | 3,134,570,496 B |
| Process max private | 3,484,348,416 B | 3,703,083,008 B |
| CPU / wall | 254.4 / 143.5 = 1.77 cores | 478.5 / 178.4 = 2.68 cores |
| Tile hashes | 4D922261C0325D25, 464C52EFC56CB081, 627913311D47B99D, 05AD94C514FEF059 | identical |
| Seams | 0 m | 0 m |

Probe per-node exclusive (v11): Droplet 19.1 s, River Network 14.9 s, Glacial Carve 7.8 s,
Lake Fill 4.0 s, Thermal 3.2 s, Hydrology Spawner 3.0 s, Simplex x2 ~2.4 s, Tectonic 2.3 s;
`PROBE TOTAL nodes=39 computes=324 exclusiveMs=66,744.9`.

Tile per-node exclusive (v11): Droplet 11.3 s, River Network 8.1 s, Lake Fill 6.5 s,
Glacial Carve 6.3 s, Lake Basin 5.1 s, River Banks 4.4 s, Hydrology Spawner 3.7 s,
Water Bank Seat 3.7 s, Thermal 3.0 s, Simplex x2 1.9 s each, Biome Splat 1.6 s, River Fill 1.7 s.

Tile-phase live set at peak (v11): `WorldFields` 59.3 MB, `ChannelGraphPublication` 29.9 MB,
`WorldDrainage` 16.8 MB, several 9.4 MB `Matrix` views; 69 entries, pinned 367.8 MB,
eligible 83.6 MB, evictions 0.

Heap (v11): afterEvaluate managedForced 634 MB, beforeSave 1,172 MB, afterRelease 549 MB,
afterBuild 549 MB; unityAllocated 545 MB / unityReserved 951 MB.

Next: (1) cut the remaining probe reservation (River Network 136 B/cell reserved vs ~120 B/cell
actual), (2) parallelise hydrology nodes with `WorldParallel.Rows`, (3) stable margin-cache key,
(4) water surfaces, trees, grass in World First.

## Measured 2026-12-25/26 — v11m–v11r (warm-build margin cache + drainage warm-up, 2 x 2 @ 513)

| Item | v10_final | v11m cold | v11n warm (bug) | v11q warm (fixed) | v11r classic erosion |
|---|---|---|---|---|---|
| Graph s (probe / warm-up / tile) | 112.6 (53.9 / - / 58.8) | 126.3 (60.9 / - / 65.5) | 111.4 (skipped / - / 111.4) | 123.1 (0 / 56.5 / 66.7) | 124.9 (0 / 58.0 / 66.9) |
| ProductMemory peak B | 579,682,829 | 511,370,123 | 605,736,967 | 511,370,123 | 511,377,727 |
| computes / drainageSolves | 167 / 0 | 167 / 0 | 282 / 6 | 167 / 0 | 167 / 0 |
| Process max WS B | 3,116,146,688 | 3,047,256,064 | 3,092,537,344 | 3,007,639,552 | 2,963,054,592 |
| Process max private B | 3,484,348,416 | 3,451,740,160 | 3,550,359,552 | 3,412,377,600 | 3,363,971,072 |
| CPU s | 254.4 | 280.3 | 258.3 | 270.6 | 275.2 |
| Tile hashes | baseline | identical | identical | identical | all 4 changed |
| Seams | 0 m | 0 m | 0 m | 0 m | 0 m |

- Warm skip works: graph content hash `E2810AF49BA5EFE1` is stable across runs (Editor
  `EditorJsonUtility` node hash + stable fixture node ids); 21 cached margins skip the probe.
- Warm-skip bug (v11n/v11o): without the probe the six whole-world drainage solves ran inside the
  big tile; their coarse windows entered the tile's window cache (+94 MB, tile 111-112 s,
  drainageSolves=6). Fix v11q: 33 x 33 drainage warm-up with margins cleared fills the shared
  drainage cache first (drainage 56.5 s, tile 66.7 s, drainageSolves=0, peak and hashes = cold).
- Net gain of the warm path is small (123.1 vs 126.3 s) because the warm-up is a small-grid run of
  the same graph; the value is that the probe is skipped while peak/CPU stay at the cold levels.
- Remaining targets: probe-phase peak 302.7 MB vs ~150 MB (River Network 136 B/cell reservation,
  142.6 MB, vs 59.1 MB `WorldFields` actual); CPU/wall ~2.1-2.7 cores vs >= 4 (hydrology nodes and
  the warm-up are sequential).

## Measured 2026-12-26 — v12 row parallelism (warm path, 2 x 2 @ 513, output-identical)

Five nodes run independent rows/columns on the CPU pool in World First only (`WorldFirstContext.Spacing > 0f`):
`NoiseCreatorBase` rows, Glacial Carve sliding-window lines (per-worker queue), `WorldDrainage.ReadAtChunkCancellable`
+ `ReadLabelsAtChunk` rows, Lake Basin bed rows, River Banks band rows.

| Item | v11q warm | v12 warm | Change |
|---|---|---|---|
| Graph s (warm-up / tile) | 123.1 (56.5 / 66.7) | 91.9 (46.4 / 45.4) | -25.3 % (-17.8 % / -31.9 %) |
| Bench wall s | 128.5 | 96.8 | -24.7 % |
| ProductMemory peak B | 511,370,123 | 511,370,123 | identical |
| heapAfterSave B | 1,199,267,840 | 829,202,432 | -31 % |
| Process max WS B | 3,007,639,552 | 3,116,589,056 | +3.6 % |
| Process max private B | 3,412,377,600 | 3,541,913,600 | +3.8 % |
| CPU s | 270.6 | 253.4 | -6.4 % |
| Tile hashes | v10 set | same 4 | identical |
| Seams | 0 m | 0 m | identical |

Tile per-node exclusive, v11q -> v12 ms: Simplex 1,858/1,755 -> 199/196; River Network 7,746 -> 2,875;
Lake Fill 6,219 -> 2,967; Hydrology Spawner 3,179 -> 1,614; Glacial Carve 4,727 -> 3,294;
Lake Basin 5,163 -> 4,222; River Banks 4,795 -> 4,113; River Fill 2,141 -> 419;
Droplet 11,141 -> 10,151 (already parallel); Thermal 2,852 -> 2,537; Water Bank Seat 2,932 + 2,545 -> 2,286 + 2,984.

Memory: managed peak identical; per-worker sliding-window queue only (int[max(resX,resZ)], 8 KB at 2049).
Process WS/private rose ~3.6-3.8 % while heapAfterSave fell 31 %: the faster run exits before the GC trims.
Still sequential: Droplet rounds schedule, `SpreadLinear` chamfer, `WaterBankSeat.Apply` sweeps,
`Hydrology.FillDepressions`/`FlowAccumulation`, Thermal native pass. Logs/DATA/CSV in `Reports/worldfirst_v12_20261226/`.

## Measured 2026-12-26 — v13 hydrology attempt (reverted) + reopen persistence check

- v13 (Math/Hydrology.cs FlowDirection rows + RiverFlowDirection two-phase row-parallel): compile EXIT 0 (0 errors / 0 warnings),
  warm build EXIT 0, tile hashes identical (4D922261C0325D25 / 464C52EFC56CB081 / 627913311D47B99D / 05AD94C514FEF059),
  seams 0 m, ProductMemory peak identical 511,370,123 B. Graph 93.3 s vs v12 91.9 s (warm-up 46.3 vs 46.4, tile 47.0 vs 45.4):
  no gain, so Hydrology.cs was restored byte-identical to the v12 source.
- Reopen step (-Step reopen): EXIT 0, 63.8 s, scene WorldFirstScene.unity opened oots=1 dirty=False; 4 tiles re-read
  with the same hashes and min/max/mean, 4 seams 0 m, neighbour links / material / grouping / autoConnect restored, RESULT ok=True.
- Evidence: Reports/worldfirst_v13_20261226/ and Reports/worldfirst_v13_report.txt.
- Max parallelism = v12. Warm-up 46.4 s is dominated by Droplet (17.1 s probe, 2 x 2 bins so colour phases are single-block)
  and River Network (10.2 s probe, priority flood + topological accumulation + lake pass).
- Updated 20 x 20 km estimates: 100 tiles of 2 km @513 ~20 min; 400 tiles of 1 km @513 ~76 min (plus ~4-5 % save/setup).