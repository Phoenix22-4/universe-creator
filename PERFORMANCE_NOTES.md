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
