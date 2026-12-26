// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.WorldFirstBench.cs - batch test for Build World First (v4).
//
//  Entry points (batch mode only):
//    UniverseCreator.Editor.Diagnostics.UCWorldBuildDriver.RunWorldFirstBatch
//        Builds the same 20 km / 10x10 fixture as WindowCacheBench, opens the real
//        UCWorldFirstBuilderWindow (2 tiles per side, 513 samples), invokes its
//        Build(), saves the scene and takes screenshots across the tile edges.
//    UniverseCreator.Editor.Diagnostics.UCWorldBuildDriver.RunWorldFirstReopenBatch
//        Opens the saved scene in a fresh Unity start, checks the tiles and takes
//        the same screenshots.
//
//  Output: console lines "UC_WORLDFIRST_BENCH ..." / "UC_WORLDFIRST_REOPEN ...",
//  a *_DATA.txt in <project>/Logs and worldfirst_<tag>_<shot>.png in <project>/Logs.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UniverseCreator;
using UniverseCreator.Nodes;
using UniverseCreator.TerrainSystem;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        private const string WorldFirstRootFolder = "Assets/UniverseCreatorGenerated/WorldFirst";
        private const string WorldFirstScenePath = "Assets/UniverseCreatorGenerated/WorldFirst/WorldFirstScene.unity";
        private const int WorldFirstTiles = 2;
        private const int WorldFirstSamples = 513;

        // Optional override for the 10-tiles-at-257 full-world run: set UC_WORLDFIRST_TILES=10
        // and UC_WORLDFIRST_SAMPLES=257 before starting Unity. Unset = the normal 2 x 2 @ 513.
        private static int WorldFirstTilesForRun
        {
            get
            {
                int v;
                return int.TryParse(Environment.GetEnvironmentVariable("UC_WORLDFIRST_TILES"), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v >= 1 && v <= 32
                    ? v : WorldFirstTiles;
            }
        }

        private static int WorldFirstSamplesForRun
        {
            get
            {
                int v;
                return int.TryParse(Environment.GetEnvironmentVariable("UC_WORLDFIRST_SAMPLES"), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && (v == 129 || v == 257 || v == 513)
                    ? v : WorldFirstSamples;
            }
        }

        private static string WorldFirstLabel(int tiles, int samples) => "WF_" + tiles + "x" + tiles + "_" + samples;

        // ------------------------------------------------------------------
        //  Batch entry 1: build with the real window
        // ------------------------------------------------------------------

        // Phase 4.2: gives an in-memory fixture graph stable node ids so its content hash (the margin
        // cache key) is the same on every run. Saved Editor graphs already carry stable ids.
        private static void StabilizeNodeIds(Graph graph, string prefix)
        {
            if (graph == null || graph.nodes == null) return;
            var map = new Dictionary<string, string>(graph.nodes.Count);
            for (int i = 0; i < graph.nodes.Count; i++)
            {
                Generator node = graph.nodes[i];
                if (node == null) continue;
                string stable = prefix + i.ToString("D3");
                if (!string.IsNullOrEmpty(node.id)) map[node.id] = stable;
                node.id = stable;
            }
            if (graph.connections != null)
                for (int i = 0; i < graph.connections.Count; i++)
                {
                    Connection c = graph.connections[i];
                    if (!string.IsNullOrEmpty(c.sourceNodeId) && map.TryGetValue(c.sourceNodeId, out string s)) c.sourceNodeId = s;
                    if (!string.IsNullOrEmpty(c.targetNodeId) && map.TryGetValue(c.targetNodeId, out string t)) c.targetNodeId = t;
                    graph.connections[i] = c;
                }
        }

        public static async void RunWorldFirstBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("World First bench requires isolated batch mode.");
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string dataPath = Path.Combine(projectRoot, "Logs", "UC_WORLDFIRST_BENCH_" + stamp + "_DATA.txt");
            var buffer = new StringBuilder();
            Action<string> log = s =>
            {
                string line = s ?? string.Empty;
                Console.WriteLine("UC_WORLDFIRST_BENCH " + line);
                buffer.AppendLine(line);
            };
            // Phase 3.1 / 4.1 / 4.2: capture the window's own [UC World First] diagnostics into the DATA file.
            Application.LogCallback worldFirstLog = (condition, stackTrace, type) =>
            {
                if (type != LogType.Log || string.IsNullOrEmpty(condition) || !condition.StartsWith("[UC World First]", StringComparison.Ordinal)) return;
                buffer.AppendLine(condition);
            };
            Application.logMessageReceived += worldFirstLog;

            bool ok = true;
            GameObject fixtureRoot = null;
            var graphs = new List<Graph>();
            UniverseCreatorObject world = null;
            EditorWindow window = null;
            try
            {
                float km = 20f;
                log("START unity=" + Application.unityVersion + " project=" + projectRoot + " batch=" + Application.isBatchMode +
                    " gfx=" + SystemInfo.graphicsDeviceType + " data=" + dataPath);
                log("HOST cores=" + SystemInfo.processorCount + " ramMiB=" + SystemInfo.systemMemorySize + " globalWorkerLimit=" + WorldGenerationScheduler.GlobalWorkerLimit);

                // --- in-memory graphs, same builders as WorldCreate ---
                var lighting = ScriptableObject.CreateInstance<Graph>();
                lighting.name = "Bench_Lighting";
                lighting.SetDomain(UCGraphDomain.LightingClimateWeather);
                graphs.Add(lighting);
                BuildLightingGraph(lighting, km);
                // Phase 4.2: the lighting graph's Climate Baseline node uses its own node id as the climate band Id,
                // which enters the climate prepared-input hash and so the terrain graph hash; keep it stable per fixture.
                StabilizeNodeIds(lighting, "wf-light-");

                var terrain = ScriptableObject.CreateInstance<Graph>();
                terrain.name = "Bench_Terrain";
                terrain.SetDomain(UCGraphDomain.TerrainWater);
                graphs.Add(terrain);
                BuildMainGraph(terrain, km);
                // Phase 4.2: stable node ids per fixture graph so the margin cache key (graph content hash)
                // is the same on a cold and a warm run. Saved Editor graphs already have stable ids.
                StabilizeNodeIds(terrain, "wf-terrain-");
                log("GRAPHS lightingNodes=" + lighting.nodes.Count + " terrainNodes=" + terrain.nodes.Count + " terrainWires=" + terrain.connections.Count +
                    " requiresTerrainClimate=" + UCWorldGraphBindings.RequiresTerrainClimate(terrain));

                // --- fixture: exactly the WorldCreate (D38) settings ---
                fixtureRoot = new GameObject("UC world first bench") { hideFlags = HideFlags.DontSave };
                fixtureRoot.SetActive(false);
                world = fixtureRoot.AddComponent<UniverseCreatorObject>();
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
                var water = fixtureRoot.AddComponent<UCWaterSystemManager>();
                water.enabled = false;
                water.source = UCWaterSystemManager.WaterSource.Both;
                water.waterLayer = LayerMask.NameToLayer("Water");
                water.driveWorldWaterLayer = true;
                water.nodeSeaLevel = SeaLevel;
                water.newBodyBedSource = UCWaterBody.BedSource.Terrain;
                water.newBodyBuildTrigger = UCWaterBody.BuildTrigger.Manual;
                int pushed = water.ApplyToGraph(terrain);
                log("WATER pushed=" + pushed + " waterLayer=" + water.waterLayer + " seaLevel=" + BenchD(water.nodeSeaLevel));

                // --- weather clock holder + bindings ---
                var weather = fixtureRoot.AddComponent<UCWeatherSystemManager>();
                weather.enabled = false;
                var bindings = fixtureRoot.AddComponent<UCWorldGraphBindings>();
                world.graph = terrain;
                bindings.LightingGraph = lighting;

                log("BUDGET recommendedMiB=" + recommended + " budgetMiB=" + budget + " mem=" + BenchMem(world.ProductMemory));
                TerrainGridLayout grid = world.GetTerrainGrid();
                log("GRID cells=" + grid.Cells.offset.x + "," + grid.Cells.offset.z + " size=" + grid.Cells.size.x + "x" + grid.Cells.size.z +
                    " anchor=" + BenchV(grid.Anchor) + " cellSize=" + BenchD(grid.CellSize) + " chunkRes=" + world.GetChunkResolution() +
                    " chunkSize=" + BenchD(world.GetChunkSize()) + " worldSize=" + BenchV(world.GetWorldSize()) + " maxHeight=" + BenchD(WorldMaxHeightMetres));

                // --- the real window, driven through reflection ---
                Type windowType = typeof(UCWorldBuildDriver).Assembly.GetType("UniverseCreator.Editor.Windows.UCWorldFirstBuilderWindow", true);
                window = (EditorWindow)ScriptableObject.CreateInstance(windowType);
                FieldInfo worldField = windowType.GetField("world", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo tilesField = windowType.GetField("tiles", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo samplesField = windowType.GetField("tileSamples", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo buildingField = windowType.GetField("building", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo statusField = windowType.GetField("status", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo runField = windowType.GetField("run", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo buildMethod = windowType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic);
                int runTiles = WorldFirstTilesForRun;
                int runSamples = WorldFirstSamplesForRun;
                string runLabel = WorldFirstLabel(runTiles, runSamples);
                worldField.SetValue(window, world);
                tilesField.SetValue(window, runTiles);
                samplesField.SetValue(window, runSamples);

                // Per-node timings for the run the window begins itself.
                world.GenerationScheduler.Metrics.Enabled = true;
                world.GenerationScheduler.Metrics.Scenario = "WorldFirst v4";

                string folderBefore = WorldFirstLatestFolder(projectRoot);
                string fadeEnv = Environment.GetEnvironmentVariable("UC_SEAM_FADE_METRES");
                log("BUILD invoke tiles=" + runTiles + " tileSamples=" + runSamples + " UC_SEAM_FADE_METRES=" + (fadeEnv ?? "(unset)") +
                    " memBefore=" + BenchMem(world.ProductMemory));
                WorldFirstProcessLine("before", log);
                // Native C++ thermal erosion bridge (UCThermalEditor.dll): confirm the DLL opens, the ABI
                // matches and the SHA-256 file is valid before the build, and count accepted native passes.
                long nativeBefore = ThermalErosionNative.AcceptedPasses;
                log("NATIVE before status=" + ThermalErosionNative.Status + " acceptedPasses=" + nativeBefore +
                    " dllExists=" + File.Exists(Path.Combine(projectRoot, ThermalErosionNative.SourceAssetPath)) +
                    " shaExists=" + File.Exists(Path.Combine(projectRoot, ThermalErosionNative.SourceAssetPath + ThermalErosionNative.DigestSuffix)) +
                    " arch=" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
                var clock = Stopwatch.StartNew();
                buildMethod.Invoke(window, null);
                int poll = 0;
                long maxWorkingSet = 0L, maxPrivateBytes = 0L;
                long lastPeak = 0L;
                while ((bool)buildingField.GetValue(window) && clock.Elapsed.TotalMinutes < 45)
                {
                    await Task.Delay(200);
                    poll++;
                    WorldFirstSampleProcess(out long ws, out long priv);
                    if (ws > maxWorkingSet) maxWorkingSet = ws;
                    if (priv > maxPrivateBytes) maxPrivateBytes = priv;
                    // Phase 3 diagnostic: when the ProductMemory peak moves, record what was live.
                    long peakNow = world.ProductMemory.PeakBytes;
                    if (peakNow > lastPeak)
                    {
                        lastPeak = peakNow;
                        log("PEAK t=" + BenchD(clock.Elapsed.TotalSeconds) + " peak=" + peakNow + " status=" + BenchOneLine((string)statusField.GetValue(window)) +
                            " live:\n" + world.ProductMemory.DescribeLiveSet());
                    }
                    if (poll % 50 == 0)
                        log("BUILD running elapsedS=" + BenchD(clock.Elapsed.TotalSeconds) + " status=" + BenchOneLine((string)statusField.GetValue(window)) +
                            " mem=" + BenchMem(world.ProductMemory) + " processWorkingSet=" + ws + " processPrivate=" + priv);
                }
                clock.Stop();
                bool finished = !(bool)buildingField.GetValue(window);
                string status = (string)statusField.GetValue(window);
                log("BUILD done=" + finished + " wallMs=" + BenchD(clock.Elapsed.TotalMilliseconds) + " status=" + BenchOneLine(status));
                log("MEM after=" + BenchMem(world.ProductMemory));
                long managedForced = GC.GetTotalMemory(true);
                long managedLoh = GC.GetTotalMemory(false);
                log("HEAP afterBuild managedForced=" + managedForced + " managedNoCollect=" + managedLoh +
                    " monoUsed=" + UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() +
                    " monoHeap=" + UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() +
                    " unityAllocated=" + UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() +
                    " unityReserved=" + UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong());
                log("PROCESS observedMax workingSet=" + maxWorkingSet + " privateBytes=" + maxPrivateBytes);
                WorldFirstProcessLine("after", log);
                log("NATIVE after status=" + ThermalErosionNative.Status + " acceptedPasses=" + ThermalErosionNative.AcceptedPasses +
                    " passesThisBuild=" + (ThermalErosionNative.AcceptedPasses - nativeBefore));
                if (!finished || status == null || !status.StartsWith("Done", StringComparison.Ordinal)) ok = false;

                object runValue = runField.GetValue(window);
                if (runValue is GenerationRunId runId)
                {
                    UCGenerationMetrics metrics = world.GenerationScheduler.Metrics;
                    BenchLogNodeMetrics(terrain, runId, metrics, log, runLabel);
                    BenchLogRunReport(runId, metrics, log, runLabel);
                }
                else
                {
                    log("NODES " + runLabel + " graph=missing run field (run=" + (runValue != null ? runValue.ToString() : "null") + ")");
                }

                string folder = WorldFirstLatestFolder(projectRoot);
                if (folder != null && !string.Equals(folder, folderBefore, StringComparison.OrdinalIgnoreCase))
                {
                    log("FOLDER " + folder);
                    WorldFirstReport(projectRoot, folder, runTiles, log, ref ok);
                }
                else
                {
                    log("FOLDER none (no new WorldFirst folder was created)");
                    ok = false;
                }

                string sceneDir = Path.Combine(projectRoot, Path.GetDirectoryName(WorldFirstScenePath).Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(sceneDir);
                bool saved = EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), WorldFirstScenePath);
                AssetDatabase.SaveAssets();
                log("SCENE saved=" + saved + " path=" + WorldFirstScenePath);
                if (!saved) ok = false;

                WorldFirstShots(projectRoot, "build", log);
            }
            catch (Exception error)
            {
                ok = false;
                log("EXCEPTION " + error);
                Debug.LogException(error);
            }
            finally
            {
                Application.logMessageReceived -= worldFirstLog;
                if (window != null) UnityEngine.Object.DestroyImmediate(window);
                if (fixtureRoot != null) UnityEngine.Object.DestroyImmediate(fixtureRoot);
                foreach (Graph g in graphs) if (g != null) UnityEngine.Object.DestroyImmediate(g);
                try { File.WriteAllText(dataPath, buffer.ToString()); } catch (Exception e) { Console.WriteLine("UC_WORLDFIRST_BENCH data write failed: " + e.Message); }
                Console.WriteLine("UC_WORLDFIRST_BENCH RESULT ok=" + ok);
                EditorApplication.Exit(ok ? 0 : 1);
            }
        }

        // ------------------------------------------------------------------
        //  Batch entry 2: reopen the saved scene in a fresh Unity start
        // ------------------------------------------------------------------

        public static async void RunWorldFirstReopenBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("World First bench requires isolated batch mode.");
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string dataPath = Path.Combine(projectRoot, "Logs", "UC_WORLDFIRST_REOPEN_" + stamp + "_DATA.txt");
            var buffer = new StringBuilder();
            Action<string> log = s =>
            {
                string line = s ?? string.Empty;
                Console.WriteLine("UC_WORLDFIRST_REOPEN " + line);
                buffer.AppendLine(line);
            };

            bool ok = true;
            try
            {
                log("START unity=" + Application.unityVersion + " project=" + projectRoot + " batch=" + Application.isBatchMode +
                    " gfx=" + SystemInfo.graphicsDeviceType + " data=" + dataPath);
                string sceneFile = Path.Combine(projectRoot, WorldFirstScenePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(sceneFile))
                {
                    log("SCENE missing " + WorldFirstScenePath);
                    ok = false;
                }
                else
                {
                    var scene = EditorSceneManager.OpenScene(WorldFirstScenePath, OpenSceneMode.Single);
                    log("SCENE opened=" + scene.path + " roots=" + scene.rootCount + " dirty=" + scene.isDirty);
                    string folder = WorldFirstLatestFolder(projectRoot);
                    log("FOLDER latest=" + (folder ?? "(none)"));
                    if (folder != null) WorldFirstReport(projectRoot, folder, WorldFirstTilesForRun, log, ref ok);
                    else ok = false;
                    await Task.Delay(250);
                    WorldFirstShots(projectRoot, "reopen", log);
                }
            }
            catch (Exception error)
            {
                ok = false;
                log("EXCEPTION " + error);
                Debug.LogException(error);
            }
            finally
            {
                try { File.WriteAllText(dataPath, buffer.ToString()); } catch (Exception e) { Console.WriteLine("UC_WORLDFIRST_REOPEN data write failed: " + e.Message); }
                Console.WriteLine("UC_WORLDFIRST_REOPEN RESULT ok=" + ok);
                EditorApplication.Exit(ok ? 0 : 1);
            }
        }

        // ------------------------------------------------------------------
        //  Tile / seam / placement report
        // ------------------------------------------------------------------

        private static void WorldFirstSampleProcess(out long workingSet, out long privateBytes)
        {
            using (var proc = System.Diagnostics.Process.GetCurrentProcess())
            {
                proc.Refresh();
                workingSet = proc.WorkingSet64;
                privateBytes = proc.PrivateMemorySize64;
            }
        }

        private static void WorldFirstProcessLine(string label, Action<string> log)
        {
            using (var proc = System.Diagnostics.Process.GetCurrentProcess())
            {
                proc.Refresh();
                log("PROCESS " + label + " workingSet=" + proc.WorkingSet64 + " privateBytes=" + proc.PrivateMemorySize64 +
                    " peakWorkingSet=" + proc.PeakWorkingSet64 + " peakPaged=" + proc.PeakPagedMemorySize64 +
                    " peakVirtual=" + proc.PeakVirtualMemorySize64 + " managedHeap=" + GC.GetTotalMemory(false));
            }
        }

        private static string WorldFirstLatestFolder(string projectRoot)
        {
            string dir = Path.Combine(projectRoot, WorldFirstRootFolder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) return null;
            string best = null;
            string bestName = null;
            foreach (string d in Directory.GetDirectories(dir))
            {
                string name = Path.GetFileName(d);
                if (name.Length != 15 || name[8] != '_') continue;
                if (bestName == null || string.CompareOrdinal(name, bestName) > 0) { best = d; bestName = name; }
            }
            return best;
        }

        private static void WorldFirstReport(string projectRoot, string folder, int n, Action<string> log, ref bool ok)
        {
            string rel = folder.Substring(projectRoot.Length + 1).Replace('\\', '/');
            var data = new TerrainData[n, n];
            var heights = new float[n, n][,];
            for (int tz = 0; tz < n; tz++)
            {
                for (int tx = 0; tx < n; tx++)
                {
                    string path = rel + "/Terrain_" + tx + "_" + tz + ".asset";
                    data[tx, tz] = AssetDatabase.LoadAssetAtPath<TerrainData>(path);
                    if (data[tx, tz] == null)
                    {
                        log("TILE missing " + path);
                        ok = false;
                        continue;
                    }
                    int res = data[tx, tz].heightmapResolution;
                    float[,] h = data[tx, tz].GetHeights(0, 0, res, res);
                    heights[tx, tz] = h;
                    float maxH = data[tx, tz].size.y;
                    float minM = float.MaxValue, maxM = float.MinValue;
                    double sum = 0;
                    long count = 0;
                    for (int z = 0; z < res; z++)
                    {
                        for (int x = 0; x < res; x++)
                        {
                            float m = h[z, x] * maxH;
                            if (m < minM) minM = m;
                            if (m > maxM) maxM = m;
                            sum += m;
                            count++;
                        }
                    }
                    log("TILE " + tx + "," + tz + " res=" + res + " size=" + BenchV(data[tx, tz].size) + " layers=" + data[tx, tz].alphamapLayers +
                        " alphamapRes=" + data[tx, tz].alphamapResolution + " minM=" + BenchD(minM) + " maxM=" + BenchD(maxM) +
                        " meanM=" + BenchD(sum / Math.Max(1, count)) + " hash=" + BenchFingerprint(h));
                }
            }

            // Raw edge comparison: neighbouring tiles must hold identical edge samples.
            for (int tz = 0; tz < n; tz++)
            {
                for (int tx = 0; tx < n; tx++)
                {
                    if (heights[tx, tz] == null) continue;
                    int res = data[tx, tz].heightmapResolution;
                    float maxH = data[tx, tz].size.y;
                    if (tx + 1 < n && heights[tx + 1, tz] != null)
                    {
                        int resB = data[tx + 1, tz].heightmapResolution;
                        if (res != resB)
                        {
                            log("SEAM EW (" + tx + "," + tz + ")|(" + (tx + 1) + "," + tz + ") RES MISMATCH " + res + " vs " + resB);
                            ok = false;
                        }
                        else
                        {
                            float maxDiff = 0f;
                            int nonzero = 0;
                            for (int z = 0; z < res; z++)
                            {
                                float d = Mathf.Abs(heights[tx, tz][z, res - 1] - heights[tx + 1, tz][z, 0]);
                                if (d > maxDiff) maxDiff = d;
                                if (d > 0f) nonzero++;
                            }
                            log("SEAM EW (" + tx + "," + tz + ")|(" + (tx + 1) + "," + tz + ") maxDiffNorm=" + maxDiff.ToString("G9", CultureInfo.InvariantCulture) +
                                " maxDiffM=" + BenchD(maxDiff * maxH) + " nonzero=" + nonzero + " samples=" + res);
                            if (maxDiff != 0f) ok = false;
                        }
                    }
                    if (tz + 1 < n && heights[tx, tz + 1] != null)
                    {
                        int resB = data[tx, tz + 1].heightmapResolution;
                        if (res != resB)
                        {
                            log("SEAM NS (" + tx + "," + tz + ")|(" + tx + "," + (tz + 1) + ") RES MISMATCH " + res + " vs " + resB);
                            ok = false;
                        }
                        else
                        {
                            float maxDiff = 0f;
                            int nonzero = 0;
                            for (int x = 0; x < res; x++)
                            {
                                float d = Mathf.Abs(heights[tx, tz][res - 1, x] - heights[tx, tz + 1][0, x]);
                                if (d > maxDiff) maxDiff = d;
                                if (d > 0f) nonzero++;
                            }
                            log("SEAM NS (" + tx + "," + tz + ")|(" + tx + "," + (tz + 1) + ") maxDiffNorm=" + maxDiff.ToString("G9", CultureInfo.InvariantCulture) +
                                " maxDiffM=" + BenchD(maxDiff * maxH) + " nonzero=" + nonzero + " samples=" + res);
                            if (maxDiff != 0f) ok = false;
                        }
                    }
                }
            }

            // Scene placement: the four terrains must sit edge to edge.
            GameObject rootGo = GameObject.Find("UC World First " + n + "x" + n);
            if (rootGo == null)
            {
                log("ROOT missing in scene");
                ok = false;
                return;
            }
            log("ROOT name=" + rootGo.name + " children=" + rootGo.transform.childCount + " pos=" + BenchV(rootGo.transform.position));
            var pos = new Vector3[n, n];
            var span = new Vector3[n, n];
            var found = new bool[n, n];
            foreach (Transform child in rootGo.transform)
            {
                Terrain t = child.GetComponent<Terrain>();
                if (t == null || t.terrainData == null) { log("ROOT child " + child.name + " has no terrain"); ok = false; continue; }
                string[] parts = child.name.Replace("Tile ", string.Empty).Split(',');
                int tx, tz;
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out tx) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out tz) || tx < 0 || tz < 0 || tx >= n || tz >= n)
                {
                    log("ROOT child unexpected name " + child.name);
                    ok = false;
                    continue;
                }
                found[tx, tz] = true;
                pos[tx, tz] = child.position;
                span[tx, tz] = t.terrainData.size;
                log("ROOT child " + child.name + " pos=" + BenchV(child.position) + " size=" + BenchV(t.terrainData.size) +
                    " material=" + (t.materialTemplate != null ? t.materialTemplate.name + (AssetDatabase.Contains(t.materialTemplate) ? "(asset)" : "(runtime)") : "null") +
                    " groupingID=" + t.groupingID + " autoConnect=" + t.allowAutoConnect +
                    " neighbors L=" + (t.leftNeighbor != null) + " R=" + (t.rightNeighbor != null) + " B=" + (t.bottomNeighbor != null) + " T=" + (t.topNeighbor != null));
            }
            for (int tz = 0; tz < n; tz++)
            {
                for (int tx = 0; tx < n; tx++)
                {
                    if (!found[tx, tz]) { log("ROOT tile " + tx + "," + tz + " missing"); ok = false; continue; }
                    if (tx + 1 < n && found[tx + 1, tz])
                    {
                        float gap = pos[tx + 1, tz].x - (pos[tx, tz].x + span[tx, tz].x);
                        log("ADJ EW (" + tx + "," + tz + ")|(" + (tx + 1) + "," + tz + ") xGapM=" + BenchD(gap) + " zDeltaM=" + BenchD(pos[tx + 1, tz].z - pos[tx, tz].z));
                        if (Mathf.Abs(gap) > 0.001f || Mathf.Abs(pos[tx + 1, tz].z - pos[tx, tz].z) > 0.001f) ok = false;
                    }
                    if (tz + 1 < n && found[tx, tz + 1])
                    {
                        float gap = pos[tx, tz + 1].z - (pos[tx, tz].z + span[tx, tz].z);
                        log("ADJ NS (" + tx + "," + tz + ")|(" + tx + "," + (tz + 1) + ") zGapM=" + BenchD(gap) + " xDeltaM=" + BenchD(pos[tx, tz + 1].x - pos[tx, tz].x));
                        if (Mathf.Abs(gap) > 0.001f || Mathf.Abs(pos[tx, tz + 1].x - pos[tx, tz].x) > 0.001f) ok = false;
                    }
                }
            }
        }

        // ------------------------------------------------------------------
        //  Screenshots (needs a graphics device: run batch without -nographics)
        // ------------------------------------------------------------------

        private static bool WorldFirstRender(Camera cam, RenderTexture rt)
        {
            try
            {
                var request = new RenderPipeline.StandardRequest();
                request.destination = rt;
                RenderPipeline.SubmitRenderRequest(cam, request);
                return true;
            }
            catch (Exception error)
            {
                Debug.LogWarning("[UC World First] SubmitRenderRequest failed: " + error.Message);
            }
            try
            {
                cam.targetTexture = rt;
                cam.Render();
                cam.targetTexture = null;
                return true;
            }
            catch (Exception error)
            {
                Debug.LogWarning("[UC World First] Camera.Render failed: " + error.Message);
                return false;
            }
        }

        private static void WorldFirstShots(string projectRoot, string tag, Action<string> log)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                log("SHOTS skipped gfx=Null (no graphics device in this batch run)");
                return;
            }
            if (Environment.GetEnvironmentVariable("UC_WORLDFIRST_SHOTS") == "0")
            {
                log("SHOTS skipped UC_WORLDFIRST_SHOTS=0 (shots are a separate -Step shots run)");
                return;
            }
            int shotTiles = WorldFirstTilesForRun;
            GameObject rootGo = GameObject.Find("UC World First " + shotTiles + "x" + shotTiles);
            if (rootGo == null) { log("SHOTS skipped: root not found"); return; }
            Terrain[] terrains = rootGo.GetComponentsInChildren<Terrain>();
            if (terrains.Length == 0) { log("SHOTS skipped: no terrains"); return; }

            Material mat = null;
            string[] shaderNames = { "UniverseCreator/TerrainLit", "Universal Render Pipeline/Terrain/Lit", "Nature/Terrain/Standard" };
            foreach (string sn in shaderNames)
            {
                Shader sh = Shader.Find(sn);
                if (sh != null) { mat = new Material(sh); mat.name = "WorldFirstShotTerrain"; break; }
            }
            log("SHOTS gfx=" + SystemInfo.graphicsDeviceType + " shader=" + (mat != null ? mat.shader.name : "none") + " terrains=" + terrains.Length);
            foreach (Terrain t in terrains)
            {
                t.drawInstanced = false;
                if (mat != null) t.materialTemplate = mat;
            }

            var lightGo = new GameObject("WorldFirstShotLight") { hideFlags = HideFlags.HideAndDontSave };
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = new Color(1f, 0.96f, 0.9f);
            light.intensity = 1.35f;
            light.shadows = LightShadows.None;
            lightGo.transform.rotation = Quaternion.Euler(48f, -35f, 0f);
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.62f, 0.72f, 0.86f);
            RenderSettings.ambientEquatorColor = new Color(0.48f, 0.47f, 0.44f);
            RenderSettings.ambientGroundColor = new Color(0.22f, 0.2f, 0.18f);
            RenderSettings.fog = false;
            RenderSettings.skybox = null;

            var camGo = new GameObject("WorldFirstShotCamera") { hideFlags = HideFlags.HideAndDontSave };
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.56f, 0.69f, 0.86f);
            cam.nearClipPlane = 2f;
            cam.farClipPlane = 40000f;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.depth = 100;
            cam.aspect = 16f / 9f;

            // A 10x10 block is 40 km wide; the 2x2 shot framing only covers a 4 km block.
            if (terrains.Length > 9)
            {
                log("SHOTS skipped: " + terrains.Length + " terrains (2x2 framing only); reopen with UC_WORLDFIRST_TILES=2 and -Step shots");
                UnityEngine.Object.DestroyImmediate(lightGo);
                if (mat != null) UnityEngine.Object.DestroyImmediate(mat);
                return;
            }

            int w = 1600, h = 900;
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
            rt.antiAliasing = 1;
            rt.Create();
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);

            // The four tiles meet at world (0,0) for the centred 2x2 block; take the ground height there.
            float groundY = 0f;
            Terrain cornerTile = null;
            foreach (Terrain t in terrains)
            {
                if (Mathf.Abs(t.transform.position.x) < 1f && Mathf.Abs(t.transform.position.z) < 1f) cornerTile = t;
            }
            if (cornerTile != null) groundY = cornerTile.SampleHeight(new Vector3(0f, 0f, 0f));
            log("SHOTS cornerGroundY=" + BenchD(groundY));

            Action<string, Vector3, Vector3, float> shot = (name, pos, lookAt, fov) =>
            {
                cam.transform.position = pos;
                cam.transform.rotation = Quaternion.LookRotation((lookAt - pos).normalized, Vector3.up);
                cam.fieldOfView = fov;
                bool rendered = WorldFirstRender(cam, rt);
                string file = Path.Combine(projectRoot, "Logs", "worldfirst_" + tag + "_" + name + ".png");
                if (rendered)
                {
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                    tex.Apply();
                    RenderTexture.active = null;
                    File.WriteAllBytes(file, tex.EncodeToPNG());
                }
                log("SHOT " + name + " rendered=" + rendered + " file=" + file + " pos=" + BenchV(pos) + " lookAt=" + BenchV(lookAt) + " fov=" + BenchD(fov));
            };

            shot("top", new Vector3(0f, groundY + 6800f, 0f), new Vector3(0f, groundY, 0f), 38f);
            shot("tilt", new Vector3(-2600f, groundY + 2300f, -3400f), new Vector3(0f, groundY + 300f, 0f), 45f);
            shot("corner", new Vector3(-420f, groundY + 260f, -420f), new Vector3(0f, groundY, 0f), 55f);
            shot("edge", new Vector3(0f, groundY + 180f, -700f), new Vector3(0f, groundY, 0f), 55f);

            UnityEngine.Object.DestroyImmediate(camGo);
            UnityEngine.Object.DestroyImmediate(lightGo);
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
            UnityEngine.Object.DestroyImmediate(tex);
            if (mat != null) UnityEngine.Object.DestroyImmediate(mat);
        }
    }
}
