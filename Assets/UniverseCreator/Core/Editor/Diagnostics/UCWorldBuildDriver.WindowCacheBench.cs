// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.WindowCacheBench.cs - isolated measurement for the terrain
//  window cache patch (branch fix/window-cache) and the chunk seam problem.
//
//  Entry point (batch mode only): UniverseCreator.Editor.Diagnostics.UCWorldBuildDriver.RunWindowCacheBenchBatch
//
//  Runs on a throwaway in-memory 20 km / 100-chunk fixture built with the SAME
//  settings and graph builders as WorldCreate (GWTS D38 recipe). Nothing is saved
//  in the project, no scene is opened, no asset is written.
//
//    Phase 1  P1_cold_single      cold build of chunk (4,4) through the production worker path
//                                 (GenerationScheduler.RunWorkerAsync + GraphEvaluator.Evaluate on a
//                                 GenerationSnapshot tile, metrics enabled).
//    Phase 2  P2_retained_single  rebuild of chunk (4,4) forwarding Phase 1's accepted retained store
//                                 (the production cross-bake retained cache) -> measures retained hits.
//    Phase 3  P3_block_2x2        cold 2x2 block (4,4) (5,4) (4,5) (5,5), worldLimit = maxConcurrentChunks (2),
//                                 ONE shared WorldDrainageCache (the production bake memo), then RAW
//                                 (un-stitched) seam difference between neighbouring chunks compared with
//                                 the natural step inside a chunk.
//
//  Output: console lines "UC_WINDOWCACHE_BENCH ..." in the Unity log, plus the same
//  text in <project>/Logs/UC_WINDOWCACHE_BENCH_<stamp>_DATA.txt.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UniverseCreator;
using UniverseCreator.Nodes;
using UniverseCreator.TerrainSystem;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        private sealed class BenchTileOutcome
        {
            internal string label;
            internal Coord cell;
            internal bool ok;
            internal string error;
            internal double elapsedMs;       // main-thread stopwatch around queue + worker + await
            internal double workerMs;        // worker body only (GraphEvaluator.Evaluate)
            internal int resX, resZ;
            internal float minM, maxM, meanM;
            internal string splat;
            internal float[,] heightsNorm;   // raw worker output (normalized 0..1), cloned on the main thread
            internal string fingerprint;
        }

        private sealed class BenchTile
        {
            internal TileData tile;
            internal BenchTileOutcome outcome;
        }

        // ------------------------------------------------------------------
        //  Formatting helpers (invariant culture so the data file parses anywhere)
        // ------------------------------------------------------------------

        private static string BenchD(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        private static string BenchV(Vector3 v)
        {
            return BenchD(v.x) + "," + BenchD(v.y) + "," + BenchD(v.z);
        }

        private static string BenchMem(ProductMemoryBudget m)
        {
            return "managed=" + m.ManagedBytes + " native=" + m.NativeBytes + " resident=" + (m.ManagedBytes + m.NativeBytes) +
                " pinned=" + m.PinnedBytes + " peak=" + m.PeakBytes + " limit=" + m.LimitBytes + " evictions=" + m.Evictions;
        }

        private static string BenchOneLine(string s)
        {
            return s == null ? string.Empty : s.Replace("\r", " ").Replace("\n", " | ");
        }

        private static string BenchFingerprint(float[,] h)
        {
            if (h == null) return "null";
            ulong hash = 14695981039346656037UL;
            int rows = h.GetLength(0), cols = h.GetLength(1);
            for (int z = 0; z < rows; z++)
                for (int x = 0; x < cols; x++)
                    hash = unchecked((hash ^ (ulong)BitConverter.SingleToInt32Bits(h[z, x])) * 1099511628211UL);
            return hash.ToString("X16");
        }

        // ------------------------------------------------------------------
        //  Batch entry
        // ------------------------------------------------------------------

        public static async void RunWindowCacheBenchBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Window cache bench requires isolated batch mode.");
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string dataPath = Path.Combine(projectRoot, "Logs", "UC_WINDOWCACHE_BENCH_" + stamp + "_DATA.txt");
            var buffer = new StringBuilder();
            Action<string> log = s =>
            {
                string line = s ?? string.Empty;
                Console.WriteLine("UC_WINDOWCACHE_BENCH " + line);
                buffer.AppendLine(line);
            };

            bool ok = true;
            GameObject root = null;
            var graphs = new List<Graph>();
            GenerationSnapshot snapshot = null;
            WorldDrainageCache drainage = null;
            UniverseCreatorObject world = null;
            var liveTiles = new List<TileData>();
            var summary = new List<string>();
            var totalClock = Stopwatch.StartNew();
            try
            {
                float km = 20f;
                log("START unity=" + Application.unityVersion + " project=" + projectRoot + " batch=" + Application.isBatchMode + " data=" + dataPath);
                log("HOST cores=" + SystemInfo.processorCount + " ramMiB=" + SystemInfo.systemMemorySize + " gfx=" + SystemInfo.graphicsDeviceType + " globalWorkerLimit=" + WorldGenerationScheduler.GlobalWorkerLimit);

                // --- in-memory graphs, same builders as WorldCreate ---
                var lighting = ScriptableObject.CreateInstance<Graph>();
                lighting.name = "Bench_Lighting";
                lighting.SetDomain(UCGraphDomain.LightingClimateWeather);
                graphs.Add(lighting);
                BuildLightingGraph(lighting, km);

                var terrain = ScriptableObject.CreateInstance<Graph>();
                terrain.name = "Bench_Terrain";
                terrain.SetDomain(UCGraphDomain.TerrainWater);
                graphs.Add(terrain);
                BuildMainGraph(terrain, km);
                log("GRAPHS lightingNodes=" + lighting.nodes.Count + " lightingWires=" + lighting.connections.Count +
                    " terrainNodes=" + terrain.nodes.Count + " terrainWires=" + terrain.connections.Count +
                    " requiresTerrainClimate=" + UCWorldGraphBindings.RequiresTerrainClimate(terrain));

                // --- fixture: exactly the WorldCreate (D38) settings ---
                root = new GameObject("UC window cache bench") { hideFlags = HideFlags.DontSave };
                root.SetActive(false);
                world = root.AddComponent<UniverseCreatorObject>();
                world.enabled = false;
                world.autoRegenerate = false;
                world.graph = null;
                world.worldPreset = null;
                world.seed = 55117;
                world.worldSizeKm = km;
                world.maxHeightMeters = WorldMaxHeightMetres;
                world.resolution = 513;
                world.chunkSizeMeters = Mathf.Max(1000f, km * 1000f / 10f);
                world.worldOriginOffset = Vector2.zero;
                world.maxWorldOriginDistance = 100000f;
                world.streamingEnabled = false;
                world.residentWindowPerSide = 5;
                world.highLODRingSize = 1;
                world.bufferRingWidth = 1;
                world.recenterThreshold = 0.55f;
                world.acuityPixels = 1f;
                world.pixelErrorFloor = 1f;
                world.densityHysteresis = 0.5f;
                world.castShadows = true;
                world.drawInstanced = true;
                world.generateCollider = true;
                world.enableGPUInstancing = true;
                world.drawDistance = 3000f;
                world.lodBias = 1f;
                world.maxConcurrentChunks = 2;
                world.previewQuality = PreviewQuality.Full;
                world.showWireframePreview = true;
                world.captureManualEditsOnRegenerate = true;
                world.progressiveChunkReveal = true;
                SetPrivateField(world, "chunkCommitBudgetMs", 4f);
                SetPrivateField(world, "productMemoryAuto", false);
                SetPrivateField(world, "fullDetailLargeWorld", false);
                ResetSavedTerrainGrid(world);
                world.ValidateSettings();
                int recommended = world.RecommendedProductMemoryMiB();
                int budget = Mathf.Max(recommended + 512, recommended < 4096 ? 4096 : recommended + 512);
                SetPrivateField(world, "productMemoryBudgetMiB", budget);
                world.RefreshProductMemoryLimit();

                // --- water system settings (guide section 12), then push to graph ---
                var water = root.AddComponent<UCWaterSystemManager>();
                water.enabled = false;
                water.source = UCWaterSystemManager.WaterSource.Both;
                water.waterLayer = LayerMask.NameToLayer("Water");
                water.driveWorldWaterLayer = true;
                water.nodeSeaLevel = SeaLevel;
                water.newBodyBedSource = UCWaterBody.BedSource.Terrain;
                water.newBodyBuildTrigger = UCWaterBody.BuildTrigger.Manual;
                int pushed = water.ApplyToGraph(terrain);
                log("WATER pushed=" + pushed + " waterLayer=" + water.waterLayer + " seaLevel=" + BenchD(water.nodeSeaLevel));

                // --- weather clock holder + bindings (GuideMemory fixture pattern) ---
                var weather = root.AddComponent<UCWeatherSystemManager>();
                weather.enabled = false;
                var bindings = root.AddComponent<UCWorldGraphBindings>();
                world.graph = terrain;
                bindings.LightingGraph = lighting;

                log("BUDGET recommendedMiB=" + recommended + " budgetMiB=" + budget + " mem=" + BenchMem(world.ProductMemory));
                TerrainGridLayout grid = world.GetTerrainGrid();
                log("GRID cells=" + grid.Cells.offset.x + "," + grid.Cells.offset.z + " size=" + grid.Cells.size.x + "x" + grid.Cells.size.z +
                    " anchor=" + BenchV(grid.Anchor) + " cellSize=" + BenchD(grid.CellSize) + " chunkRes=" + world.GetChunkResolution() +
                    " terrainCells=" + world.TerrainCells.size.x + "x" + world.TerrainCells.size.z + " chunkSize=" + BenchD(world.GetChunkSize()) +
                    " worldSize=" + BenchV(world.GetWorldSize()) + " maxConcurrentChunks=" + world.maxConcurrentChunks);

                // --- early climate (production PrepareBakeClimateAsync prerequisite) ---
                var climateClock = Stopwatch.StartNew();
                bool climateOk = await bindings.PrepareTerrainClimateAsync();
                climateClock.Stop();
                bool haveBaseline = bindings.CaptureClimateBaseline() != null;
                log("CLIMATE prepared=" + climateOk + " baseline=" + haveBaseline + " ms=" + BenchD(climateClock.Elapsed.TotalMilliseconds) + " status=" + bindings.LightingStatus);
                if (!climateOk) throw new InvalidOperationException("Early climate preparation failed: " + bindings.LightingStatus);

                // --- immutable bake snapshot ---
                snapshot = GenerationSnapshot.Capture(terrain, world, requireOutput: true);
                GenerationSettings settings = snapshot.Settings;
                log("SNAPSHOT res=" + snapshot.ChunkResolution + " chunkSize=" + BenchD(snapshot.ChunkSizeMetres) + " worldPos=" + BenchV(settings.worldPos) +
                    " worldSize=" + BenchV(settings.worldSize) + " samplingAnchor=" + BenchV(settings.terrainSamplingAnchor) + " maxHeight=" + BenchD(settings.maxHeightMeters) +
                    " nodes=" + snapshot.Graph.nodes.Count + " wires=" + snapshot.Graph.connections.Count + " ecology=" + (snapshot.Ecology != null));

                world.GenerationScheduler.Metrics.Enabled = true;
                world.GenerationScheduler.Metrics.Scenario = "WindowCache bench";

                // =============================================================
                //  Phase 1: cold single chunk (4,4)
                // =============================================================
                var run1 = world.GenerationScheduler.BeginRun();
                drainage = new WorldDrainageCache(world.GenerationScheduler.CreateStopToken(run1), world.ProductMemory);
                log("PHASE P1_cold_single start run=" + run1 + " mem=" + BenchMem(world.ProductMemory));
                BenchTile p1 = await BenchRunTileAsync("P1_cold_single", world, snapshot, run1, drainage, new Coord(4, 4), 1, null, log);
                if (p1.tile != null)
                {
                    p1.tile.AcceptRetainedProducts(); // production promotes the accepted retained store on publish
                    liveTiles.Add(p1.tile);
                }
                BenchLogOutcome(p1.outcome, log);
                BenchLogNodeMetrics(snapshot.Graph, run1, world.GenerationScheduler.Metrics, log, "P1_cold_single");
                BenchLogRunReport(run1, world.GenerationScheduler.Metrics, log, "P1_cold_single");
                log("PHASE P1_cold_single end drainageSolves=" + drainage.SolveCount + " retainedEntries=" + (p1.tile != null && p1.tile.retained != null ? p1.tile.retained.Count : 0) + " mem=" + BenchMem(world.ProductMemory));
                summary.Add("P1_cold_single ok=" + p1.outcome.ok + " wallMs=" + BenchD(p1.outcome.elapsedMs) + " workerMs=" + BenchD(p1.outcome.workerMs) + " drainageSolves=" + drainage.SolveCount);
                if (p1.tile == null) ok = false;

                // =============================================================
                //  Phase 2: rebuild (4,4) forwarding Phase 1's retained store
                // =============================================================
                var run2 = world.GenerationScheduler.BeginRun();
                drainage.Dispose();
                drainage = new WorldDrainageCache(world.GenerationScheduler.CreateStopToken(run2), world.ProductMemory);
                Dictionary<string, RetainedProduct> seed2 = p1.tile != null ? p1.tile.retained : null;
                log("PHASE P2_retained_single start run=" + run2 + " seedEntries=" + (seed2 != null ? seed2.Count : 0) + " mem=" + BenchMem(world.ProductMemory));
                BenchTile p2 = await BenchRunTileAsync("P2_retained_single", world, snapshot, run2, drainage, new Coord(4, 4), 1, seed2, log);
                if (p2.tile != null)
                {
                    if (p1.tile != null && p1.tile.retained != null) p2.tile.AcceptRetainedProducts(p1.tile.retained); // production DropRetainedProducts + Accept
                    else p2.tile.AcceptRetainedProducts();
                    liveTiles.Add(p2.tile);
                }
                if (p1.tile != null) { liveTiles.Remove(p1.tile); p1.tile.ReleaseProductMemory(); p1.tile = null; } // production: previous.ReleaseProductMemory() on publish
                BenchLogOutcome(p2.outcome, log);
                BenchLogNodeMetrics(snapshot.Graph, run2, world.GenerationScheduler.Metrics, log, "P2_retained_single");
                BenchLogRunReport(run2, world.GenerationScheduler.Metrics, log, "P2_retained_single");
                log("PHASE P2_retained_single end drainageSolves=" + drainage.SolveCount + " retainedEntries=" + (p2.tile != null && p2.tile.retained != null ? p2.tile.retained.Count : 0) + " mem=" + BenchMem(world.ProductMemory));
                if (p1.outcome.fingerprint != null && p2.outcome.fingerprint != null)
                    log("REPEAT sameCellHash=" + string.Equals(p1.outcome.fingerprint, p2.outcome.fingerprint, StringComparison.Ordinal) + " p1=" + p1.outcome.fingerprint + " p2=" + p2.outcome.fingerprint);
                summary.Add("P2_retained_single ok=" + p2.outcome.ok + " wallMs=" + BenchD(p2.outcome.elapsedMs) + " workerMs=" + BenchD(p2.outcome.workerMs) + " retainedHits=" + BenchCountMetric(world.GenerationScheduler.Metrics, run2, true) + " computes=" + BenchCountMetric(world.GenerationScheduler.Metrics, run2, false));
                if (p2.tile == null) ok = false;
                if (p2.tile != null) { liveTiles.Remove(p2.tile); p2.tile.ReleaseProductMemory(); p2.tile = null; }
                world.ProductMemory.ClearRetained();
                log("CLEANUP afterP2 mem=" + BenchMem(world.ProductMemory));

                // =============================================================
                //  Phase 3: cold 2x2 block, worldLimit = maxConcurrentChunks
                // =============================================================
                var run3 = world.GenerationScheduler.BeginRun();
                drainage.Dispose();
                drainage = new WorldDrainageCache(world.GenerationScheduler.CreateStopToken(run3), world.ProductMemory);
                Coord[] block = { new Coord(4, 4), new Coord(5, 4), new Coord(4, 5), new Coord(5, 5) };
                int worldLimit = Mathf.Max(1, world.maxConcurrentChunks);
                log("PHASE P3_block_2x2 start run=" + run3 + " cells=" + block.Length + " worldLimit=" + worldLimit + " globalWorkerLimit=" + WorldGenerationScheduler.GlobalWorkerLimit + " mem=" + BenchMem(world.ProductMemory));
                var wallClock = Stopwatch.StartNew();
                var tasks = new List<Task<BenchTile>>();
                for (int i = 0; i < block.Length; i++)
                    tasks.Add(BenchRunTileAsync("P3_block_" + block[i].x + "_" + block[i].z, world, snapshot, run3, drainage, block[i], worldLimit, null, log));
                BenchTile[] blockTiles = await Task.WhenAll(tasks);
                wallClock.Stop();
                for (int i = 0; i < blockTiles.Length; i++)
                {
                    if (blockTiles[i].tile != null) { blockTiles[i].tile.AcceptRetainedProducts(); liveTiles.Add(blockTiles[i].tile); }
                    else ok = false;
                    BenchLogOutcome(blockTiles[i].outcome, log);
                }
                log("PHASE P3_block_2x2 wallMs=" + BenchD(wallClock.Elapsed.TotalMilliseconds) + " drainageSolves=" + drainage.SolveCount + " mem=" + BenchMem(world.ProductMemory));
                BenchLogNodeMetrics(snapshot.Graph, run3, world.GenerationScheduler.Metrics, log, "P3_block_2x2");
                BenchLogRunReport(run3, world.GenerationScheduler.Metrics, log, "P3_block_2x2");
                summary.Add("P3_block_2x2 wallMs=" + BenchD(wallClock.Elapsed.TotalMilliseconds) + " drainageSolves=" + drainage.SolveCount + " mem=" + BenchMem(world.ProductMemory));

                // --- raw seam measurement on the un-stitched worker outputs ---
                BenchTileOutcome t44 = blockTiles[0].outcome, t54 = blockTiles[1].outcome, t45 = blockTiles[2].outcome, t55 = blockTiles[3].outcome;
                log("SEAM header heightMetres=heightNorm*maxHeight; adiff is the natural step right beside the seam inside each tile; interior is the mean/max neighbour step over the tile interior");
                BenchSeamEdge("EW_(4,4)|(5,4)", t44, t54, true, settings.maxHeightMeters, log);
                BenchSeamEdge("EW_(4,5)|(5,5)", t45, t55, true, settings.maxHeightMeters, log);
                BenchSeamEdge("NS_(4,4)|(4,5)", t44, t45, false, settings.maxHeightMeters, log);
                BenchSeamEdge("NS_(5,4)|(5,5)", t54, t55, false, settings.maxHeightMeters, log);

                for (int i = 0; i < blockTiles.Length; i++)
                    if (blockTiles[i].tile != null) { liveTiles.Remove(blockTiles[i].tile); blockTiles[i].tile.ReleaseProductMemory(); blockTiles[i].tile = null; }
                world.ProductMemory.ClearRetained();
                log("CLEANUP afterP3 mem=" + BenchMem(world.ProductMemory));
            }
            catch (Exception error)
            {
                ok = false;
                log("EXCEPTION " + BenchOneLine(error.ToString()));
            }
            finally
            {
                try
                {
                    for (int i = 0; i < liveTiles.Count; i++) if (liveTiles[i] != null) liveTiles[i].ReleaseProductMemory();
                    if (world != null) world.ProductMemory.ClearRetained();
                }
                catch (Exception cleanupError) { log("CLEANUP_EXCEPTION " + BenchOneLine(cleanupError.Message)); }
                try
                {
                    if (drainage != null) drainage.Dispose();
                    if (snapshot != null) snapshot.Release();
                }
                catch (Exception releaseError) { log("RELEASE_EXCEPTION " + BenchOneLine(releaseError.Message)); }
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                for (int i = 0; i < graphs.Count; i++) if (graphs[i] != null) UnityEngine.Object.DestroyImmediate(graphs[i]);
            }

            totalClock.Stop();
            for (int i = 0; i < summary.Count; i++) log("SUMMARY " + summary[i]);
            log("SUMMARY totalWallMs=" + BenchD(totalClock.Elapsed.TotalMilliseconds));
            buffer.AppendLine("RESULT ok=" + ok);
            try
            {
                string dir = Path.GetDirectoryName(dataPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(dataPath, buffer.ToString());
            }
            catch (Exception writeError)
            {
                Console.WriteLine("UC_WINDOWCACHE_BENCH DATA_WRITE_FAILED " + BenchOneLine(writeError.Message));
            }
            Console.WriteLine("UC_WINDOWCACHE_BENCH DONE ok=" + ok + " data=" + dataPath);
            Console.WriteLine("UC_WINDOWCACHE_BENCH RESULT ok=" + ok);
            EditorApplication.Exit(ok ? 0 : 1);
        }

        // ------------------------------------------------------------------
        //  Production-shaped tile run: main thread prepares, worker evaluates, main thread inspects
        // ------------------------------------------------------------------

        private static async Task<BenchTile> BenchRunTileAsync(string label, UniverseCreatorObject world, GenerationSnapshot snapshot, GenerationRunId run,
            WorldDrainageCache drainage, Coord cell, int worldLimit, Dictionary<string, RetainedProduct> retainedSeed, Action<string> log)
        {
            var result = new BenchTile();
            var outcome = new BenchTileOutcome { label = label, cell = cell };
            result.outcome = outcome;

            GenerationSettings settings = snapshot.Settings;
            Graph graph = snapshot.Graph;
            int resolution = snapshot.ChunkResolution;
            float cellSize = snapshot.ChunkSizeMetres;
            Vector3 cellPos = settings.terrainSamplingAnchor + new Vector3(cell.x * cellSize, 0f, cell.z * cellSize);
            Vector3 cellSize3 = new Vector3(cellSize, settings.maxHeightMeters, cellSize);
            CoordRect rect = new CoordRect(new Coord(0, 0), new Coord(resolution, resolution));
            float north = settings.worldSize.z <= 0f ? 0.5f : Mathf.Clamp01((cellPos.z + cellSize * 0.5f - settings.worldPos.z) / settings.worldSize.z);
            Ecology.EcoScatterContext ecology = snapshot.Ecology != null ? snapshot.Ecology.ForChunk(north) : null;

            TileData tile = new TileData(cell, rect, cellPos, cellSize3, settings.maxHeightMeters);
            tile.AttachMemory(world.ProductMemory);
            tile.AssignRun(run);
            tile.metrics = world.GenerationScheduler.Metrics.Capture(run, graph, settings, resolution);
            tile.RetainGenerationInputs(snapshot);
            tile.SetFullWorld(settings.worldPos, settings.worldSize);
            tile.ecology = ecology;
            tile.drainageCache = drainage;
            tile.retained = retainedSeed != null ? new Dictionary<string, RetainedProduct>(retainedSeed) : new Dictionary<string, RetainedProduct>();
            ChunkManager.PruneRetainedToLiveNodes(tile.retained, ChunkManager.BuildLiveNodeIdSet(graph));

            log(label + " queued cell=" + cell.x + "," + cell.z + " cellPos=" + BenchV(cellPos) + " north=" + BenchD(north) +
                " retainedSeed=" + (retainedSeed != null ? retainedSeed.Count : 0) + " mem=" + BenchMem(world.ProductMemory));

            StopToken stop = world.GenerationScheduler.CreateStopToken(run);
            double workerMs = 0;
            Exception failure = null;
            var total = Stopwatch.StartNew();
            Task task = world.GenerationScheduler.RunWorkerAsync(run, Mathf.Max(1, worldLimit), stop, () =>
            {
                var body = Stopwatch.StartNew();
                try
                {
                    GraphEvaluator evaluator = new GraphEvaluator(graph);
                    evaluator.Evaluate(tile, stop);
                }
                finally { workerMs = body.Elapsed.TotalMilliseconds; }
            });
            try { await task; }
            catch (Exception error) { failure = error; }
            total.Stop();
            outcome.elapsedMs = total.Elapsed.TotalMilliseconds;
            outcome.workerMs = workerMs;

            if (failure != null)
            {
                outcome.ok = false;
                outcome.error = failure.ToString();
                log(label + " FAILED " + failure.GetType().Name + ": " + BenchOneLine(failure.Message));
                tile.ReleaseProductMemory(); // main thread, as production retires an unpublished tile
                return result;
            }

            float[,] heights = tile.outputs.heightmap;
            if (heights == null)
            {
                outcome.ok = false;
                outcome.error = "worker produced no heightmap (not admitted or cancelled)";
                log(label + " FAILED no heightmap produced");
                tile.ReleaseProductMemory();
                return result;
            }

            outcome.ok = true;
            result.tile = tile;
            outcome.resZ = heights.GetLength(0);
            outcome.resX = heights.GetLength(1);
            outcome.heightsNorm = (float[,])heights.Clone();
            float maxH = settings.maxHeightMeters;
            float min = float.MaxValue, max = float.MinValue;
            double sum = 0;
            for (int z = 0; z < outcome.resZ; z++)
                for (int x = 0; x < outcome.resX; x++)
                {
                    float v = heights[z, x];
                    if (v < min) min = v;
                    if (v > max) max = v;
                    sum += v;
                }
            outcome.minM = min * maxH;
            outcome.maxM = max * maxH;
            outcome.meanM = (float)(sum / ((double)outcome.resX * outcome.resZ) * maxH);
            outcome.fingerprint = BenchFingerprint(outcome.heightsNorm);
            float[,,] splat = tile.outputs.splatmap;
            outcome.splat = splat != null ? splat.GetLength(0) + "x" + splat.GetLength(1) + "x" + splat.GetLength(2) : "null";
            return result;
        }

        // ------------------------------------------------------------------
        //  Logging helpers
        // ------------------------------------------------------------------

        private static void BenchLogOutcome(BenchTileOutcome o, Action<string> log)
        {
            log("TILE " + o.label + " ok=" + o.ok + " cell=" + o.cell.x + "," + o.cell.z + " wallMs=" + BenchD(o.elapsedMs) + " workerMs=" + BenchD(o.workerMs) +
                " res=" + o.resX + "x" + o.resZ + " heightM[min=" + BenchD(o.minM) + " max=" + BenchD(o.maxM) + " mean=" + BenchD(o.meanM) + "] splat=" + o.splat +
                " hash=" + (o.fingerprint ?? "null") + (o.ok ? "" : " error=" + BenchOneLine(o.error)));
        }

        private static long BenchCountMetric(UCGenerationMetrics metrics, GenerationRunId run, bool retained)
        {
            UCGenerationMetrics.Report[] reports = metrics.Snapshot();
            long total = 0;
            for (int i = 0; i < reports.Length; i++)
            {
                if (reports[i] == null || reports[i].run != run.ToString()) continue;
                total += retained ? reports[i].retainedHits : reports[i].computes;
            }
            return total;
        }

        private static void BenchLogNodeMetrics(Graph graph, GenerationRunId run, UCGenerationMetrics metrics, Action<string> log, string phase)
        {
            var rows = new List<KeyValuePair<double, string>>();
            var seen = new HashSet<string>();
            int missing = 0;
            long sumComputes = 0, sumLocal = 0, sumRetained = 0;
            double sumIncl = 0, sumExcl = 0;
            foreach (Generator node in graph.nodes)
            {
                if (node == null || string.IsNullOrEmpty(node.id) || !seen.Add(node.id)) continue;
                UCGenerationMetrics.NodeTiming timing;
                if (!metrics.TryGetNode(run, node.id, out timing)) { missing++; continue; }
                if (timing.computes == 0 && timing.localHits == 0 && timing.retainedHits == 0) { missing++; continue; }
                sumComputes += timing.computes;
                sumLocal += timing.localHits;
                sumRetained += timing.retainedHits;
                sumIncl += timing.inclusiveMilliseconds;
                sumExcl += timing.exclusiveMilliseconds;
                string line = "NODE " + phase + " id=" + node.id + " name=" + node.NodeName + " type=" + node.GetType().Name + " computes=" + timing.computes +
                    " localHits=" + timing.localHits + " retainedHits=" + timing.retainedHits + " inclusiveMs=" + BenchD(timing.inclusiveMilliseconds) +
                    " exclusiveMs=" + BenchD(timing.exclusiveMilliseconds);
                rows.Add(new KeyValuePair<double, string>(-timing.inclusiveMilliseconds, line));
            }
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));
            log("NODES " + phase + " run=" + run + " recorded=" + rows.Count + " notPulledOrUnrecorded=" + missing + " graphNodes=" + graph.nodes.Count);
            for (int i = 0; i < rows.Count; i++) log(rows[i].Value);
            log("NODES " + phase + " TOTAL computes=" + sumComputes + " localHits=" + sumLocal + " retainedHits=" + sumRetained + " inclusiveMs=" + BenchD(sumIncl) + " exclusiveMs=" + BenchD(sumExcl));
        }

        private static void BenchLogRunReport(GenerationRunId run, UCGenerationMetrics metrics, Action<string> log, string phase)
        {
            UCGenerationMetrics.Report[] reports = metrics.Snapshot();
            for (int i = 0; i < reports.Length; i++)
            {
                UCGenerationMetrics.Report r = reports[i];
                if (r == null || r.run != run.ToString()) continue;
                log("RUNREPORT " + phase + " run=" + r.run + " profile=" + r.profile + " workers=" + r.workers + " cancelled=" + r.cancelled + " failed=" + r.failed +
                    " computes=" + r.computes + " localHits=" + r.localHits + " retainedHits=" + r.retainedHits + " drainageSolves=" + r.drainageSolves +
                    " workerAllocBytes=" + r.workerAllocatedBytes + " observedResidentBytes=" + r.observedResidentBytes + " worldPeakBytes=" + r.worldPeakBytes +
                    " elapsedMs=" + BenchD(r.elapsedMilliseconds) + " genP50=" + BenchD(r.generation.p50) + " genMax=" + BenchD(r.generation.maximum) + " queueP50=" + BenchD(r.queue.p50));
            }
        }

        // ------------------------------------------------------------------
        //  Raw seam measurement
        // ------------------------------------------------------------------

        private static void BenchSeamEdge(string name, BenchTileOutcome westOrSouth, BenchTileOutcome eastOrNorth, bool horizontal, float maxHeightM, Action<string> log)
        {
            if (westOrSouth == null || eastOrNorth == null || westOrSouth.heightsNorm == null || eastOrNorth.heightsNorm == null)
            {
                log("SEAM " + name + " skipped (missing tile)");
                return;
            }
            float[,] a = westOrSouth.heightsNorm, b = eastOrNorth.heightsNorm;
            int rows = a.GetLength(0), cols = a.GetLength(1);
            if (b.GetLength(0) != rows || b.GetLength(1) != cols || rows < 4 || cols < 4)
            {
                log("SEAM " + name + " skipped (size mismatch)");
                return;
            }
            int samples = horizontal ? rows : cols;
            double sum = 0, max = 0;
            int over05 = 0, over2 = 0, over5 = 0, over10 = 0;
            double adjSum = 0, adjMax = 0;
            int adjCount = 0;
            var worst = new List<KeyValuePair<double, string>>(samples);
            for (int k = 0; k < samples; k++)
            {
                float av, bv;
                double sa, sb;
                if (horizontal)
                {
                    av = a[k, cols - 1];
                    bv = b[k, 0];
                    sa = Math.Abs((double)a[k, cols - 1] - a[k, cols - 2]) * maxHeightM;
                    sb = Math.Abs((double)b[k, 1] - b[k, 0]) * maxHeightM;
                }
                else
                {
                    av = a[rows - 1, k];
                    bv = b[0, k];
                    sa = Math.Abs((double)a[rows - 1, k] - a[rows - 2, k]) * maxHeightM;
                    sb = Math.Abs((double)b[1, k] - b[0, k]) * maxHeightM;
                }
                double dM = Math.Abs((double)av - bv) * maxHeightM;
                sum += dM;
                if (dM > max) max = dM;
                if (dM > 0.5) over05++;
                if (dM > 2.0) over2++;
                if (dM > 5.0) over5++;
                if (dM > 10.0) over10++;
                adjSum += sa + sb;
                adjCount += 2;
                if (sa > adjMax) adjMax = sa;
                if (sb > adjMax) adjMax = sb;
                worst.Add(new KeyValuePair<double, string>(dM, "index=" + k + (horizontal ? " (row z from south)" : " (column x from west)") +
                    " aM=" + BenchD(av * maxHeightM) + " bM=" + BenchD(bv * maxHeightM) + " diffM=" + BenchD(dM)));
            }
            double intSum = 0, intMax = 0;
            int intCount = 0;
            if (horizontal)
            {
                for (int z = 1; z < rows - 1; z++)
                    for (int x = 1; x < cols - 2; x++)
                    {
                        double stepA = Math.Abs((double)a[z, x + 1] - a[z, x]) * maxHeightM;
                        double stepB = Math.Abs((double)b[z, x + 1] - b[z, x]) * maxHeightM;
                        intSum += stepA + stepB;
                        intCount += 2;
                        if (stepA > intMax) intMax = stepA;
                        if (stepB > intMax) intMax = stepB;
                    }
            }
            else
            {
                for (int z = 1; z < rows - 2; z++)
                    for (int x = 1; x < cols - 1; x++)
                    {
                        double stepA = Math.Abs((double)a[z + 1, x] - a[z, x]) * maxHeightM;
                        double stepB = Math.Abs((double)b[z + 1, x] - b[z, x]) * maxHeightM;
                        intSum += stepA + stepB;
                        intCount += 2;
                        if (stepA > intMax) intMax = stepA;
                        if (stepB > intMax) intMax = stepB;
                    }
            }
            double seamMean = sum / samples;
            double adjMean = adjCount > 0 ? adjSum / adjCount : 0;
            double intMean = intCount > 0 ? intSum / intCount : 0;
            log("SEAM " + name + " samples=" + samples + " maxAbsM=" + BenchD(max) + " meanAbsM=" + BenchD(seamMean) +
                " over0.5m=" + over05 + " over2m=" + over2 + " over5m=" + over5 + " over10m=" + over10 +
                " adjacentStepMeanM=" + BenchD(adjMean) + " adjacentStepMaxM=" + BenchD(adjMax) +
                " interiorStepMeanM=" + BenchD(intMean) + " interiorStepMaxM=" + BenchD(intMax) +
                " seamMeanOverAdjacentMean=" + BenchD(adjMean > 1e-9 ? seamMean / adjMean : 0) + " seamMeanOverInteriorMean=" + BenchD(intMean > 1e-9 ? seamMean / intMean : 0));
            worst.Sort((p, q) => q.Key.CompareTo(p.Key));
            int show = Math.Min(5, worst.Count);
            for (int i = 0; i < show; i++) log("SEAM_WORST " + name + " rank=" + (i + 1) + " " + worst[i].Value);
        }
    }
}
