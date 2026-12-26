using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.TerrainSystem;
using Debug = UnityEngine.Debug;

namespace UniverseCreator.Editor.Windows
{
    /// <summary>
    /// Builds the chosen area as ONE height grid, then cuts it into saved Unity terrains.
    /// Neighbouring tiles copy the same edge samples, so there is nothing to stitch.
    /// The normal Generate button and its chunks are not changed.
    /// </summary>
    internal sealed class UCWorldFirstBuilderWindow : EditorWindow
    {
        private static readonly int[] TileSampleChoices = { 129, 257, 513 };
        private static readonly string[] TileSampleLabels = { "129", "257", "513" };

        private UniverseCreatorObject world;
        private int tiles = 2;
        private int tileSamples = 513;
        private bool building;
        private GenerationRunId run;
        private string status = "Start with 2 tiles per side.";

        [MenuItem("Window/Universe Creator/Build World First")]
        private static void Open() => GetWindow<UCWorldFirstBuilderWindow>("World First");

        private void OnGUI()
        {
            if (world == null) world = FindAnyObjectByType<UniverseCreatorObject>();
            world = (UniverseCreatorObject)EditorGUILayout.ObjectField("World", world, typeof(UniverseCreatorObject), true);
            tiles = Mathf.Clamp(EditorGUILayout.IntField("Tiles per side", tiles), 1, 32);
            tileSamples = EditorGUILayout.IntPopup("Samples per tile", tileSamples,
                TileSampleLabels, TileSampleChoices);

            int samples = tiles * (tileSamples - 1) + 1;
            // A rough allowance for every node's field. The real limit is Product Memory Budget.
            long estimateMiB = (long)samples * samples * 300 / (1024 * 1024);
            EditorGUILayout.HelpBox("One grid of " + samples + " x " + samples + ". Very rough memory need: " +
                estimateMiB + " MiB.\nOcean and lake surfaces, trees and grass are not created here.",
                MessageType.Info);

            using (new EditorGUI.DisabledScope(building || world == null || world.graph == null))
                if (GUILayout.Button("Build World")) Build();
            if (building && GUILayout.Button("Cancel")) world.GenerationScheduler.Cancel(run);
            EditorGUILayout.HelpBox(status, MessageType.None);
        }

        private async void Build()
        {
            building = true;
            TileData tile = null;
            GenerationSnapshot snapshot = null;
            WorldDrainageCache drainage = null;
            try
            {
                status = "Preparing...";
                var bindings = world.GetComponent<UCWorldGraphBindings>();
                if (bindings != null && UCWorldGraphBindings.RequiresTerrainClimate(world.graph) &&
                    !await bindings.PrepareTerrainClimateAsync())
                    throw new InvalidOperationException("Climate preparation failed: " + bindings.LightingStatus);

                snapshot = GenerationSnapshot.Capture(world.graph, world, requireOutput: true);
                GenerationSettings settings = snapshot.Settings;
                float chunk = snapshot.ChunkSizeMetres;
                int acrossWorld = Mathf.Max(1, Mathf.RoundToInt(settings.worldSize.x / chunk));
                int n = Mathf.Min(tiles, acrossWorld);
                int samples = n * (tileSamples - 1) + 1;
                int first = (acrossWorld - n) / 2; // The area is centred in the world.
                Vector3 origin = settings.terrainSamplingAnchor + new Vector3(first * chunk, 0f, first * chunk);
                var size = new Vector3(n * chunk, settings.maxHeightMeters, n * chunk);

                run = world.GenerationScheduler.BeginRun();
                StopToken stop = world.GenerationScheduler.CreateStopToken(run);
                drainage = new WorldDrainageCache(stop, world.ProductMemory);

                tile = new TileData(new Coord(first, first),
                    new CoordRect(new Coord(0, 0), new Coord(samples, samples)),
                    origin, size, settings.maxHeightMeters);
                tile.AttachMemory(world.ProductMemory);
                tile.AssignRun(run);
                tile.RetainGenerationInputs(snapshot);
                tile.SetFullWorld(settings.worldPos, settings.worldSize);
                tile.drainageCache = drainage;
                tile.metrics = world.GenerationScheduler.Metrics.Capture(run, snapshot.Graph, settings, samples);

                WorldFirstContext.Spacing = size.x / (samples - 1);
                WorldFirstContext.ChunkSamples = snapshot.ChunkResolution;

                status = "Building one " + samples + " x " + samples + " grid. This can take minutes.";
                Repaint();
                var clock = Stopwatch.StartNew();
                Graph graph = snapshot.Graph;
                TileData job = tile;

                // A tiny tile first. It shows how wide a border each node needs, so the big tile
                // computes each node once instead of once per border width.
                // UC_WORLDFIRST_SKIP_PROBE=1 skips it for testing; margins are then learned from
                // the big tile itself (slower, still correct).
                // UC-T03-10 (Phase 4.2): margins learned by a previous build for the same graph and
                // spacing are saved in EditorPrefs and reused, so a repeat build skips the probe.
                double probeSeconds = 0;
                double warmupSeconds = 0;
                bool probeSkipped = false;
                int spacingKey = Mathf.RoundToInt(WorldFirstContext.Spacing * 1000f);
                string marginKey = MarginPrefsKey(graph, spacingKey);
                var cachedMargins = new Dictionary<string, int>();
                bool skipProbeEnv = Environment.GetEnvironmentVariable("UC_WORLDFIRST_SKIP_PROBE") == "1";
                bool skipProbeCache = Environment.GetEnvironmentVariable("UC_WORLDFIRST_SKIP_MARGIN_CACHE") != "1";
                if (!skipProbeEnv && skipProbeCache && TryLoadMargins(marginKey, cachedMargins))
                {
                    TileWindows.ProductCache.SeedKnownMargins(run, spacingKey, cachedMargins);
                    probeSkipped = true;
                    Debug.Log("[UC World First] PROBE skipped: " + cachedMargins.Count + " cached margins for " + marginKey);
                }
                // UC-T03-10 (Phase 4.2): the whole-world drainage solves (Hydrology, Lake Fill, Lake Basin,
                // River Network, River Fill, sea floor guard) are keyed by run and graph, not by the tile
                // that asks for them, so they only have to run once per build. On a repeat build the probe
                // is skipped, and without this pass the big tile would run those solves itself: their coarse
                // whole-world windows (19.5 / 39.1 / 78.4 m) would then sit in the tile's own window cache
                // beside the fine 3.9 m chain, raising the tile phase from ~65 s / 511 MB to ~111 s / 606 MB
                // (v11n). A tiny 33 x 33 warm-up with margins cleared fills the shared drainage cache first,
                // so the big tile finds every solve ready (drainageSolves = 0), exactly as after the cold probe.
                if (probeSkipped)
                {
                    status = "Preparing water drainage...";
                    Repaint();
                    double warmupStart = clock.Elapsed.TotalSeconds;
                    TileWindows.ProductCache.SeedKnownMargins(run, spacingKey, null);
                    const int warmupSamples = 33;
                    float warmupMetres = WorldFirstContext.Spacing * (warmupSamples - 1);
                    var warmup = new TileData(new Coord(first, first),
                        new CoordRect(new Coord(0, 0), new Coord(warmupSamples, warmupSamples)),
                        origin, new Vector3(warmupMetres, size.y, warmupMetres), settings.maxHeightMeters);
                    warmup.AttachMemory(world.ProductMemory);
                    warmup.AssignRun(run);
                    warmup.RetainGenerationInputs(snapshot);
                    warmup.SetFullWorld(settings.worldPos, settings.worldSize);
                    warmup.drainageCache = drainage;
                    try
                    {
                        await world.GenerationScheduler.RunWorkerAsync(run, 1, stop,
                            () => new GraphEvaluator(graph).Evaluate(warmup, stop));
                    }
                    finally
                    {
                        warmup.ReleaseGenerationInputs();
                        warmup.ReleaseProductMemory();
                    }
                    if (stop.StopRequested) { status = "Cancelled."; return; }
                    warmupSeconds = clock.Elapsed.TotalSeconds - warmupStart;
                    TileWindows.ProductCache.SeedKnownMargins(run, spacingKey, cachedMargins);
                    Debug.Log("[UC World First] DRAINAGE warm-up done in " + warmupSeconds.ToString("F1") + " s (probe skipped)");
                }
                if (!skipProbeEnv && !probeSkipped)
                {
                status = "Measuring borders...";
                Repaint();
                const int probeSamples = 65;
                float probeMetres = WorldFirstContext.Spacing * (probeSamples - 1);
                var probe = new TileData(new Coord(first, first),
                    new CoordRect(new Coord(0, 0), new Coord(probeSamples, probeSamples)),
                    origin, new Vector3(probeMetres, size.y, probeMetres), settings.maxHeightMeters);
                probe.AttachMemory(world.ProductMemory);
                probe.AssignRun(run);
                probe.RetainGenerationInputs(snapshot);
                probe.SetFullWorld(settings.worldPos, settings.worldSize);
                probe.drainageCache = drainage;
                // UC-T03-10 (Phase 4.1): per-node timings of the probe run, separate from the tile metrics.
                var probeMetrics = new UCGenerationMetrics { Enabled = true, Scenario = "WorldFirst probe" };
                probe.metrics = probeMetrics.Capture(run, graph, settings, probeSamples);
                try
                {
                    await world.GenerationScheduler.RunWorkerAsync(run, 1, stop,
                        () => new GraphEvaluator(graph).Evaluate(probe, stop));
                }
                finally
                {
                    probe.ReleaseGenerationInputs();
                    probe.ReleaseProductMemory();
                }
                probeSeconds = clock.Elapsed.TotalSeconds;
                if (stop.StopRequested) { status = "Cancelled."; return; }
                LogProbeNodeMetrics(graph, run, probeMetrics, probeSeconds);
                // UC-T03-10 (Phase 4.2): save the margins learned by the probe itself for the next build.
                // The probe publishes exactly the margins the big tile used on the cold path; saving the
                // tile's own margins instead would seed per-node halo widths that expand the root tile
                // by different amounts and recompute the upstream chain several times.
                if (!skipProbeEnv && skipProbeCache)
                {
                    var probeLearned = new Dictionary<string, int>();
                    TileWindows.ProductCache.ExportKnownMargins(run, spacingKey, probeLearned);
                    if (probeLearned.Count > 0) SaveMargins(marginKey, probeLearned);
                    Debug.Log("[UC World First] MARGINS learned=" + probeLearned.Count + " key=" + marginKey + " source=probe probeS=" + probeSeconds.ToString("F1"));
                }
                }
                // Phase 3.1: heap right after the probe/tile evaluation and before saving.
                long heapAfterProbe = GC.GetTotalMemory(false);
                long heapAfterProbeForced = GC.GetTotalMemory(true);
                Debug.Log("[UC World First] HEAP afterEvaluate managedNoCollect=" + heapAfterProbe + " managedForced=" + heapAfterProbeForced +
                    " monoUsed=" + UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() + " monoHeap=" + UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() +
                    " productMemory=" + (world.ProductMemory != null ? (world.ProductMemory.ManagedBytes + world.ProductMemory.NativeBytes).ToString() : "n/a") +
                    " peak=" + (world.ProductMemory != null ? world.ProductMemory.PeakBytes.ToString() : "n/a"));

                status = "Building one " + samples + " x " + samples + " grid. This can take minutes.";
                Repaint();
                double tileStartSeconds = clock.Elapsed.TotalSeconds;
                await world.GenerationScheduler.RunWorkerAsync(run, 1, stop,
                    () => new GraphEvaluator(graph).Evaluate(job, stop));
                if (stop.StopRequested) { status = "Cancelled."; return; }
                if (tile.outputs.heightmap == null)
                    throw new InvalidOperationException("The graph produced no height map. See the Console.");
                double tileEvalSeconds = clock.Elapsed.TotalSeconds - tileStartSeconds;
                double evaluateSeconds = clock.Elapsed.TotalSeconds;
                double tileSeconds = evaluateSeconds - probeSeconds - warmupSeconds;

                // Phase 3.1: heap before SaveTiles (terrain assets are still held by the output bag).
                long heapBeforeSave = GC.GetTotalMemory(false);
                Debug.Log("[UC World First] HEAP beforeSave managedNoCollect=" + heapBeforeSave + " tileEvalS=" + tileEvalSeconds.ToString("F1"));

                string folder = SaveTiles(tile, n, chunk, origin, settings.maxHeightMeters);

                // Phase 3.3: drop the saved outputs and the snapshot lease before releasing the rest.
                long heapAfterSave = GC.GetTotalMemory(false);
                if (tile != null)
                {
                    tile.outputs.heightmap = null;
                    tile.outputs.splatmap = null;
                    tile.outputs.splatLayerTextures = null;
                }
                snapshot?.Release();
                snapshot = null;

                // Phase 4.3: probe and tile seconds are reported separately.
                status = "Done: " + n * n + " tiles. Graph " + evaluateSeconds.ToString("F1") + " s (probe " +
                         probeSeconds.ToString("F1") + " s" + (probeSkipped ? " skipped" : "") +
                         (warmupSeconds > 0 ? ", drainage " + warmupSeconds.ToString("F1") + " s" : "") +
                         ", tile " + tileSeconds.ToString("F1") +
                         " s), total " + clock.Elapsed.TotalSeconds.ToString("F1") + " s. Saved in " + folder +
                         ". Hide the old chunk terrains to compare.";
                Debug.Log("[UC World First] " + status);
                Debug.Log("[UC World First] TIMING probeMs=" + (probeSeconds * 1000.0).ToString("F1") + " warmUpMs=" + (warmupSeconds * 1000.0).ToString("F1") +
                    " tileMs=" + (tileSeconds * 1000.0).ToString("F1") +
                    " saveMs=" + ((clock.Elapsed.TotalSeconds - evaluateSeconds) * 1000.0).ToString("F1") + " probeSkipped=" + probeSkipped +
                    " tileEvalMs=" + (tileEvalSeconds * 1000.0).ToString("F1") + " heapAfterSave=" + heapAfterSave);
            }
            catch (Exception error)
            {
                status = "Failed: " + error.Message;
                Debug.LogException(error);
            }
            finally
            {
                WorldFirstContext.Spacing = 0f;
                if (tile != null) { tile.ReleaseProductMemory(); tile = null; }
                drainage?.Dispose(); drainage = null;
                snapshot?.Release(); snapshot = null;
                // Phase 3.1: heap after the tile, drainage cache and snapshot have been released.
                long heapAfterRelease = GC.GetTotalMemory(false);
                long heapAfterReleaseForced = GC.GetTotalMemory(true);
                Debug.Log("[UC World First] HEAP afterRelease managedNoCollect=" + heapAfterRelease + " managedForced=" + heapAfterReleaseForced +
                    " monoUsed=" + UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() + " monoHeap=" + UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() +
                    " unityAllocated=" + UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() +
                    " unityReserved=" + UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong());
                building = false;
                Repaint();
            }
        }

        // UC-T03-10 (Phase 4.2): EditorPrefs margin cache, keyed by graph content hash + spacing.
        private static string MarginPrefsKey(Graph graph, int spacingKey)
        {
            ulong hash = 14695981039346656037UL;
            foreach (Generator node in graph.nodes)
                if (node != null) hash = unchecked((hash ^ node.contentHash) * 1099511628211UL);
            return "UC.WorldFirst.Margins." + hash.ToString("X16") + "." + spacingKey.ToString();
        }

        private static bool TryLoadMargins(string key, Dictionary<string, int> into)
        {
            into.Clear();
            if (!EditorPrefs.HasKey(key)) return false;
            string raw = EditorPrefs.GetString(key, string.Empty);
            if (string.IsNullOrEmpty(raw)) return false;
            string[] parts = raw.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int colon = part.LastIndexOf(':');
                if (colon <= 0 || colon >= part.Length - 1) continue;
                if (!int.TryParse(part.Substring(colon + 1), out int value) || value < 0) continue;
                into[part.Substring(0, colon)] = value;
            }
            return into.Count > 0;
        }

        private static void SaveMargins(string key, Dictionary<string, int> margins)
        {
            var parts = new List<string>(margins.Count);
            foreach (var pair in margins) parts.Add(pair.Key + ":" + pair.Value);
            EditorPrefs.SetString(key, string.Join(";", parts));
        }

        // UC-T03-10 (Phase 4.1): log the probe's per-node timings so probe cost is attributable.
        private static void LogProbeNodeMetrics(Graph graph, GenerationRunId run, UCGenerationMetrics metrics, double probeSeconds)
        {
            if (metrics == null) return;
            var rows = new List<KeyValuePair<double, string>>();
            long computes = 0, localHits = 0, retainedHits = 0;
            double totalExclusive = 0;
            foreach (Generator node in graph.nodes)
            {
                if (node == null || string.IsNullOrEmpty(node.id)) continue;
                if (!metrics.TryGetNode(run, node.id, out UCGenerationMetrics.NodeTiming timing)) continue;
                if (timing.computes == 0 && timing.localHits == 0 && timing.retainedHits == 0) continue;
                computes += timing.computes;
                localHits += timing.localHits;
                retainedHits += timing.retainedHits;
                totalExclusive += timing.exclusiveMilliseconds;
                string line = "[UC World First] PROBE node id=" + node.id + " name=" + node.NodeName + " type=" + node.GetType().Name +
                    " computes=" + timing.computes + " localHits=" + timing.localHits + " retainedHits=" + timing.retainedHits +
                    " inclusiveMs=" + timing.inclusiveMilliseconds.ToString("F1") + " exclusiveMs=" + timing.exclusiveMilliseconds.ToString("F1");
                rows.Add(new KeyValuePair<double, string>(-timing.inclusiveMilliseconds, line));
            }
            rows.Sort((a, b) => a.Key.CompareTo(b.Key));
            for (int i = 0; i < rows.Count; i++) Debug.Log(rows[i].Value);
            Debug.Log("[UC World First] PROBE TOTAL nodes=" + rows.Count + " computes=" + computes + " localHits=" + localHits +
                " retainedHits=" + retainedHits + " exclusiveMs=" + totalExclusive.ToString("F1") +
                " probeWallMs=" + (probeSeconds * 1000.0).ToString("F1"));
        }

        private string SaveTiles(TileData tile, int n, float chunk, Vector3 origin, float maxHeight)
        {
            float[,] heights = tile.outputs.heightmap;
            float[,,] splat = tile.outputs.splatmap;
            List<SplatLayerTexture> described = tile.outputs.splatLayerTextures;

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string folder = "Assets/UniverseCreatorGenerated/WorldFirst/" + stamp;
            // Register the folder through the AssetDatabase instead of a full Refresh: a refresh here
            // re-imports the whole project while the 2561 x 2561 grid is still in memory.
            if (AssetDatabase.IsValidFolder("Assets/UniverseCreatorGenerated/WorldFirst"))
                AssetDatabase.CreateFolder("Assets/UniverseCreatorGenerated/WorldFirst", stamp);
            else
            {
                System.IO.Directory.CreateDirectory(folder);
                AssetDatabase.Refresh();
            }

            var root = new GameObject("UC World First " + n + "x" + n);
            Undo.RegisterCreatedObjectUndo(root, "Build World First");
            root.AddComponent<UCTerrainNeighborLink>();
            var terrains = new Terrain[n, n];
            int step = tileSamples - 1;

            for (int tz = 0; tz < n; tz++)
                for (int tx = 0; tx < n; tx++)
                {
                    EditorUtility.DisplayProgressBar("World First", "Saving tiles", (tz * n + tx) / (float)(n * n));
                    var data = new TerrainData();
                    data.heightmapResolution = tileSamples;
                    data.size = new Vector3(chunk, maxHeight, chunk);
                    var part = new float[tileSamples, tileSamples];
                    for (int z = 0; z < tileSamples; z++)
                        for (int x = 0; x < tileSamples; x++)
                            part[z, x] = heights[tz * step + z, tx * step + x];
                    data.SetHeights(0, 0, part);

                    AssetDatabase.CreateAsset(data, folder + "/Terrain_" + tx + "_" + tz + ".asset");
                    if (splat != null) Paint(data, splat, described, tx * step, tz * step);
                    EditorUtility.SetDirty(data);

                    GameObject go = Terrain.CreateTerrainGameObject(data);
                    go.name = "Tile " + tx + "," + tz;
                    go.transform.SetParent(root.transform);
                    go.transform.position = new Vector3(origin.x + tx * chunk, origin.y, origin.z + tz * chunk);
                    terrains[tx, tz] = go.GetComponent<Terrain>();
                    terrains[tx, tz].materialTemplate = TerrainBuilder.SavedTileMaterial(world);
                    // Saved with the scene, unlike SetNeighbors, so tiles reconnect after reopening.
                    terrains[tx, tz].groupingID = root.name.GetHashCode() & 0x7fffffff;
                    terrains[tx, tz].allowAutoConnect = true;
                }

            for (int tz = 0; tz < n; tz++)
                for (int tx = 0; tx < n; tx++)
                    terrains[tx, tz].SetNeighbors(tx > 0 ? terrains[tx - 1, tz] : null,
                        tz < n - 1 ? terrains[tx, tz + 1] : null,
                        tx < n - 1 ? terrains[tx + 1, tz] : null,
                        tz > 0 ? terrains[tx, tz - 1] : null);

            EditorUtility.ClearProgressBar();
            AssetDatabase.SaveAssets();
            EditorSceneManager.MarkSceneDirty(root.scene);
            return folder;
        }

        private void Paint(TerrainData data, float[,,] splat, List<SplatLayerTexture> described, int startX, int startZ)
        {
            int size = tileSamples - 1;
            data.alphamapResolution = size;
            TerrainBuilder.RestoreLayers(data, world, described, splat.GetLength(2));
            int layers = data.alphamapLayers;
            if (layers == 0) return;
            var part = new float[data.alphamapHeight, data.alphamapWidth, layers];
            for (int z = 0; z < data.alphamapHeight; z++)
                for (int x = 0; x < data.alphamapWidth; x++)
                    for (int layer = 0; layer < Mathf.Min(layers, splat.GetLength(2)); layer++)
                        part[z, x, layer] = splat[startZ + Mathf.Min(z, size), startX + Mathf.Min(x, size), layer];
            data.SetAlphamaps(0, 0, part);
        }
    }
}
