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
                double probeSeconds = 0;
                if (Environment.GetEnvironmentVariable("UC_WORLDFIRST_SKIP_PROBE") != "1")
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
                }

                status = "Building one " + samples + " x " + samples + " grid. This can take minutes.";
                Repaint();
                await world.GenerationScheduler.RunWorkerAsync(run, 1, stop,
                    () => new GraphEvaluator(graph).Evaluate(job, stop));
                if (stop.StopRequested) { status = "Cancelled."; return; }
                if (tile.outputs.heightmap == null)
                    throw new InvalidOperationException("The graph produced no height map. See the Console.");
                double evaluateSeconds = clock.Elapsed.TotalSeconds;
                double tileSeconds = evaluateSeconds - probeSeconds;

                string folder = SaveTiles(tile, n, chunk, origin, settings.maxHeightMeters);
                status = "Done: " + n * n + " tiles. Graph " + evaluateSeconds.ToString("F1") + " s (probe " +
                         probeSeconds.ToString("F1") + " s, tile " + tileSeconds.ToString("F1") + " s), total " +
                         clock.Elapsed.TotalSeconds.ToString("F1") + " s. Saved in " + folder +
                         ". Hide the old chunk terrains to compare.";
                Debug.Log("[UC World First] " + status);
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
                building = false;
                Repaint();
            }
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
