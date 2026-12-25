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
