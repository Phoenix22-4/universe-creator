// UC repair 29: exact guide inputs, actual climate preparation and bounded worker evaluation.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator.Editor.Utilities;
using UniverseCreator.Nodes;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        [Serializable] private sealed class GuideRecipes { public GuideWorld[] worlds; }
        [Serializable] private sealed class GuideWorld { public string version; public GuideGraph[] graphs; }
        [Serializable] private sealed class GuideGraph { public string domain; public GuideNode[] nodes; public GuideWire[] wires; }
        [Serializable] private sealed class GuideNode { public string id, name; public GuideSetting[] settings; }
        [Serializable] private sealed class GuideSetting { public string name, value; }
        [Serializable] private sealed class GuideWire { public string source, output, target, input; }

        /// <summary>Evaluates the exact Green Coast guide at 513 height samples / 512 river cells and a hard 256 MiB payload budget.</summary>
        /// <remarks>Isolated batch entry only. Awaits existing scheduler workers, so Unity's main thread remains free.
        /// Tests two cells of the 6 km, six-by-six world, not full native world rendering or device performance.
        /// Prints fingerprints, elapsed time and admitted peaks; exits nonzero on a missing output, budget refusal or exception.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode.</exception>
        public static async void RunGuideMemoryBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Guide memory acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            GameObject root = null;
            var graphs = new List<Graph>();
            GenerationSnapshot snapshot = null;
            WorldDrainageCache drainage = null;
            var memory = new ProductMemoryBudget(256L * 1024 * 1024);
            try
            {
                // UC repair 29: prove surviving payloads and cancellation cleanup before the full-detail workload.
                TestCompletedDrainageViewMemory();
                TestCompletedHaloViewMemory();
                string path = Path.Combine(Application.dataPath, "UniverseCreator/Core/Editor/Diagnostics/Fixtures/guide_worlds.json");
                var recipe = JsonUtility.FromJson<GuideRecipes>(File.ReadAllText(path)).worlds.Single(w => w.version == "V5.5");
                foreach (var definition in recipe.graphs) graphs.Add(BuildGuideGraph(definition));
                Check(graphs.Count == 4, "UC guide: all four actual guide graphs construct with verified fields and named ports.");
                root = new GameObject("UC full-detail guide memory"); root.SetActive(false);
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.graph = graphs.Single(g => g.Domain == UCGraphDomain.TerrainWater);
                world.worldSizeKm = 6; world.chunkCountPerSide = 6; world.resolution = 513; world.maxHeightMeters = 900;
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                var bindings = root.AddComponent<UCWorldGraphBindings>(); bindings.LightingGraph = graphs.Single(g => g.Domain == UCGraphDomain.LightingClimateWeather);
                await bindings.PrepareTerrainClimateAsync();
                Check(bindings.CaptureClimateBaseline() != null, "UC guide: connected early climate is accepted before terrain input capture.");
                snapshot = GenerationSnapshot.Capture(world.graph, world, true);
                var run = world.GenerationScheduler.CurrentRun;
                drainage = new WorldDrainageCache(world.GenerationScheduler.CreateStopToken(run), memory);
                foreach (int cell in new[] { 0, 3 })
                {
                    var tile = new TileData(new Coord(cell, cell), new CoordRect(0, 0, 513, 513),
                        new Vector3(-3000 + cell * 1000, 0, -3000 + cell * 1000), new Vector3(1000, 900, 1000), 900);
                    tile.SetFullWorld(new Vector3(-3000, 0, -3000), new Vector3(6000, 900, 6000));
                    tile.AttachMemory(memory); tile.AssignRun(run); tile.drainageCache = drainage;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        await world.GenerationScheduler.RunWorkerAsync(run, 1, new StopToken(), () =>
                        {
                            var evaluator = new GraphEvaluator(snapshot.Graph); tile.Bind(evaluator);
                            evaluator.PullNode(snapshot.Graph.GetNodeById("heightOut"), 0, tile, new StopToken());
                            ulong before = GuideHeightFingerprint(tile.outputs.heightmap);
                            evaluator.PullNode(snapshot.Graph.GetNodeById("splatOut"), 0, tile, new StopToken());
                            tile.FinishPublications(); tile.TrackProductMemory(tile.outputs, "guide-outputs");
                            Check(before == GuideHeightFingerprint(tile.outputs.heightmap), "UC guide: Biome Splat Output preserves Height Output at cell " + cell);
                            Check(tile.outputs.heightmap.GetLength(0) == 513 && tile.outputs.splatmap != null,
                                "UC guide: full-resolution height and splat outputs exist at cell " + cell);
                            Console.WriteLine("UC_GUIDE_CELL " + cell + " height=" + before.ToString("X16") + " elapsedMs=" + clock.ElapsedMilliseconds +
                                " resident=" + (memory.ManagedBytes + memory.NativeBytes) + " peak=" + memory.PeakBytes + " solves=" + drainage.SolveCount);
                        });
                    }
                    finally
                    {
                        tile.ReleaseProductMemory();
                        Console.WriteLine("UC_GUIDE_RETIRE cell=" + cell + " elapsedMs=" + clock.ElapsedMilliseconds + " resident=" +
                            (memory.ManagedBytes + memory.NativeBytes) + " peak=" + memory.PeakBytes + " limit=" + memory.LimitBytes);
                    }
                }
                Check(memory.PeakBytes <= memory.LimitBytes, "UC guide: exact quality baseline honors the unchanged 256 MiB admission limit.");
            }
            catch (Exception error) { Check(false, "UC guide memory exception: " + error); }
            finally
            {
                drainage?.Dispose(); snapshot?.Release();
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                foreach (Graph graph in graphs) UnityEngine.Object.DestroyImmediate(graph);
                memory.ClearRetained();
                Check(memory.ManagedBytes == 0 && memory.NativeBytes == 0, "UC guide: all fixture payload leases retire.");
                Console.WriteLine(Report(failures.Count == 0)); EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
            }
        }

        /// <summary>Reproduces Green Coast cell (2,4) at 513/512 and reports managed weights versus native control-texture storage.</summary>
        /// <remarks>Isolated batch entry; uses the unchanged recipe and a hard 256 MiB worker budget.
        /// Exercises real TerrainData upload, finite weights and managed normalization. Native readback diagnostics establish storage precision;
        /// they do not replace the complete-world acceptance. Awaits the worker and retires all owned products before exiting.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode or recipe climate preparation fails.</exception>
        public static async void RunGuideSplatReadbackBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Splat readback requires isolated batch mode.");
            checks = 0; failures.Clear();
            GameObject root = null; TerrainData data = null; GenerationSnapshot snapshot = null;
            WorldDrainageCache drainage = null; TileData tile = null;
            var graphs = new List<Graph>(); var memory = new ProductMemoryBudget(256L * 1024 * 1024);
            try
            {
                TestIndexedTerrainPalette();
                string path = Path.Combine(Application.dataPath, "UniverseCreator/Core/Editor/Diagnostics/Fixtures/guide_worlds.json");
                var recipe = JsonUtility.FromJson<GuideRecipes>(File.ReadAllText(path)).worlds.Single(w => w.version == "V5.5");
                foreach (var definition in recipe.graphs) graphs.Add(BuildGuideGraph(definition));
                // UC-T39.6c: the fixture's single 0.18 waterline must survive graph construction
                // on every sea-reading consumer that shapes the coast and the height output.
                var terrainGraph = graphs.Single(g => g.Domain == UCGraphDomain.TerrainWater);
                var shelfNodes = terrainGraph.nodes.Where(n => n is UniverseCreator.Nodes.Modifiers.CoastalShelfShaperNode).ToList();
                var shelfNode = shelfNodes.Count == 1 ? (UniverseCreator.Nodes.Modifiers.CoastalShelfShaperNode)shelfNodes[0] : null;
                var oceanNode = terrainGraph.GetNodeById("oceanMask") as UniverseCreator.Nodes.Selectors.OceanLevelNode;
                var heightNode = terrainGraph.GetNodeById("heightOut") as UniverseCreator.Nodes.Outputs.HeightOutputNode;
                Check(shelfNode != null && Mathf.Abs(shelfNode.seaLevel - 0.18f) < 1e-6f && shelfNode.shelfDepth < 0.18f - shelfNode.abyssalDepth &&
                    oceanNode != null && Mathf.Abs(oceanNode.seaLevel - 0.18f) < 1e-6f &&
                    heightNode != null && Mathf.Abs(heightNode.seaLevel - 0.18f) < 1e-6f,
                    "UC-T39.6c: Green Coast applies one 0.18 waterline to exactly one Coastal Shelf Shaper, the Ocean Level mask and Height Output, with a shelf floor above the abyssal floor.");
                root = new GameObject("UC splat readback fixture"); root.SetActive(false);
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.graph = graphs.Single(g => g.Domain == UCGraphDomain.TerrainWater);
                world.worldSizeKm = 6; world.chunkCountPerSide = 6; world.resolution = 513; world.maxHeightMeters = 900;
                root.AddComponent<UCWeatherSystemManager>().enabled = false;
                var bindings = root.AddComponent<UCWorldGraphBindings>(); bindings.LightingGraph = graphs.Single(g => g.Domain == UCGraphDomain.LightingClimateWeather);
                await bindings.PrepareTerrainClimateAsync(); snapshot = GenerationSnapshot.Capture(world.graph, world, true);
                var run = world.GenerationScheduler.CurrentRun;
                drainage = new WorldDrainageCache(world.GenerationScheduler.CreateStopToken(run), memory);
                tile = new TileData(new Coord(2, 4), new CoordRect(0, 0, 513, 513), new Vector3(-1000, 0, 1000), new Vector3(1000, 900, 1000), 900);
                tile.SetFullWorld(new Vector3(-3000, 0, -3000), new Vector3(6000, 900, 6000));
                tile.AttachMemory(memory); tile.AssignRun(run); tile.drainageCache = drainage;
                await Task.Run(() =>
                {
                    var evaluator = new GraphEvaluator(snapshot.Graph); tile.Bind(evaluator); // UC repair 30: use the existing evaluator binding API.
                    evaluator.PullNode(snapshot.Graph.GetNodeById("heightOut"), 0, tile, new StopToken());
                    evaluator.PullNode(snapshot.Graph.GetNodeById("splatOut"), 0, tile, new StopToken());
                    tile.FinishPublications(); tile.TrackProductMemory(tile.outputs, "splat-readback-outputs");
                });
                data = new TerrainData();
                var prepared = TerrainBuilder.ReconcileSplatResolution(data, tile.outputs.splatmap);
                prepared = TerrainBuilder.ReconcileSplatLayers(data, prepared, "readback (2,4)", tile.outputs.splatLayerTextures);
                data.SetAlphamaps(0, 0, prepared);
                int x = data.alphamapWidth / 2, z = data.alphamapHeight / 2, layers = data.alphamapLayers;
                var readback = data.GetAlphamaps(x, z, 1, 1); double managed = 0, native = 0;
                for (int layer = 0; layer < layers; layer++)
                {
                    float source = prepared[z, x, layer], stored = readback[0, 0, layer];
                    managed += source; native += stored;
                    Console.WriteLine("UC_SPLAT_READBACK layer=" + layer + " managed=" + source.ToString("R", CultureInfo.InvariantCulture) + " native=" + stored.ToString("R", CultureInfo.InvariantCulture));
                    Check(!float.IsNaN(source) && !float.IsInfinity(source) && source >= 0 &&
                        !float.IsNaN(stored) && !float.IsInfinity(stored) && stored >= 0, "UC splat readback: finite nonnegative layer " + layer);
                }
                Console.WriteLine("UC_SPLAT_READBACK managedSum=" + managed.ToString("R", CultureInfo.InvariantCulture) + " nativeSum=" + native.ToString("R", CultureInfo.InvariantCulture) +
                    " format=" + data.alphamapTextures[0].format + " graphicsFormat=" + data.alphamapTextures[0].graphicsFormat);
                Check(Math.Abs(managed - 1) < 0.00001, "UC splat readback: producer coverage remains normalized before native upload.");
                Check(HasNormalizedNativeSplat(data, readback), "UC splat readback: native coverage fits verified 8-bit storage precision.");
                for (int layer = 0; layer < layers; layer++)
                    Check(Math.Abs(prepared[z, x, layer] - readback[0, 0, layer]) <= 0.5 / 255 + 0.000001,
                        "UC splat readback: native layer matches its source within half a storage step, layer " + layer);
            }
            catch (Exception error) { Check(false, "UC splat readback exception: " + error); }
            finally
            {
                if (data != null) UnityEngine.Object.DestroyImmediate(data);
                tile?.ReleaseProductMemory(); drainage?.Dispose(); snapshot?.Release();
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                foreach (Graph graph in graphs) UnityEngine.Object.DestroyImmediate(graph);
                memory.ClearRetained();
                Check(memory.ManagedBytes == 0 && memory.NativeBytes == 0, "UC splat readback: final product ownership retires.");
            }
            Console.WriteLine(Report(failures.Count == 0)); EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        // UC repair 30: measured RGBA32 UNorm rounds each layer independently; 0.5 becomes 128/255.
        // Bound the sum by the layer count times half a quantization step, keeping finite/lattice checks.
        private static bool HasNormalizedNativeSplat(TerrainData data, float[,,] weights)
        {
            foreach (Texture2D control in data.alphamapTextures)
                if (control.format != TextureFormat.RGBA32 ||
                    control.graphicsFormat != UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm) return false;
            double sum = 0;
            int layers = weights.GetLength(2);
            for (int layer = 0; layer < layers; layer++)
            {
                float weight = weights[0, 0, layer];
                if (float.IsNaN(weight) || float.IsInfinity(weight) || weight < 0 || weight > 1 ||
                    Math.Abs(weight * 255.0 - Math.Round(weight * 255.0)) > 0.0001) return false;
                sum += weight;
            }
            return Math.Abs(sum - 1) <= layers * (0.5 / 255) + 0.000001;
        }

        /// <summary>Builds all 36 Green Coast native terrain chunks at 513/512 using the production queue, staged commits and an explicit 1536 MiB payload limit.</summary>
        /// <remarks>Isolated batch entry only; keeps every accepted chunk resident until teardown.
        /// Reports managed/native admission separately, verifies native height/layer/collider acceptance and bounds execution to 30 minutes.
        /// Texture and vegetation graph application and real-camera appearance require their separate acceptance checks.</remarks>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunGuideNativeMemoryBatch() => RunGuideNativeMemory(6, 513);

        /// <summary>Checks cold preview, progressive native acceptance, seam welding and a sculpted rebuild on a small Green Coast grid in isolated batch mode.</summary>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunGuideNativeProgressBatch() => RunGuideNativeMemory(2, 65, verifySculptedRebuild: true);

        /// <summary>Verifies capture, final publication and carve readback from a real Green Coast rebuild in isolated batch mode.</summary>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunGuideArchiveCaptureBatch() => RunGuideNativeMemory(2, 65, verifyArchiveCapture: true);

        /// <summary>Checks signed rectangular settlement and scene reopening through the production Green Coast archive path.</summary>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunGuideRectangularArchiveBatch() => RunGuideNativeMemory(2, 65,
            verifyArchiveCapture: true, expandArchiveWest: true);

        /// <summary>Times the first four 513-sample commits of a cold 6 km Green Coast rebuild, then cancels and retires the remaining work.</summary>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunGuideNativeTimingBatch() => RunGuideNativeMemory(6, 513, 4);

        /// <summary>Checks opt-in Editor generation at 30 km and 513 height samples through the first four archive captures.</summary>
        public static void RunGuideArchiveLargeSmokeBatch() => RunGuideNativeMemory(30, 513, 4, fullDetailArchive: true);

        /// <summary>Measures a 400-cell Green Coast archive using 1 km cells, 513 heights and 512-cell drainage grids.</summary>
        public static void RunGuideArchive20KmBatch() => RunGuideNativeMemory(20, 513, fullDetailArchive: true);

        /// <summary>Measures a 900-cell Green Coast archive using 1 km cells, 513 heights and 512-cell drainage grids.</summary>
        public static void RunGuideArchive30KmBatch() => RunGuideNativeMemory(30, 513, fullDetailArchive: true);

        private static async void RunGuideNativeMemory(int side, int samples, int timingCells = 0, bool verifySculptedRebuild = false,
            bool verifyArchiveCapture = false, bool fullDetailArchive = false, bool expandArchiveWest = false)
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Native guide acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            await CheckGuideNativeMemory(side, samples, timingCells, verifySculptedRebuild, verifyArchiveCapture, fullDetailArchive,
                expandArchiveWest: expandArchiveWest);
            Console.WriteLine(Report(failures.Count == 0));
            EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        // Task 37: the hybrid suite uses the same production fixture without exiting the Editor.
        private static async Task CheckGuideNativeMemory(int side, int samples, int timingCells = 0,
            bool verifySculptedRebuild = false, bool verifyArchiveCapture = false, bool fullDetailArchive = false,
            bool thermalAcceleration = false, Action<Terrain[], long> captureThermalWorld = null,
            Action beginThermalWorld = null, bool expandArchiveWest = false)
        {
            GameObject root = null;
            ChunkManager manager = null;
            ProductMemoryBudget memory = null;
            TerrainLayer sparsePaletteLayer = null;
            string archiveRoot = verifyArchiveCapture ? Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp",
                "UC_TerrainCapture_" + Guid.NewGuid().ToString("N")) : null;
            string archiveSceneFolder = verifyArchiveCapture ? "Assets/UCArchiveReopen_" + Guid.NewGuid().ToString("N") : null;
            string[] publishedArchiveFiles = null;
            Action releaseDetachedProbe = null;
            Action verifyRestoredProbe = null;
            var graphs = new List<Graph>();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                string path = Path.Combine(Application.dataPath, "UniverseCreator/Core/Editor/Diagnostics/Fixtures/guide_worlds.json");
                var recipe = JsonUtility.FromJson<GuideRecipes>(File.ReadAllText(path)).worlds.Single(w => w.version == "V5.5");
                foreach (var definition in recipe.graphs) graphs.Add(BuildGuideGraph(definition));
                // UC repair 37: the fixture owns its pump. Editor startup recovery must not discover
                // and reinitialize this temporary world between an explicit rebuild and settlement.
                root = new GameObject("UC native Green Coast memory") { hideFlags = HideFlags.DontSave };
                root.SetActive(false);
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.graph = graphs.Single(g => g.Domain == UCGraphDomain.TerrainWater);
                world.worldSizeKm = side; world.chunkCountPerSide = side; world.resolution = samples; world.maxHeightMeters = 900;
                // UC-T09-04: the original cell-zero corner must stay fixed when the saved extent moves west.
                TerrainGridLayout originalGrid = world.GetTerrainGrid();
                if (expandArchiveWest)
                {
                    world.SetTerrainGridBounds(new CoordRect(-1, 0, side + 1, side));
                    var expanded = world.GetTerrainGrid();
                    Check(expanded.Anchor == originalGrid.Anchor && expanded.CellSize == originalGrid.CellSize &&
                        expanded.MinCorner == originalGrid.Anchor - Vector3.right * originalGrid.CellSize,
                        "UC-T09-04: signed bounds extend the world without moving the original sampling lattice.");
                }
                if (verifySculptedRebuild)
                {
                    Check(world.progressiveChunkReveal && world.showWireframePreview,
                        "Task 37 a new world enables progressive reveal and the Scene view wireframe by default.");
                    // UC-T39.1: Use a sparse authored palette through the actual chunk commit and rebuild.
                    sparsePaletteLayer = new TerrainLayer { name = "UC authored Green Coast layer" };
                    world.terrainLayers = new[] { null, null, sparsePaletteLayer };
                }
                world.maxConcurrentChunks = 1; world.generateCollider = true;
#if UNITY_EDITOR_WIN
                world.useNativeThermalErosion = thermalAcceleration;
#endif
                if (captureThermalWorld != null)
                {
                    world.seed = 12345;
                    foreach (Generator node in world.graph.nodes)
                    {
                        FieldInfo field = node.GetType().GetField("drainageResolution") ?? node.GetType().GetField("solveResolution");
                        if (field?.FieldType == typeof(int)) field.SetValue(node, 512);
                    }
                }
                if (fullDetailArchive)
                {
                    var settings = new SerializedObject(world);
                    settings.FindProperty("fullDetailLargeWorld").boolValue = true;
                    settings.ApplyModifiedPropertiesWithoutUndo();
                    world.chunkSizeMeters = 1000;
                    world.residentWindowPerSide = 5;
                    world.bufferRingWidth = 1;
                    world.previewQuality = PreviewQuality.Full;
                    world.ValidateSettings();
                    Check(world.UsesFullDetailArchive && world.chunkCountPerSide == side && world.GetChunkSize() == 1000f &&
                        world.resolution == samples && world.GetEstimatedSampleCount() == 49L * samples * samples,
                        "UC guide archive: Inspector validation preserves full detail and budgets the 49-cell native window.");
                    foreach (Generator node in world.graph.nodes)
                    {
                        FieldInfo field = node.GetType().GetField("drainageResolution") ?? node.GetType().GetField("solveResolution");
                        if (field?.FieldType != typeof(int)) continue;
                        field.SetValue(node, 512);
                        Console.WriteLine($"UC_GUIDE_ARCHIVE_DRAINAGE cellSide={side} node={node.id} field={field.Name} samples={field.GetValue(node)}");
                    }
                }
                if (verifyArchiveCapture)
                {
                    AssetDatabase.CreateFolder("Assets", archiveSceneFolder.Substring(7));
                    // Task 38: record the same persistent authoring graph during generation and scene save.
                    AssetDatabase.CreateAsset(world.graph, archiveSceneFolder + "/Graph.asset");
                    graphs.Remove(world.graph);
                    var authoredLayer = new TerrainLayer { name = "UC authored archive layer", tileSize = new Vector2(8f, 11f) };
                    AssetDatabase.CreateAsset(authoredLayer, archiveSceneFolder + "/Authored.terrainlayer");
                    world.terrainLayers = new[] { authoredLayer };
                }
                // UC repair 30: an explicit test setting, never a hidden expansion of saved 256/512 limits.
                typeof(UniverseCreatorObject).GetField("productMemoryBudgetMiB", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(world, 1536);
                memory = world.ProductMemory;
                Check(memory.LimitBytes == 1536L * 1024 * 1024 && world.GetChunkResolution() == samples,
                    "UC guide native: explicit budget and native " + samples + " height samples are honored.");
                if (world.GetChunkResolution() != samples)
                    throw new InvalidOperationException($"Native guide fixture requests {samples} samples, but this world allocates {world.GetChunkResolution()}.");
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                var bindings = root.AddComponent<UCWorldGraphBindings>();
                bindings.LightingGraph = graphs.Single(g => g.Domain == UCGraphDomain.LightingClimateWeather);
                var host = new GameObject("ChunkManager"); host.transform.SetParent(root.transform, false);
                manager = host.AddComponent<ChunkManager>(); manager.enabled = false; manager.Initialize(world);
                // UC repair 30: Unity invokes destruction callbacks only for previously active GameObjects.
                // Keep automatic drivers disabled, but exercise the production owner's actual destruction lifecycle.
                bindings.enabled = false;
                root.SetActive(true);
                // UC repair 37: use the existing counters on the production scheduler and commit path.
                UCGenerationMetrics metrics = world.GenerationScheduler.Metrics;
                metrics.Enabled = true;
                metrics.Scenario = "Green Coast cold rebuild";
                if (fullDetailArchive)
                {
                    await MeasureGuideArchiveAsync(world, manager, timer, timingCells);
                    return;
                }
                beginThermalWorld?.Invoke();
                if (captureThermalWorld != null) timer.Restart();
                TerrainGridLayout layout = world.GetTerrainGrid();
                manager.RebuildAll(default, archiveRoot);
                int cellCount = layout.Cells.Count, accepted, settleCalls = 0, acceptedAtSettle = 0, capturedAtSettle = 0;
                long stitchesAtSettle = 0;
                Terrain archiveProbe = null;
                int probeX = 0, probeZ = 0;
                float beforeCarve = 0, pristine = 0;
                GenerationRunId run = world.GenerationScheduler.CurrentRun;
                int ObserveAcceptance(out int visible, out int visibleWhilePending)
                {
                    int count = 0;
                    visible = 0; visibleWhilePending = 0;
                    for (int index = 0; index < cellCount; index++)
                        if (manager.TryGetChunkReadiness(layout.CellAtIndex(index), out var state) && state.TerrainAccepted && state.AcceptedRun.Equals(run))
                        {
                            count++;
                            if (!state.Visible) continue;
                            visible++;
                            if (!state.DependentsReady) visibleWhilePending++;
                        }
                    return count;
                }
                manager.EnqueueAfterSettle(() =>
                {
                    settleCalls++;
                    acceptedAtSettle = ObserveAcceptance(out _, out _);
                    capturedAtSettle = manager.CapturedArchiveCellCount;
                    stitchesAtSettle = manager.CommitMetrics.Count(ChunkCommitStage.Stitch);
                });
                if (verifyArchiveCapture) releaseDetachedProbe = QueueGuideDetachedCarveCheck(root, world, manager, samples, out verifyRestoredProbe);
                manager.EnqueueAfterSettle(() =>
                {
                    if (!verifyArchiveCapture) return;
                    Check(Directory.GetFiles(archiveRoot, "revision", SearchOption.AllDirectories).Length == 0,
                        "UC guide archive: terrain revision stays private during the settlement callbacks.");
                    Check(manager.OpenAcceptedTerrainArchive(out _) == null,
                        "UC guide archive: an unfinished candidate cannot replace the saved scene reference.");

                    // UC repair 37: place a late basin and opening in the same cell before and after westward growth.
                    archiveProbe = root.GetComponentsInChildren<Terrain>().Single(ground => ground.name == "Terrain_0_0");
                    TerrainData data = archiveProbe.terrainData;
                    float[,] heights = data.GetHeights(0, 0, samples, samples);
                    for (int z = samples / 4; z < 3 * samples / 4; z++)
                        for (int x = samples / 4; x < 3 * samples / 4; x++)
                            if (heights[z, x] > beforeCarve)
                            {
                                beforeCarve = heights[z, x]; probeX = x; probeZ = z;
                            }

                    Vector3 origin = archiveProbe.transform.position;
                    float spacing = data.size.x / (samples - 1);
                    Vector3 point = origin + new Vector3(probeX * spacing, 0, probeZ * spacing);
                    bool sampled = manager.TrySampleGraphHeight(point.x, point.z, out pristine);
                    Check(sampled && beforeCarve > 0, "UC guide archive: late basin has elevated native ground and a pristine graph sample.");
                    var layer = new WaterCarveLayer
                    {
                        surfaceY = origin.y + beforeCarve * data.size.y / 2, maxDepthMetres = 5, shoreRunMetres = 3 * spacing,
                        ruggednessMetres = 0, basinIrregularity = 0, bevelMetres = 0, corridorMetres = 0
                    };
                    Vector3 east = Vector3.right * (4 * spacing), north = Vector3.forward * (4 * spacing);
                    layer.ringPoints.AddRange(new[] { point - east - north, point - east + north, point + east + north, point + east - north });
                    layer.RecomputeBounds();
                    var carver = new ReadProfileCarver { CarveWorld = world, CarveLayer = layer };
                    WaterCarveRegistry.Register(carver);
                    try { Check(manager.ReapplyCarves() == 1, "UC guide archive: the late basin re-cuts its own cell without re-uploading dry ground."); }
                    finally { WaterCarveRegistry.Unregister(carver); }
                    Check(data.GetHoles(probeX, probeZ, 1, 1)[0, 0],
                        "UC guide archive: the selected quad is solid before the late opening.");
                    manager.CarveTunnel(new Bounds(point + new Vector3(spacing / 2, data.size.y / 2, spacing / 2),
                        new Vector3(2 * spacing, data.size.y, 2 * spacing)));
                });
                bool sawColdPreview = false, sawEarlyGround = false, sawNextPreview = false;
                long coldNativeBytes = -1, firstGroundMs = -1;
                int reported = -1;
                do
                {
                    manager.PumpCompleted();
                    accepted = ObserveAcceptance(out int visible, out int visibleWhilePending);
                    if (!sawColdPreview && accepted == 0 && manager.SceneWireframeCount > 0)
                    {
                        sawColdPreview = true;
                        coldNativeBytes = memory.NativeBytes;
                        var coldCells = root.GetComponentsInChildren<Terrain>(true);
                        Check(coldCells.Length == cellCount && coldCells.All(ground => ground.terrainData == null),
                            "UC guide native: active blue preview appears before any native placeholder is attached.");
                    }
                    if (accepted > 0 && accepted < cellCount && manager.SceneWireframeCount > 0)
                        sawNextPreview = true;
                    if (!sawEarlyGround && accepted > 0 && accepted < cellCount && visibleWhilePending > 0 && settleCalls == 0)
                    {
                        sawEarlyGround = true;
                        firstGroundMs = timer.ElapsedMilliseconds;
                    }
                    if (accepted != reported)
                    {
                        reported = accepted;
                        Console.WriteLine("UC guide native progress: " + accepted + "/" + cellCount + " elapsedMs=" + timer.ElapsedMilliseconds +
                            " visible=" + visible + " visibleWhilePending=" + visibleWhilePending +
                            " managed=" + memory.ManagedBytes + " native=" + memory.NativeBytes + " peak=" + memory.PeakBytes);
                        Console.WriteLine("UC guide native ownership: " + memory.DescribeLiveSet());
                    }
                    if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic)) throw new InvalidOperationException(manager.ReadinessDiagnostic);
                    if (timingCells > 0 && accepted >= timingCells) break;
                    if (timer.Elapsed.TotalMinutes >= 30) throw new TimeoutException("Native Green Coast build exceeded its 30-minute diagnostic limit.");
                    await Task.Delay(10); // Leave Unity's synchronization context free to retire workers and process commits.
                }
                while (manager.IsRebuildingAll || manager.HasWork);
                Check(sawColdPreview, "UC guide native: cold work has a visible wireframe outside the inactive terrain holder.");
                if (verifySculptedRebuild)
                    Check(sawNextPreview, "Task 37 the Scene wireframe advances while accepted ground is already available.");
                Check(sawEarlyGround, "UC guide native: accepted ground draws before the final terrain and before dependent readiness.");
                ReportGuideGenerationTiming(world, manager, run, "UC guide native", accepted, firstGroundMs, timer.ElapsedMilliseconds);
                if (timingCells > 0)
                {
                    Check(accepted >= timingCells && settleCalls == 0 && coldNativeBytes == 0,
                        "UC guide native timing: captures cold accepted ground before dependent settlement.");
                    foreach (Terrain ground in root.GetComponentsInChildren<Terrain>())
                    {
                        TerrainData data = ground.terrainData;
                        if (data == null || !ground.drawHeightmap) continue;
                        Console.WriteLine($"UC guide native height: {ground.name} hash={GuideHeightFingerprint(data.GetHeights(0, 0, samples, samples)):X16}");
                    }
                    return;
                }
                Check(settleCalls == 1 && acceptedAtSettle == cellCount,
                    "UC guide native: hydrology settlement hook runs once after all " + cellCount + " surfaces accept.");
                if (verifyArchiveCapture)
                {
                    verifyRestoredProbe();
                    string manifest = Directory.GetFiles(archiveRoot, "revision", SearchOption.AllDirectories).Single();
                    string[] cellFiles = Directory.GetFiles(archiveRoot, "*.ucg", SearchOption.AllDirectories);
                    publishedArchiveFiles = cellFiles.Append(manifest).ToArray();
                    Check(capturedAtSettle == cellCount && cellFiles.Length == cellCount,
                        "UC guide native: all accepted chunks own a complete archive file before settlement.");
                    long diskBytes = publishedArchiveFiles.Sum(path => new FileInfo(path).Length);
                    Check(manager.SettledArchiveBytes == diskBytes && diskBytes > 0,
                        "UC guide archive: published terrain bytes include the final durable cell replacements and manifest.");
                    Console.WriteLine($"UC guide archive size: cells={cellFiles.Length} heightSamples={samples} archiveBytes={diskBytes}");
                    Check(stitchesAtSettle == 2L * cellCount,
                        "UC guide native: the commit pump measures both archive seam correction and native linking for every cell before hydrology.");

                    TerrainData data = archiveProbe.terrainData;
                    float settled = data.GetHeights(probeX, probeZ, 1, 1)[0, 0];
                    bool solid = data.GetHoles(probeX, probeZ, 1, 1)[0, 0];
                    Check(settled < beforeCarve && !solid,
                        "UC guide archive: late water lowers the probe and the opening cuts the expected native quad.");
                    var reopened = manager.OpenAcceptedTerrainArchive(out var metadata);
                    Check(reopened != null && metadata.Length == cellCount && metadata.All(cell =>
                        (cell.gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0 &&
                        (cell.transform.parent.gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0),
                        "UC guide archive: the accepted revision owns saveable metadata for every cell.");
                    var revision = new FileInfo(manifest).Directory;
                    Check(EditorJsonUtility.ToJson(manager).Contains(revision.Name),
                        "UC guide archive: Unity serializes the accepted revision identity on its manager.");
                    using var stream = reopened.OpenCell(0, 0);
                    var grids = metadata[reopened.CellIndex(0, 0)].CreateRebuildGridReader()(stream);
                    Check(grids.Heights[probeZ * samples + probeX] == settled && grids.Applied[probeZ, probeX] == settled,
                        "UC guide archive: the stored surface and applied baseline match the settled native height exactly.");
                    Check(grids.Holes[probeZ * data.holesResolution + probeX] == solid && !solid,
                        "UC guide archive: the stored opening uses the same quad as the native terrain.");
                    float storedPristine = archiveProbe.transform.position.y + grids.Pristine[probeZ, probeX] * data.size.y;
                    Check(Mathf.Abs(storedPristine - pristine) < 0.001f,
                        "UC guide archive: the late surface rewrite preserves the pre-carve graph height within one millimetre.");

                    // UC repair 37: the raster reads settled heights, crosses shared
                    // cell edges, and treats points outside the archived world as walls.
                    int width = 2 * layout.Cells.size.x + 2, depth = 2 * layout.Cells.size.z + 2;
                    var raster = new float[width * depth];
                    Vector3 origin = layout.MinCorner;
                    float size = layout.CellSize;
                    Vector2 pitch = Vector2.one * (size * 0.5f);
                    var first = new Vector2(origin.x, origin.z) - pitch;
                    long rasterBaseline = memory.ManagedBytes;
                    await manager.FillArchivedGroundRasterAsync(raster, width, depth, first, pitch);
                    Check(memory.ManagedBytes == rasterBaseline,
                        "UC guide archive raster: all height-grid leases retire after sampling.");
                    Terrain[] native = root.GetComponentsInChildren<Terrain>(true);
                    for (int z = 0; z < depth; z++)
                    for (int x = 0; x < width; x++)
                    {
                        float actual = raster[z * width + x];
                        if (x == 0 || z == 0)
                        {
                            Check(float.IsPositiveInfinity(actual), "UC guide archive raster: exterior sample is closed at " + x + "," + z);
                            continue;
                        }
                        int cx = Mathf.Min((x - 1) / 2, layout.Cells.size.x - 1);
                        int cz = Mathf.Min((z - 1) / 2, layout.Cells.size.z - 1);
                        Coord cell = layout.Cells.offset + new Coord(cx, cz);
                        var ground = native.Single(t => t.name == $"Terrain_{cell.x}_{cell.z}");
                        float u = (x - 1) * 0.5f - cx, v = (z - 1) * 0.5f - cz;
                        float expected = ground.transform.position.y + ground.terrainData.GetInterpolatedHeight(u, v);
                        Check(Mathf.Abs(actual - expected) < 0.001f,
                            $"UC guide archive raster: settled native match at {x},{z}, saved {actual}, native {expected}.");
                    }
                }
                Check(manager.SceneWireframeCount == 0 &&
                    !manager.GetComponentsInChildren<MeshRenderer>(true).Any(renderer => renderer.name == "WireframePreview"),
                    "UC guide native: committed previews are retired.");
                Console.WriteLine("UC guide native progressive: coldNativeBytes=" + coldNativeBytes +
                    " firstVisibleGroundMs=" + firstGroundMs + " settleCalls=" + settleCalls + " acceptedAtSettle=" + acceptedAtSettle);
                Terrain[] terrain = root.GetComponentsInChildren<Terrain>(true);
                captureThermalWorld?.Invoke(terrain, timer.ElapsedMilliseconds);
                Check(terrain.Length == cellCount, "UC guide native: all " + cellCount + " native chunks remain present.");
                for (int index = 0; index < cellCount; index++)
                {
                    Coord cell = layout.CellAtIndex(index);
                    Check(manager.TryGetChunkReadiness(cell, out var state) && state.TerrainAccepted && state.AcceptedRun.Equals(run),
                        "UC guide native: accepted height and splat publication for cell " + cell);
                }
                int layers = ((UniverseCreator.Nodes.Outputs.BiomeSplatOutputNode)world.graph.GetNodeById("splatOut")).layerCount;
                foreach (Terrain ground in terrain)
                {
                    TerrainData data = ground.terrainData;
                    TerrainCollider collider = ground.GetComponent<TerrainCollider>();
                    Check(data != null && data.heightmapResolution == samples,
                        "UC guide native: retained " + samples + " height samples: " + ground.name);
                    Check(data != null && data.alphamapLayers == layers,
                        "UC guide native: retained all authored splat layers: " + ground.name);
                    Check(ground.gameObject.activeInHierarchy && ground.drawHeightmap,
                        "UC guide native: active terrain drawing after dependency settlement: " + ground.name);
                    Check(collider != null && collider.enabled && collider.terrainData == data,
                        "UC guide native: active collider matches accepted TerrainData: " + ground.name);
                    bool valid = data != null && data.alphamapLayers == layers;
                    if (valid)
                    {
                        float[,,] weights = data.GetAlphamaps(data.alphamapWidth / 2, data.alphamapHeight / 2, 1, 1);
                        valid = HasNormalizedNativeSplat(data, weights);
                    }
                    Check(valid, "UC guide native: finite nonnegative normalized splat weights: " + ground.name);
                }
                Console.WriteLine("UC guide native final: elapsedMs=" + timer.ElapsedMilliseconds + " managed=" + memory.ManagedBytes +
                    " native=" + memory.NativeBytes + " peak=" + memory.PeakBytes + " limit=" + memory.LimitBytes);
                Check(memory.NativeBytes > 0 && memory.ManagedBytes > 0 && memory.PeakBytes <= memory.LimitBytes,
                    "UC guide native: retained scene payload and worker scratch share the explicit hard limit.");
                if (verifySculptedRebuild)
                {
                    CheckGuideIndexedPalette(terrain, sparsePaletteLayer, layers, "cold commit");
                    await CheckGuideSculptedRebuild(world, manager, terrain, samples);
                    CheckGuideIndexedPalette(terrain, sparsePaletteLayer, layers, "sculpted rebuild");
                }
                if (verifyArchiveCapture)
                    await CheckGuideArchiveSceneReopen(root, world, terrain, archiveSceneFolder, samples, probeX, probeZ);
            }
            catch (Exception error)
            {
                Console.WriteLine("UC guide native failed ownership: " + memory?.DescribeLiveSet());
                Check(false, "UC guide native exception: " + error);
            }
            finally
            {
                if (manager != null)
                {
                    manager.CancelAll();
                    await manager.ArchiveCaptureRetirement;
                    releaseDetachedProbe?.Invoke();
                    if (archiveRoot != null && Directory.Exists(archiveRoot))
                    {
                        if (publishedArchiveFiles != null)
                        {
                            Check(publishedArchiveFiles.All(File.Exists),
                                "UC guide archive: retiring the manager preserves its published terrain files.");
                            foreach (string file in publishedArchiveFiles) File.Delete(file);
                            Directory.Delete(Path.GetDirectoryName(publishedArchiveFiles.Last()));
                        }
                        Check(Directory.GetFiles(archiveRoot, "*", SearchOption.AllDirectories).Length == 0,
                            "UC guide native: archive teardown leaves no unpublished payloads.");
                        foreach (string directory in Directory.GetDirectories(archiveRoot)) Directory.Delete(directory);
                        Directory.Delete(archiveRoot);
                    }
                    // UC repair 30: cancellation is not worker retirement; await real exits before destroying their inputs.
                    var tasks = new List<Task>();
                    var pool = (System.Collections.IEnumerable)typeof(ChunkManager).GetField("pool", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
                    foreach (object chunk in pool)
                        if (chunk.GetType().GetField("task").GetValue(chunk) is Task task) tasks.Add(task);
                    try { await Task.WhenAll(tasks); }
                    catch (OperationCanceledException) { /* CancelAll deliberately cancels pending scheduler admissions. */ }
                    // UC repair 30: final worker input destruction is posted to Unity's main context.
                    // Let that already queued retirement execute before inspecting the final ledger.
                    await Task.Yield();
                }
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                if (sparsePaletteLayer != null) UnityEngine.Object.DestroyImmediate(sparsePaletteLayer);
                if (archiveSceneFolder != null && AssetDatabase.IsValidFolder(archiveSceneFolder)) AssetDatabase.DeleteAsset(archiveSceneFolder);
                foreach (Graph graph in graphs) UnityEngine.Object.DestroyImmediate(graph);
                memory?.ClearRetained();
                Console.WriteLine("UC guide native retired ownership: " + memory?.DescribeLiveSet());
                Check(memory == null || memory.ManagedBytes == 0 && memory.NativeBytes == 0,
                    "UC guide native: final worker/cache/native ownership retires completely.");
            }
        }

        // UC repair 37: report the same worker and native-stage timings for both rebuild paths.
        private static void ReportGuideGenerationTiming(UniverseCreatorObject world, ChunkManager manager,
            GenerationRunId run, string label, int accepted, long firstGroundMs, long elapsedMs)
        {
            UCGenerationMetrics metrics = world.GenerationScheduler.Metrics;
            string runKey = run.ToString();
            var report = metrics.Snapshot().LastOrDefault(record => record.run == runKey);
            Console.WriteLine($"{label} timing: accepted={accepted} firstGroundMs={firstGroundMs} elapsedMs={elapsedMs} " +
                $"metrics={(report == null ? "unavailable" : JsonUtility.ToJson(report))}");
            foreach (var stage in (ChunkCommitStage[])Enum.GetValues(typeof(ChunkCommitStage)))
                Console.WriteLine($"{label} stage: {stage} count={manager.CommitMetrics.Count(stage)} maxMs={manager.CommitMetrics.MaximumMilliseconds(stage):F3}");
            foreach (Generator node in world.graph.nodes)
                if (metrics.TryGetNode(run, node.id, out var timing))
                    Console.WriteLine($"{label} node: {node.id} ({node.NodeName}) computes={timing.computes} localHits={timing.localHits} " +
                        $"retainedHits={timing.retainedHits} inclusiveMs={timing.inclusiveMilliseconds:F3} exclusiveMs={timing.exclusiveMilliseconds:F3}");
        }

        // UC repair 37: archived cells stop reporting native readiness after retirement; count captures instead.
        private static async Task MeasureGuideArchiveAsync(UniverseCreatorObject world, ChunkManager manager,
            System.Diagnostics.Stopwatch timer, int timingCells)
        {
            int side = world.chunkCountPerSide, expected = side * side, reported = -1, peakAttached = 0;
            int radius = world.GetStreamRadius(), centre = (side - 1) / 2;
            long firstGroundMs = -1, lastCaptureMs = -1;
            bool sawColdPreview = false;
            ProductMemoryBudget memory = world.ProductMemory;
            timer.Restart();
            if (!world.RebuildChunks()) throw new InvalidOperationException("The Editor rebuild entry point rejected the Green Coast graph.");
            do
            {
                manager.PumpCompleted();
                if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic)) throw new InvalidOperationException(manager.ReadinessDiagnostic);
                int saved = manager.CapturedArchiveCellCount;
                if (!sawColdPreview && saved == 0 && firstGroundMs < 0)
                    sawColdPreview = manager.SceneWireframeCount > 0;
                if (firstGroundMs < 0)
                    for (int z = centre - radius; z <= centre + radius && firstGroundMs < 0; z++)
                        for (int x = centre - radius; x <= centre + radius; x++)
                            if (manager.TryGetChunkReadiness(new Coord(x, z), out var state) && state.Visible && !state.DependentsReady)
                            {
                                firstGroundMs = timer.ElapsedMilliseconds;
                                break;
                            }
                if (reported != saved)
                {
                    reported = saved;
                    if (saved == expected) lastCaptureMs = timer.ElapsedMilliseconds;
                    int attached = world.GetComponentsInChildren<Terrain>(true).Count(ground => ground.terrainData != null);
                    peakAttached = Math.Max(peakAttached, attached);
                    Console.WriteLine($"UC_GUIDE_ARCHIVE_PROGRESS side={side} saved={saved}/{expected} elapsedMs={timer.ElapsedMilliseconds} " +
                        $"firstGroundMs={firstGroundMs} attached={attached} native={memory.NativeBytes} peak={memory.PeakBytes}");
                    if (saved <= 4 || saved % 10 == 0 || saved == expected || saved == timingCells)
                    {
                        var registry = RiverChannelRegistry.MeasurePublicationMemory(world.GenerationScheduler.CurrentRun.WorldId);
                        var scatter = manager.MeasureArchiveScatterMemory();
                        Console.WriteLine($"UC_GUIDE_ARCHIVE_OWNERS side={side} saved={saved} registryCells={registry.Cells} " +
                            $"ground={registry.GroundBytes} channelProducts={registry.ChannelProducts} channels={registry.ChannelBytes} " +
                            $"scatter={scatter.ScatterBytes} detachedScatter={scatter.DetachedScatterBytes} " +
                            $"managed={memory.ManagedBytes} pinned={memory.PinnedBytes} limit={memory.LimitBytes}");
                    }
                    if (saved > 0 && saved < expected && (saved == timingCells || saved % 100 == 0))
                        ReportGuideGenerationTiming(world, manager, world.GenerationScheduler.CurrentRun,
                            $"UC guide archive {side}km", saved, firstGroundMs, timer.ElapsedMilliseconds);
                }
                if (timingCells > 0 && saved >= timingCells) break;
                if (timer.Elapsed.TotalHours >= 16) throw new TimeoutException("Large Green Coast rebuild exceeded 16 hours.");
                await Task.Delay(10);
            }
            while (manager.IsRebuildingAll || manager.HasWork);

            Check(sawColdPreview && firstGroundMs >= 0, "UC guide archive: wireframe and the first finished native terrain appear before settlement.");
            Check(memory.PeakBytes <= memory.LimitBytes, "UC guide archive: measured payload stays inside the explicit budget.");
            var archive = manager.OpenAcceptedTerrainArchive(out var states);
            if (timingCells > 0)
            {
                Check(reported >= timingCells && archive == null, "UC guide archive: the production option captures the smoke cells without publishing an incomplete world.");
                return;
            }

            var native = world.GetComponentsInChildren<Terrain>(true).Where(ground => ground.terrainData != null).ToArray();
            int windowSide = 2 * radius + 1;
            Check(native.Length == windowSide * windowSide && native.All(ground => ground.terrainData.heightmapResolution == world.resolution),
                "UC guide archive: the complete rebuild retains only the configured full-detail native window.");
            Check(archive != null && archive.GridCells.offset == Coord.Zero && archive.GridCells.size == new Coord(side, side) &&
                states.Length == expected && reported == expected && manager.SettledArchiveBytes > 0,
                "UC guide archive: the full world publishes every cell after settlement.");
            if (archive != null)
            {
                int sampleCount = world.GetChunkResolution();
                using var stream = archive.OpenCell(side - 1, side - 1);
                var grids = states[expected - 1].CreateRebuildGridReader()(stream);
                Check(grids.Heights.Length == sampleCount * sampleCount && grids.Pristine.GetLength(0) == sampleCount,
                    "UC guide archive: a retired outer cell retains full native and pristine detail on disk.");
            }
            ReportGuideGenerationTiming(world, manager, world.GenerationScheduler.CurrentRun,
                $"UC guide archive {side}km", reported, firstGroundMs, timer.ElapsedMilliseconds);
            Console.WriteLine($"UC_GUIDE_ARCHIVE_FINAL side={side} elapsedMs={timer.ElapsedMilliseconds} firstGroundMs={firstGroundMs} lastCaptureMs={lastCaptureMs} " +
                $"saved={reported} bytes={manager.SettledArchiveBytes} attached={native.Length} peakAttachedAtCapture={peakAttached} " +
                $"native={memory.NativeBytes} peak={memory.PeakBytes} limit={memory.LimitBytes}");
        }

        // UC repair 37: retire a captured cell through both the cut and its withdrawal.
        private static Action QueueGuideDetachedCarveCheck(GameObject root, UniverseCreatorObject world,
            ChunkManager manager, int samples, out Action verifyRestored)
        {
            Terrain terrain = null, west = null;
            TerrainCollider collider = null;
            ReadProfileCarver carver = null;
            Vector2 probe = default, edge = default;
            float nativeHeight = 0f, nativeEdge = 0f, pristine = 0f, heightTolerance = 0f;
            float[,,] paint = null;
            var height = new float[1];

            Task Read(Vector2 point, bool raw = false) => manager.FillArchivedWaterGroundAsync(height, 1, 1,
                point, Vector2.right, Vector2.up, pristine: raw);

            void Release()
            {
                if (carver != null) WaterCarveRegistry.Unregister(carver);
                carver = null;
            }

            manager.EnqueueAfterSettle(() =>
            {
                var cells = root.GetComponentsInChildren<Terrain>();
                terrain = cells.Single(ground => ground.name == "Terrain_1_1");
                west = cells.Single(ground => ground.name == "Terrain_0_1");
                collider = terrain.GetComponent<TerrainCollider>();
                TerrainData data = terrain.terrainData;
                int x = samples / 2, z = samples / 2;
                Vector3 origin = terrain.transform.position;
                float spacing = data.size.x / (samples - 1);
                var point = origin + new Vector3(x * spacing, 0f, z * spacing);
                probe = new Vector2(point.x, point.z);
                edge = new Vector2(origin.x, point.z);
                nativeHeight = origin.y + data.GetHeight(x, z);
                nativeEdge = west.transform.position.y + west.terrainData.GetHeight(samples - 1, z);
                heightTolerance = data.size.y / 32766f + 0.001f;
                paint = data.GetAlphamaps(data.alphamapWidth / 2, data.alphamapHeight / 2, 1, 1);
                var layer = new WaterCarveLayer
                {
                    surfaceY = origin.y + (nativeHeight - origin.y) * 0.5f,
                    maxDepthMetres = 5f, shoreRunMetres = 3f * spacing,
                    ruggednessMetres = 0f, basinIrregularity = 0f, bevelMetres = 0f, corridorMetres = 0f
                };
                Vector3 east = Vector3.right * (4f * spacing), north = Vector3.forward * (4f * spacing);
                layer.ringPoints.AddRange(new[] { point - east - north, point - east + north,
                    point + east + north, point + east - north });
                layer.RecomputeBounds();
                long nativeBytes = world.ProductMemory.NativeBytes;
                bool retired = manager.TryRetireCapturedTerrain(new Coord(1, 1));
                Check(retired && world.ProductMemory.NativeBytes < nativeBytes && data == null &&
                    terrain.terrainData == null && collider != null && !collider.enabled && collider.terrainData == null,
                    "UC guide archive: retirement destroys native terrain, clears collision and releases tracked native bytes.");
                Check(west.rightNeighbor == null, "UC guide archive: the attached neighbour unlinks from retired terrain.");
                manager.StartArchiveWaterStep(async () =>
                {
                    await Read(probe, raw: true);
                    pristine = height[0];
                    await Read(probe);
                    Check(Mathf.Abs(height[0] - nativeHeight) < 0.001f,
                        "UC guide archive: detached ground starts at the captured native height.");
                });
                carver = new ReadProfileCarver { CarveWorld = world, CarveLayer = layer };
            });
            manager.EnqueueAfterSettle(() =>
            {
                WaterCarveRegistry.Register(carver);
                manager.ReapplySettledCarves();
            });
            manager.EnqueueAfterSettle(() => manager.StartArchiveWaterStep(async () =>
            {
                await Read(probe);
                Check(terrain.terrainData == null && height[0] < nativeHeight - 1f,
                    "UC guide archive: a late basin persists its cut while the target terrain is detached.");
                await Read(probe, raw: true);
                Check(height[0] == pristine, "UC guide archive: the detached re-cut preserves the pristine lattice.");
                await Read(edge);
                Check(Mathf.Abs(height[0] - nativeEdge) < 0.001f,
                    "UC guide archive: the detached cell keeps its native neighbour's seam height.");
                WaterCarveRegistry.Unregister(carver);
                carver = null;
            }));
            manager.EnqueueAfterSettle(manager.ReapplySettledCarves);
            manager.EnqueueAfterSettle(() => manager.StartArchiveWaterStep(async () =>
            {
                try
                {
                    await Read(probe);
                    Check(Mathf.Abs(height[0] - nativeHeight) <= heightTolerance,
                        "UC guide archive: withdrawing the basin recovers the captured ground within native height precision.");
                    await Read(edge);
                    Check(Mathf.Abs(height[0] - nativeEdge) < 0.001f,
                        "UC guide archive: recovering detached ground preserves the shared edge.");
                }
                finally { Release(); }
            }));
            verifyRestored = () =>
            {
                if (paint == null || terrain == null) return;
                TerrainData restored = terrain.terrainData;
                Check(restored != null && collider != null && collider.enabled && collider.terrainData == restored &&
                    west.rightNeighbor == terrain && terrain.leftNeighbor == west,
                    "UC guide archive: the accepted archive restores collision and links both sides of the seam.");
                if (restored == null) return;
                Check(Mathf.Abs(terrain.transform.position.y + restored.GetHeight(samples / 2, samples / 2) - nativeHeight) <= heightTolerance,
                    "UC guide archive: native restoration preserves the recovered ground.");
                var weights = restored.GetAlphamaps(restored.alphamapWidth / 2, restored.alphamapHeight / 2, 1, 1);
                Check(paint.Cast<float>().SequenceEqual(weights.Cast<float>()),
                    "UC guide archive: native restoration preserves the retired cell's surface weights.");
            };
            return Release;
        }

        // UC repair 37: persist the accepted revision and load it through the ordinary scene-open driver.
        private static async Task CheckGuideArchiveSceneReopen(GameObject root, UniverseCreatorObject world, Terrain[] terrain,
            string folder, int samples, int probeX, int probeZ)
        {
            var original = root.scene;
            var active = SceneManager.GetActiveScene();
            var layout = world.GetTerrainGrid();
            var graphAsset = world.graph;
            var data = terrain.Select(ground => ground.terrainData).ToArray();
            var colliders = terrain.Select(ground => ground.GetComponent<TerrainCollider>()).ToArray();
            var probe = terrain.Single(ground => ground.name == "Terrain_0_0").terrainData;
            float height = probe.GetHeights(probeX, probeZ, 1, 1)[0, 0];
            var paint = probe.GetAlphamaps(probe.alphamapWidth / 2, probe.alphamapHeight / 2, 1, 1);
            var layers = probe.terrainLayers;
            Check(layers.Length > 1 && layers[0] == world.terrainLayers[0] && layers.Skip(1).Any(layer =>
                layer != null && layer.name.StartsWith("UC_Described_Layer_", StringComparison.Ordinal)),
                "UC guide archive reopen: the original surface includes an authored layer and generated descriptors.");
            string path = folder + "/World.unity";
            Scene scene = default;
            try
            {
                // UC repair 37: batch starts with an untitled scene that must have a file before opening an additive fixture.
                if (string.IsNullOrEmpty(original.path) && !EditorSceneManager.SaveScene(original, folder + "/Startup.unity"))
                    throw new IOException("Could not save the startup scene for the additive terrain archive fixture.");
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                try
                {
                    SceneManager.MoveGameObjectToScene(root, scene);
                    root.hideFlags = HideFlags.None;
                    for (int i = 0; i < terrain.Length; i++)
                    {
                        terrain[i].terrainData = null;
                        colliders[i].terrainData = null;
                    }
                    if (!EditorSceneManager.SaveScene(scene, path)) throw new IOException("Could not save the terrain archive fixture scene.");
                }
                finally
                {
                    for (int i = 0; i < terrain.Length; i++)
                    {
                        terrain[i].terrainData = data[i];
                        colliders[i].terrainData = data[i];
                    }
                    root.hideFlags = HideFlags.DontSave;
                    if (root.scene == scene) SceneManager.MoveGameObjectToScene(root, original);
                }
                EditorSceneManager.CloseScene(scene, true);
                scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                var reopenedWorld = scene.GetRootGameObjects().Single().GetComponent<UniverseCreatorObject>();
                var reopenedManager = reopenedWorld.Chunks;
                // UC repair 37: a new scheduler already owns revision 1 before any graph generation runs.
                var initialRun = reopenedWorld.GenerationScheduler.CurrentRun;
                Check(reopenedWorld.graph == graphAsset && reopenedManager.HasWork && !reopenedManager.IsGenerating && initialRun.Revision == 1,
                    "UC guide archive reopen: opening the scene wakes the Editor restore pump without starting a graph generation.");
                var restoreTime = System.Diagnostics.Stopwatch.StartNew();
                while (reopenedManager.HasWork && restoreTime.Elapsed.TotalSeconds < 60)
                {
                    reopenedManager.PumpCompleted();
                    await Task.Yield();
                }
                Check(!reopenedManager.HasWork && reopenedWorld.GenerationScheduler.CurrentRun.Equals(initialRun) &&
                    string.IsNullOrEmpty(reopenedManager.TerrainResidencyDiagnostic),
                    "UC guide archive reopen: all reads retire without a graph run. " + reopenedManager.TerrainResidencyDiagnostic);
                var foreignMain = ScriptableObject.CreateInstance<Graph>();
                foreignMain.SetDomain(UCGraphDomain.TerrainWater);
                try
                {
                    reopenedWorld.graph = foreignMain;
                    Check(!reopenedManager.RestoreNextCompanionGround(initialRun, out _) &&
                        !reopenedManager.HasCompanionGround(initialRun),
                        "Task 38 reopened archive ground cannot back a different Main Node Graph.");
                }
                finally
                {
                    reopenedWorld.graph = graphAsset;
                    UnityEngine.Object.DestroyImmediate(foreignMain);
                }
                int companionRestored = 0;
                string companionDiagnostic = null;
                while (companionRestored < layout.Cells.Count &&
                    reopenedManager.RestoreNextCompanionGround(initialRun, out companionDiagnostic)) companionRestored++;
                Check(companionRestored == layout.Cells.Count &&
                    reopenedManager.CaptureGraphVegetationRegions(initialRun).Count == layout.Cells.Count &&
                    reopenedWorld.GenerationScheduler.IsCurrent(initialRun) && !reopenedManager.IsGenerating,
                    "Task 38 reopening with the matching Main Node Graph makes saved terrain available to companions without regeneration. " + companionDiagnostic);
                var restored = reopenedWorld.GetComponentsInChildren<Terrain>(true);
                var restoredLayout = reopenedWorld.GetTerrainGrid();
                Check(restoredLayout.Cells.offset == layout.Cells.offset && restoredLayout.Cells.size == layout.Cells.size &&
                    restoredLayout.Anchor == layout.Anchor && restoredLayout.CellSize == layout.CellSize,
                    "UC-T09-04: scene reopen keeps the archived lattice, signed bounds and pitch.");
                for (int index = 0; index < layout.Cells.Count; index++)
                {
                    Coord cell = layout.CellAtIndex(index);
                    Terrain ground = restored.SingleOrDefault(candidate => candidate.name == $"Terrain_{cell.x}_{cell.z}");
                    Check(ground != null && ground.transform.position == layout.CellCorner(cell) && ground.terrainData != null &&
                        ground.terrainData.size.x == layout.CellSize && ground.terrainData.size.z == layout.CellSize,
                        "UC-T09-04: the reopened native holder retains the saved corner and pitch for " + cell);
                }
                Check(restored.Length == terrain.Length && restored.All(ground => ground.terrainData != null &&
                    ground.gameObject.activeInHierarchy && ground.drawHeightmap && ground.terrainData.heightmapResolution == samples &&
                    ground.GetComponent<TerrainCollider>().terrainData == ground.terrainData) && GuideNativeSeamsMatch(restored, samples, layout.Cells.size),
                    "UC guide archive reopen: all native terrains, colliders and linked seams restore at the saved resolution.");
                var restoredProbe = restored.Single(ground => ground.name == "Terrain_0_0").terrainData;
                if (restoredProbe == null) return;
                var restoredPaint = restoredProbe.GetAlphamaps(restoredProbe.alphamapWidth / 2, restoredProbe.alphamapHeight / 2, 1, 1);
                Check(restoredProbe.GetHeights(probeX, probeZ, 1, 1)[0, 0] == height && !restoredProbe.GetHoles(probeX, probeZ, 1, 1)[0, 0] &&
                    restoredPaint.Cast<float>().Zip(paint.Cast<float>(), (a, b) => Mathf.Abs(a - b)).All(delta => delta < 0.005f) &&
                    restoredPaint.Length == paint.Length,
                    "UC guide archive reopen: the settled carve, hole and painted weights survive the scene round trip.");
                var restoredLayers = restoredProbe.terrainLayers;
                Check(restoredLayers.Length == layers.Length && restoredLayers[0] == layers[0] &&
                    restoredLayers.Zip(layers, (a, b) => a != null && b != null && a.name == b.name && a.tileSize == b.tileSize &&
                        a.diffuseTexture == b.diffuseTexture).All(matches => matches),
                    "UC guide archive reopen: authored layer identity and generated texture assignments survive the scene round trip.");
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
                if (active.IsValid() && active.isLoaded) SceneManager.SetActiveScene(active);
            }
        }

        // UC-T39.1: report the same native coverage sample at both accepted stages.
        private static void CheckGuideIndexedPalette(Terrain[] terrain, TerrainLayer authoredLayer, int layerCount, string stage)
        {
            const int authoredSlot = 2;
            foreach (Terrain ground in terrain)
            {
                TerrainData data = ground.terrainData;
                bool indexed = data != null && data.alphamapLayers == layerCount &&
                    data.terrainLayers.ElementAtOrDefault(authoredSlot) == authoredLayer;
                Check(indexed, $"UC-T39.1: {stage} keeps the authored layer in slot {authoredSlot} on {ground.name}.");
                if (!indexed) continue;

                // Use the same control-map texel before and after rebuilding each cell.
                int x = data.alphamapWidth / 2, z = data.alphamapHeight / 2;
                float[,,] weights = data.GetAlphamaps(x, z, 1, 1);
                Check(HasNormalizedNativeSplat(data, weights),
                    $"UC-T39.1: {stage} has normalized native weights on {ground.name} at ({x}, {z}).");
                Console.WriteLine(FormattableString.Invariant(
                    $"UC-T39.1 {stage} {ground.name}: texel=({x},{z}) slot={authoredSlot} weight={weights[0, 0, authoredSlot]:R}"));
            }
        }

        // UC repair 37: a second real graph rebuild must preserve native edits and weld accepted neighbours again.
        private static async Task CheckGuideSculptedRebuild(UniverseCreatorObject world, ChunkManager manager, Terrain[] terrain, int samples)
        {
            Check(GuideNativeSeamsMatch(terrain, samples, world.TerrainCells.size), "UC guide native: cold rebuild links and welds all four adjacent edges.");
            Terrain sculpted = terrain[0];
            TerrainData previousData = sculpted.terrainData;
            int centre = samples / 2;
            float original = previousData.GetHeights(centre, centre, 1, 1)[0, 0];
            float edited = original < 0.5f ? original + 0.04f : original - 0.04f;
            previousData.SetHeights(centre, centre, new float[,] { { edited } });
            float expected = previousData.GetHeights(centre, centre, 1, 1)[0, 0];
            Check(manager.CaptureManualEdits() > 0, "UC guide native: a native brush edit is saved before regeneration.");

            GenerationRunId previousRun = world.GenerationScheduler.CurrentRun;
            manager.RebuildAll();
            GenerationRunId rebuilt = world.GenerationScheduler.CurrentRun;
            Check(rebuilt.IsAssigned && !rebuilt.Equals(previousRun) && sculpted.terrainData == previousData,
                "UC guide native: a new run retains the sculpted surface until a replacement can commit.");
            int callbacks = 0;
            manager.RunAfterSettle(() => callbacks++);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (manager.IsRebuildingAll || manager.HasWork)
            {
                manager.PumpCompleted();
                if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic)) throw new InvalidOperationException(manager.ReadinessDiagnostic);
                if (timer.Elapsed.TotalMinutes >= 2) throw new TimeoutException("Sculpted Green Coast rebuild exceeded two minutes.");
                await Task.Delay(10);
            }

            Check(callbacks == 1 && Enumerable.Range(0, 4).All(cell =>
                    manager.TryGetChunkReadiness(new Coord(cell % 2, cell / 2), out var state) &&
                    state.TerrainAccepted && state.Visible && state.AcceptedRun.Equals(rebuilt)),
                "UC guide native: all sculpted-rebuild cells accept and draw in the new run and settlement fires once.");
            Check(sculpted.terrainData != null && Mathf.Abs(sculpted.terrainData.GetHeights(centre, centre, 1, 1)[0, 0] - expected) <= 4e-5f,
                "UC guide native: the rebuilt terrain retains the brush delta within native height quantization.");
            Check(GuideNativeSeamsMatch(terrain, samples, world.TerrainCells.size), "UC guide native: sculpted rebuild links and welds all four adjacent edges.");
        }

        private static bool GuideNativeSeamsMatch(Terrain[] terrain, int samples, Coord cells)
        {
            int edges = 0;
            foreach (Terrain ground in terrain)
            {
                TerrainData data = ground.terrainData;
                Terrain right = ground.rightNeighbor;
                Terrain top = ground.topNeighbor;
                if (data == null || data.heightmapResolution != samples) return false;
                if (right != null)
                {
                    if (right.leftNeighbor != ground || right.terrainData == null || right.terrainData.heightmapResolution != samples) return false;
                    if (!GuideNativeEdgeMatches(data.GetHeights(samples - 1, 0, 1, samples), right.terrainData.GetHeights(0, 0, 1, samples))) return false;
                    edges++;
                }
                if (top != null)
                {
                    if (top.bottomNeighbor != ground || top.terrainData == null || top.terrainData.heightmapResolution != samples) return false;
                    if (!GuideNativeEdgeMatches(data.GetHeights(0, samples - 1, samples, 1), top.terrainData.GetHeights(0, 0, samples, 1))) return false;
                    edges++;
                }
            }
            return edges == (cells.x - 1) * cells.z + (cells.z - 1) * cells.x;
        }

        private static bool GuideNativeEdgeMatches(float[,] first, float[,] second)
        {
            for (int z = 0; z < first.GetLength(0); z++) for (int x = 0; x < first.GetLength(1); x++)
                if (Mathf.Abs(first[z, x] - second[z, x]) > 2e-5f) return false;
            return true;
        }

        /// <summary>Measures native terrain-only allocations for 11, 20 and 30 km world settings with 1 km cells.</summary>
        /// <remarks>Isolated Windows Editor batch entry. Builds one central buffered window per size with the effective height resolution,
        /// 512-square alphamaps and eight shared terrain layers. It does not generate a world, render frames or measure Android costs.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode.</exception>
        public static void RunLargeWorldTerrainMemoryBatch() => RunLargeWorldTerrainMemory(new[] { 11, 20, 30 }, false);

        /// <summary>Measures 512 terrain intervals (513 height samples) per 1 km cell for 20 km and 30 km worlds.</summary>
        /// <remarks>Measures native window allocations and encodes all cells of a synthetic terrain for storage comparison.
        /// The production resolution policy is logged separately. The encoded payload is a diagnostic format.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode.</exception>
        public static void RunLargeWorldFullDetailTerrainMemoryBatch() => RunLargeWorldTerrainMemory(new[] { 20, 30 }, true);

        private static void RunLargeWorldTerrainMemory(int[] worldSizesKm, bool measureRequestedHeightSamples)
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Terrain memory measurement requires isolated batch mode.");
            checks = 0; failures.Clear();
            var root = new GameObject("UC large world terrain memory"); root.SetActive(false);
            const int requestedHeightSamples = 513, alphaResolution = 512, layerCount = 8;
            var layers = new TerrainLayer[layerCount];
            try
            {
                for (int i = 0; i < layers.Length; i++) layers[i] = new TerrainLayer();
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.chunkSizeMeters = 1000; world.terrainLayers = layers;
                world.residentWindowPerSide = 5; world.bufferRingWidth = 1;
                var weights = new float[alphaResolution, alphaResolution, layerCount];
                for (int z = 0; z < alphaResolution; z++) for (int x = 0; x < alphaResolution; x++)
                    weights[z, x, (z / 64 + x / 64) % layerCount] = 1;

                foreach (int worldKm in worldSizesKm)
                {
                    world.worldSizeKm = worldKm;
                    world.resolution = requestedHeightSamples;
                    world.ValidateSettings();
                    int effective = world.GetChunkResolution();
                    int measured = measureRequestedHeightSamples ? requestedHeightSamples : effective;
                    int interior = world.residentWindowPerSide * world.residentWindowPerSide;
                    int windowSide = 2 * world.GetStreamRadius() + 1;
                    var terrain = new TerrainData[windowSide * windowSide];
                    var heights = new float[measured, measured];
                    for (int z = 0; z < measured; z++) for (int x = 0; x < measured; x++)
                        heights[z, x] = 0.2f + 0.1f * x / (measured - 1);
                    Check(world.chunkCountPerSide == worldKm && world.GetChunkSize() == 1000f && interior == 25 && terrain.Length == 49,
                        "UC terrain memory: " + worldKm + " km computes a 25-cell window plus buffer.");
                    Check(effective == (worldKm == 11 ? 513 : 257),
                        "UC terrain memory: " + worldKm + " km uses the current desktop terrain resolution policy.");
                    try
                    {
                        long objectBytes = 0, alphaTextureBytes = 0, interiorObjectBytes = 0, interiorAlphaTextureBytes = 0;
                        long before = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
                        float cellSize = world.GetChunkSize();
                        var size = new Vector3(cellSize, world.maxHeightMeters, cellSize);
                        for (int i = 0; i < terrain.Length; i++)
                        {
                            TerrainData data = terrain[i] = TerrainBuilder.GetOrCreateTerrainData(null, measured, size);
                            data.alphamapResolution = alphaResolution;
                            TerrainBuilder.ApplyLayers(data, world);
                            data.SetHeights(0, 0, heights);
                            data.SetAlphamaps(0, 0, weights);
                            long bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(data);
                            long alphaBytes = 0;
                            foreach (Texture2D texture in data.alphamapTextures)
                                alphaBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(texture);
                            objectBytes += bytes; alphaTextureBytes += alphaBytes;
                            if (i < interior) { interiorObjectBytes += bytes; interiorAlphaTextureBytes += alphaBytes; }
                        }
                        long allocatedDelta = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() - before;
                        Check(terrain.All(data => data.heightmapResolution == measured && data.alphamapLayers == layerCount &&
                            data.alphamapResolution == alphaResolution) && objectBytes > 0 && alphaTextureBytes > 0,
                            $"UC terrain memory: {worldKm} km allocates {measured} native height samples and returns profiler sizes.");
                        Console.WriteLine($"UC terrain memory: worldKm={worldKm} gridSide={world.chunkCountPerSide} requested={requestedHeightSamples} " +
                            $"validated={world.resolution} effective={effective} measured={measured} heightIntervals={measured - 1} " +
                            $"interior={interior} buffered={terrain.Length} terrainDataBytes25={interiorObjectBytes} " +
                            $"alphaTextureBytes25={interiorAlphaTextureBytes} terrainDataBytes49={objectBytes} " +
                            $"alphaTextureBytes49={alphaTextureBytes} editorAllocatedDeltaBytes49={allocatedDelta} " +
                            $"terrainDataBytesPerCell={objectBytes / terrain.Length} alphaTextureBytesPerCell={alphaTextureBytes / terrain.Length} " +
                            $"editorFullGridPlanningMiB={world.RecommendedProductMemoryMiB()}");
                    }
                    finally { foreach (TerrainData data in terrain) if (data != null) UnityEngine.Object.DestroyImmediate(data); }
                    if (measureRequestedHeightSamples)
                        MeasureLargeWorldTerrainStorage(world.chunkCountPerSide, measured, alphaResolution, layerCount);
                }
            }
            catch (Exception error) { Check(false, "UC terrain memory diagnostic exception: " + error); }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                foreach (TerrainLayer layer in layers) if (layer != null) UnityEngine.Object.DestroyImmediate(layer);
            }
            Console.WriteLine(Report(failures.Count == 0)); EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        // UC repair 37: measure independent cell blocks so the disk comparison includes every cell and permits random access.
        private static void MeasureLargeWorldTerrainStorage(int gridSide, int heightSamples, int alphaResolution, int layerCount)
        {
            var noise = new Noise(37);
            var heights = new byte[heightSamples * heightSamples * sizeof(ushort)];
            var weights = new byte[alphaResolution * alphaResolution * layerCount];
            using var compressed = new MemoryStream();
            long heightBytes = 0, weightBytes = 0;
            int intervals = heightSamples - 1, encodedCells = 0;

            for (int cellZ = 0; cellZ < gridSide; cellZ++) for (int cellX = 0; cellX < gridSide; cellX++)
            {
                Array.Clear(weights, 0, weights.Length);
                for (int z = 0; z < heightSamples; z++) for (int x = 0; x < heightSamples; x++)
                {
                    int worldX = cellX * intervals + x, worldZ = cellZ * intervals + z;
                    float elevation = 0.8f * noise.Perlin(worldX / 4096f, worldZ / 4096f) +
                        0.2f * noise.Perlin(worldX / 97f, worldZ / 97f);
                    int height = Mathf.RoundToInt(Mathf.Clamp01(elevation) * ushort.MaxValue);
                    int sample = (z * heightSamples + x) * sizeof(ushort);
                    heights[sample] = (byte)(height & byte.MaxValue);
                    heights[sample + 1] = (byte)(height >> 8);

                    if (x >= alphaResolution || z >= alphaResolution) continue;
                    float band = Mathf.Clamp01((elevation - 0.25f) * 2f) * (layerCount - 1);
                    int lower = Mathf.Min((int)band, layerCount - 2);
                    int upperWeight = Mathf.RoundToInt((band - lower) * byte.MaxValue);
                    int pixel = (z * alphaResolution + x) * layerCount + lower;
                    weights[pixel] = (byte)(byte.MaxValue - upperWeight);
                    weights[pixel + 1] = (byte)upperWeight;
                }

                heightBytes += MeasureCompressedTerrainBlock(compressed, heights);
                weightBytes += MeasureCompressedTerrainBlock(compressed, weights);
                encodedCells++;
            }

            Check(encodedCells == gridSide * gridSide && heightBytes > 0 && weightBytes > 0,
                $"UC terrain storage: encoded all {gridSide * gridSide} cells with {heightSamples} height samples.");
            Console.WriteLine($"UC terrain storage: sideKm={gridSide} encodedCells={encodedCells} heightSamples={heightSamples} " +
                $"alphaResolution={alphaResolution} layers={layerCount} rawHeightBytes={(long)heights.Length * encodedCells} " +
                $"rawWeightBytes={(long)weights.Length * encodedCells} gzipHeightBytes={heightBytes} gzipWeightBytes={weightBytes} " +
                $"gzipTotalBytes={heightBytes + weightBytes}");
        }

        private static long MeasureCompressedTerrainBlock(MemoryStream output, byte[] bytes)
        {
            output.SetLength(0);
            using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(bytes, 0, bytes.Length);
            return output.Length;
        }

        private static Graph BuildGuideGraph(GuideGraph definition)
        {
            Graph graph = ScriptableObject.CreateInstance<Graph>();
            try
            {
                graph.SetDomain((UCGraphDomain)Enum.Parse(typeof(UCGraphDomain), definition.domain));
                foreach (GuideNode record in definition.nodes)
                {
                    Generator node = NodeCatalog.Instantiate(NodeCatalog.All.Single(e => e.nodeName == record.name));
                    node.id = record.id;
                    foreach (GuideSetting setting in record.settings)
                    {
                        FieldInfo field = node.GetType().GetField(setting.name, BindingFlags.Instance | BindingFlags.Public);
                        if (field == null) throw new InvalidOperationException(record.name + " has no saved field " + setting.name);
                        field.SetValue(node, ParseGuideValue(field.FieldType, setting.value));
                    }
                    graph.nodes.Add(node);
                }
                foreach (GuideWire wire in definition.wires)
                {
                    Port[] outputs = graph.GetNodeById(wire.source).GetOutputs(), inputs = graph.GetNodeById(wire.target).GetInputs();
                    int outlet = Array.FindIndex(outputs, p => p.name == wire.output), inlet = Array.FindIndex(inputs, p => p.name == wire.input);
                    if (outlet < 0 || inlet < 0 || outputs[outlet].type != inputs[inlet].type)
                        throw new InvalidOperationException("Invalid guide wire: " + wire.source + "/" + wire.output + " -> " + wire.target + "/" + wire.input);
                    graph.connections.Add(new Connection(wire.source, outlet, wire.target, inlet));
                }
                return graph;
            }
            catch { UnityEngine.Object.DestroyImmediate(graph); throw; }
        }

        private static object ParseGuideValue(Type type, string text)
        {
            if (type == typeof(string)) return text;
            if (type.IsEnum) return Enum.Parse(type, text);
            if (type == typeof(Vector2) || type == typeof(Rect))
            {
                float[] values = text.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                if (type == typeof(Vector2) && values.Length == 2) return new Vector2(values[0], values[1]);
                if (type == typeof(Rect) && values.Length == 4) return new Rect(values[0], values[1], values[2], values[3]);
                throw new InvalidOperationException("Invalid guide vector/region: " + text);
            }
            return Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
        }

        private static ulong GuideHeightFingerprint(float[,] values)
        {
            if (values == null) throw new InvalidOperationException("The guide produced no Height Output.");
            ulong hash = 14695981039346656037UL;
            foreach (float value in values)
            {
                if (float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidOperationException("Nonfinite guide height.");
                hash = unchecked((hash ^ (uint)value.GetHashCode()) * 1099511628211UL);
            }
            return hash;
        }
    }
}
