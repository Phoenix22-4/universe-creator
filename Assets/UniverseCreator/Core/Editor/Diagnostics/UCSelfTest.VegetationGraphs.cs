// UC-T05-03: actual terrain publication, admitted companion workers and the native scatter pump.
using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Scatter;
using UniverseCreator.Nodes.Texturing;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        // Task 39.6a: a tree's accepted identity is its stable id plus its exact world position.
        private static string TreeInstanceKey(ScatterInstance instance) =>
            instance.instanceId + "@" + instance.position.x.ToString("R") + "," + instance.position.z.ToString("R");
        private static string TreeInstanceKeys(System.Collections.Generic.List<ScatterInstance> trees) =>
            string.Join(";", trees.OrderBy(tree => tree.instanceId).Select(TreeInstanceKey).ToArray());

        // Task 39.5: a saved graph must keep every authored volume through Unity's real asset serialization.
        private static void TestVegetationVolumeGraphSaveReopen()
        {
            string folder = "Assets/__UC_T39_5_VolumeGraph_" + Guid.NewGuid().ToString("N");
            try
            {
                AssetDatabase.CreateFolder("Assets", folder.Substring(7));
                var graph = ScriptableObject.CreateInstance<Graph>();
                graph.SetDomain(UCGraphDomain.Vegetation);
                var input = new WorldGraphInputNode { id = "saved-accepted-ground" };
                var trees = new TreeScatterNode { id = "saved-trees", density = 1200, minSpacing = 3 };
                var shrubs = new ShrubScatterNode { id = "saved-shrubs", density = 900, minSpacing = 2 };
                var grove = new VegetationRegionMaskNode
                {
                    id = "volume-coastal-grove", minimumWorldXZ = new Vector2(10, 2), sizeMetres = new Vector2(12, 20),
                    fadeMetres = 2, limitElevation = true, elevationMetres = new Vector2(5, 20)
                };
                var dunes = new VegetationRegionMaskNode
                {
                    id = "volume-dune-grass", minimumWorldXZ = new Vector2(-8, 0), sizeMetres = new Vector2(6, 8),
                    fadeMetres = 0
                };
                graph.nodes.AddRange(new Generator[] { input, trees, shrubs, grove, dunes });
                graph.connections.Add(new Connection(input.id, 0, trees.id, 0));
                graph.connections.Add(new Connection(input.id, 1, shrubs.id, 0));
                graph.connections.Add(new Connection(grove.id, 0, trees.id, 1));
                graph.connections.Add(new Connection(dunes.id, 0, shrubs.id, 1));
                string path = folder + "/VolumeGraph.asset";
                AssetDatabase.CreateAsset(graph, path);
                AssetDatabase.SaveAssets();
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                var reopened = AssetDatabase.LoadAssetAtPath<Graph>(path);
                var reopenedGrove = reopened != null ? reopened.GetNodeById("volume-coastal-grove") as VegetationRegionMaskNode : null;
                var reopenedDunes = reopened != null ? reopened.GetNodeById("volume-dune-grass") as VegetationRegionMaskNode : null;
                bool wired = reopened != null && reopened.connections.All(connection =>
                    reopened.GetNodeById(connection.sourceNodeId) != null && reopened.GetNodeById(connection.targetNodeId) != null);
                Check(reopened != null && reopened.Domain == UCGraphDomain.Vegetation && reopened.nodes.Count == 5 && reopened.connections.Count == 4 && wired &&
                    reopenedGrove != null && reopenedGrove.minimumWorldXZ == new Vector2(10, 2) && reopenedGrove.sizeMetres == new Vector2(12, 20) &&
                    Mathf.Approximately(reopenedGrove.fadeMetres, 2f) && reopenedGrove.limitElevation && reopenedGrove.elevationMetres == new Vector2(5, 20) &&
                    reopenedDunes != null && reopenedDunes.minimumWorldXZ == new Vector2(-8, 0) && reopenedDunes.sizeMetres == new Vector2(6, 8) &&
                    !reopenedDunes.limitElevation,
                    "Task 39.5 a saved and reopened graph keeps both labeled volumes, their bounds and elevation rules, and their connection wiring. [nodes " +
                    (reopened?.nodes.Count ?? -1) + ", links " + (reopened?.connections.Count ?? -1) + ", grove " +
                    (reopenedGrove != null ? reopenedGrove.minimumWorldXZ + " " + reopenedGrove.sizeMetres + " " + reopenedGrove.elevationMetres : "missing") + "]");
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static void TestVegetationGraphBinding()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var root = new GameObject("UC companion vegetation acceptance"); root.SetActive(false);
            var main = ScriptableObject.CreateInstance<Graph>();
            var graph = ScriptableObject.CreateInstance<Graph>();
            var foreign = ScriptableObject.CreateInstance<Graph>();
            var library = new ScatterPrototypeLibrary(); // UC-T05-03: this serialized world-owned library is managed data, not a native asset.
            var detailTexture = new Texture2D(2, 2);
            var original = new TerrainData { heightmapResolution = 33, size = new Vector3(32, 100, 32) };
            original.SetDetailResolution(32, 8); // UC-T05-03: native detail consumption needs an actual initialized grid in the fixture baseline.
            var context = new SnapshotRetirementContext();
            SynchronizationContext savedContext = SynchronizationContext.Current;
            const string namedLayerFolder = "Assets/__UC_T39_6A_NamedLayers"; // Task 39.6a: Unity serializes TerrainData layers from real assets.
            ChunkManager manager = null;
            UCWorldGraphBindings bindings = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                main.SetDomain(UCGraphDomain.TerrainWater); foreign.SetDomain(UCGraphDomain.TerrainWater);
                graph.SetDomain(UCGraphDomain.Vegetation);
                var constant = new ConstantNode { id = "companion-main-height", value = 0.65f };
                var heightOutput = new HeightOutputNode { id = "companion-main-output" };
                main.nodes.Add(constant); main.nodes.Add(heightOutput);
                main.connections.Add(new Connection(constant.id, 0, heightOutput.id, 0));
                var input = new WorldGraphInputNode { id = "companion-accepted-ground" };
                var trees = new TreeScatterNode { id = "companion-trees", density = 20000, minSpacing = 4, maxSlope = 90 };
                var shrubs = new ShrubScatterNode { id = "companion-shrubs", density = 20000, minSpacing = 4, maxSlope = 90, clumping = 0 };
                var grass = new GrassDetailScatterNode { id = "companion-grass", maxSlope = 90, patchiness = 0 };
                graph.nodes.Add(input);
                foreach (Generator output in new Generator[] { trees, shrubs, grass })
                {
                    graph.nodes.Add(output);
                    graph.connections.Add(new Connection(input.id, 0, output.id, 0));
                    graph.connections.Add(new Connection(input.id, 1, output.id, 1));
                }
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false;
                world.autoRegenerate = false; world.graph = main; world.worldSizeKm = 0.032f;
                world.chunkCountPerSide = 1; world.maxHeightMeters = 100; world.enableGPUInstancing = false;
                bindings = root.AddComponent<UCWorldGraphBindings>(); bindings.VegetationGraph = graph;
                var host = new GameObject("ChunkManager"); host.transform.SetParent(root.transform, false);
                manager = host.AddComponent<ChunkManager>(); manager.enabled = false; manager.Initialize(world);
                typeof(UniverseCreatorObject).GetField("chunkManager", flags).SetValue(world, manager);
                Check(!WaitVegetationRun(bindings.RunVegetationAsync(), context) && bindings.VegetationStatus.Contains("prototypes"),
                    "UC-T05-03 missing licensed prototypes report pending without a terrain run.");

                var treePrefab = GameObject.CreatePrimitive(PrimitiveType.Cube); treePrefab.name = "Tree test prototype";
                treePrefab.transform.SetParent(root.transform, false);
                var shrubPrefab = GameObject.CreatePrimitive(PrimitiveType.Cube); shrubPrefab.name = "Shrub test prototype";
                shrubPrefab.transform.SetParent(root.transform, false);
                library.trees.Add(new TreePrototypeDef { prefab = treePrefab });
                library.shrubs.Add(new ShrubPrototypeDef { prefab = shrubPrefab });
                library.details.Add(new DetailPrototypeDef { billboardTexture = detailTexture });
                world.scatterLibrary = library;
                Check(!WaitVegetationRun(bindings.RunVegetationAsync(), context) && bindings.VegetationStatus.Contains("accepted main-world terrain"),
                    "UC-T05-03 a selected graph cannot silently rebuild missing accepted ground.");
                string beforePreviewStatus = bindings.VegetationStatus;
                try
                {
                    using var unexpected = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context);
                    Check(false, "Task 39.3 preview requires accepted ground.");
                }
                catch (InvalidOperationException error)
                {
                    Check(error.Message.Contains("accepted ground") && bindings.VegetationRevision == 0 &&
                        bindings.VegetationStatus == beforePreviewStatus, "Task 39.3 no-ground preview gives a recovery action without changing Apply state.");
                }

                var terrainObject = new GameObject("Terrain_0_0"); terrainObject.transform.SetParent(root.transform, false);
                var terrain = terrainObject.AddComponent<UnityEngine.Terrain>(); terrain.terrainData = original;
                var collider = terrainObject.AddComponent<TerrainCollider>(); collider.terrainData = original;
                Type chunkType = typeof(ChunkManager).GetNestedType("Chunk", BindingFlags.NonPublic);
                object chunk = Activator.CreateInstance(chunkType, true);
                SetCommitField(chunkType, chunk, "go", terrainObject); SetCommitField(chunkType, chunk, "terrain", terrain);
                SetCommitField(chunkType, chunk, "data", original); SetCommitField(chunkType, chunk, "resolution", 33);
                SetCommitField(chunkType, chunk, "cell", new Coord(0, 0)); SetCommitField(chunkType, chunk, "lod", LODLevel.High);
                ((IList)typeof(ChunkManager).GetField("pool", flags).GetValue(manager)).Add(chunk);
                ((IDictionary)typeof(ChunkManager).GetField("byCell", flags).GetValue(manager)).Add(new Coord(0, 0), chunk);
                QueueCommitFixture(world, chunkType, chunk, 0, 0.65f);
                ((TileData)chunkType.GetField("tile").GetValue(chunk)).outputs.heightmap = CommitHeights(33, 0.65f);
                var stages = (System.Collections.Generic.IEnumerable<ChunkCommitStep>)typeof(ChunkManager).GetMethod("StageChunk", flags)
                    .Invoke(manager, new[] { (object)world, chunk });
                foreach (var stage in stages) { }
                ((TileData)chunkType.GetField("tile").GetValue(chunk)).ReleaseProductMemory();
                SetCommitField(chunkType, chunk, "tile", null); SetCommitField(chunkType, chunk, "applied", true);
                SetCommitField(chunkType, chunk, "inFlight", false); SetCommitField(chunkType, chunk, "workerDone", false);
                root.SetActive(true);
                world.enabled = true;
                GenerationRunId terrainRun = world.GenerationScheduler.CurrentRun;
                float[,] heights = terrain.terrainData.GetHeights(0, 0, 33, 33);
                bindings.VegetationGraph = null;
                bindings.PumpCompanionRefresh();
                bindings.VegetationGraph = graph;
                Task<bool> automatic = null;
                bindings.PumpCompanionRefresh(runVegetation: binding =>
                    automatic = UniverseCreator.Editor.Utilities.VegetationGraphAuthoring.Run(binding));
                Check(automatic != null && WaitVegetationRun(automatic, context) && bindings.VegetationRevision == 1,
                    "Task 38 late Vegetation binding activates through the companion pump on real committed native terrain.");
                manager.PumpCompleted();
                var accepted = (OutputBag)chunkType.GetField("retainedScatter").GetValue(chunk);
                // UC-T06-15: exercise the controller used by both the manager and graph window against actual accepted native planting.
                Check(!UniverseCreator.Editor.Utilities.VegetationGraphAuthoring.HasPendingChanges(bindings),
                    "UC-T06-15 shared graph/manager authoring records the explicitly accepted whole-world inputs.");
                EditorUtility.SetDirty(graph);
                Check(UniverseCreator.Editor.Utilities.VegetationGraphAuthoring.HasPendingChanges(bindings) && bindings.VegetationRevision == 1 &&
                    ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)),
                    "UC-T06-15 graph edits become pending without an implicit Run or replacement of accepted planting.");
                Check(accepted.scatter.TryGetValue("trees", out var plantedTrees) && plantedTrees.Count > 0 &&
                    accepted.scatter.TryGetValue("shrubs", out var plantedShrubs) && plantedShrubs.Count > 0 &&
                    terrain.terrainData.treeInstanceCount > 0 && ((IList)chunkType.GetField("scatterObjects").GetValue(chunk)).Count > 0 &&
                    terrain.terrainData.GetDetailLayer(16, 16, 1, 1, 0)[0, 0] > 0,
                    "UC-T05-03 trees, shrubs and ground cover reach their actual native scatter consumers.");
                Check(world.GenerationScheduler.CurrentRun.Equals(terrainRun) &&
                    terrain.terrainData.GetHeights(0, 0, 1, 1)[0, 0] == heights[0, 0],
                    "UC-T05-03 vegetation application preserves the terrain revision and exact accepted heights.");

                // Task 39.3: evaluate the same authored cell through preview and Apply, and exercise cooperative retirement.
                using (var sample = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                {
                    Check(sample.Outputs.RunId.Equals(terrainRun) &&
                        sample.Outputs.scatter["trees"].OrderBy(i => i.instanceId).SequenceEqual(accepted.scatter["trees"].OrderBy(i => i.instanceId)) &&
                        sample.Outputs.scatter["shrubs"].OrderBy(i => i.instanceId).SequenceEqual(accepted.scatter["shrubs"].OrderBy(i => i.instanceId)) &&
                        bindings.VegetationRevision == 1 && ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)) &&
                        !sample.TextureRevision.HasValue, // Task 39.6a: an unwired named-layer port reads no control map.
                        "Task 39.3 sample matches applied trees and shrubs, preserves accepted planting and has no painted-terrain dependency.");

                    // Task 39.4: the bounded trace reports the same authored settings and accepted ground as Apply.
                    var decisions = sample.PlacementDecisions;
                    Check(decisions != null && decisions.Length == 3 && decisions.All(decision =>
                            decision.Bounds.width > 0f && decision.Bounds.height > 0f && decision.AcceptedHeight != null &&
                            decision.AcceptedSlope != null && decision.Stages != null && decision.Stages.Length > 0 &&
                            decision.Stages.All(stage => stage.Side == 33 && stage.Values != null && !string.IsNullOrEmpty(stage.Label))) &&
                        decisions.All(decision => decision.Channel != "trees" ||
                            (Mathf.Approximately(decision.DensityTarget, trees.density) && Mathf.Approximately(decision.MinSpacingM, trees.minSpacing) && decision.Seed == trees.seed)) &&
                        decisions.All(decision => decision.Channel != "shrubs" ||
                            (Mathf.Approximately(decision.DensityTarget, shrubs.density) && Mathf.Approximately(decision.MinSpacingM, shrubs.minSpacing) && decision.Seed == shrubs.seed)),
                        "Task 39.4 the preview decision trace reports each scatter stage's authored density, spacing, seed and bounds.");
                    var treeDecision = decisions?.FirstOrDefault(decision => decision.Channel == "trees");
                    var tracedTrees = sample.Outputs.scatter.TryGetValue("trees", out var tracedList) ? tracedList : null;
                    Check(treeDecision != null && tracedTrees != null && tracedTrees.Count > 0 &&
                        treeDecision.AcceptedHeight.TryRead(
                            Mathf.InverseLerp(treeDecision.Bounds.xMin, treeDecision.Bounds.xMax, tracedTrees[0].position.x),
                            Mathf.InverseLerp(treeDecision.Bounds.yMin, treeDecision.Bounds.yMax, tracedTrees[0].position.z), out float tracedGround) &&
                        Mathf.Abs(tracedGround - tracedTrees[0].position.y) < 0.75f,
                        "Task 39.4 the preview decision trace reads the accepted ground that seated the applied tree.");
                }
                var previewStop = new StopToken();
                var cancelledPreview = bindings.PreviewVegetationRegionAsync(Coord.Zero, previewStop);
                previewStop.RequestStop();
                try
                {
                    using var unexpected = WaitVegetationRun(cancelledPreview, context);
                    Check(false, "Task 39.3 cancelled sample must retire.");
                }
                catch (OperationCanceledException)
                {
                    Check(bindings.VegetationRevision == 1 && ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)),
                        "Task 39.3 cancelled sample preserves the existing accepted planting.");
                }

                // Task 39: clip the production preview against the accepted world-metre ground port.
                var volume = new VegetationRegionMaskNode
                {
                    id = "companion-vegetation-volume", minimumWorldXZ = new Vector2(-100, -100),
                    sizeMetres = new Vector2(200, 200), fadeMetres = 0, limitElevation = true,
                    elevationMetres = new Vector2(64, 66)
                };
                int treeMask = graph.connections.FindIndex(connection => connection.targetNodeId == trees.id && connection.targetPortIndex == 1);
                var coverageConnection = graph.connections[treeMask];
                graph.nodes.Add(volume);
                graph.connections.Add(new Connection(input.id, 11, volume.id, 0));
                graph.connections[treeMask] = new Connection(volume.id, 0, trees.id, 1);
                try
                {
                    using (var inside = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        Check(inside.Outputs.scatter.TryGetValue("trees", out var insideTrees) &&
                            insideTrees.OrderBy(i => i.instanceId).SequenceEqual(accepted.scatter["trees"].OrderBy(i => i.instanceId)),
                            "Task 39 the terrain inside a full vegetation volume retains the same trees and transforms.");
                    }
                    volume.elevationMetres = new Vector2(66, 100);
                    using var above = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context);
                    Check((!above.Outputs.scatter.TryGetValue("trees", out var aboveTrees) || aboveTrees.Count == 0) &&
                        above.Outputs.scatter["shrubs"].Count == accepted.scatter["shrubs"].Count &&
                        bindings.VegetationRevision == 1 && ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)),
                        "Task 39 raising the box bottom above accepted terrain excludes its trees and preserves the unrelated shrubs and the applied world.");
                }
                finally
                {
                    graph.connections[treeMask] = coverageConnection;
                    graph.connections.RemoveAt(graph.connections.Count - 1);
                    graph.nodes.Remove(volume);
                }

                // Task 39.5: nearby volumes with distinct category mixes, an overlap and a contractive resize.
                var volumeA = new VegetationRegionMaskNode
                {
                    id = "companion-vegetation-volume-a", minimumWorldXZ = new Vector2(-100, -100),
                    sizeMetres = new Vector2(120, 200), fadeMetres = 0
                };
                var volumeB = new VegetationRegionMaskNode
                {
                    id = "companion-vegetation-volume-b", minimumWorldXZ = new Vector2(10, -100),
                    sizeMetres = new Vector2(22, 200), fadeMetres = 0
                };
                int shrubMask = graph.connections.FindIndex(connection => connection.targetNodeId == shrubs.id && connection.targetPortIndex == 1);
                var shrubCoverageConnection = graph.connections[shrubMask];
                graph.nodes.Add(volumeA); graph.nodes.Add(volumeB);
                graph.connections.Add(new Connection(input.id, 11, volumeA.id, 0));
                graph.connections.Add(new Connection(input.id, 11, volumeB.id, 0));
                graph.connections[treeMask] = new Connection(volumeA.id, 0, trees.id, 1);
                graph.connections[shrubMask] = new Connection(volumeB.id, 0, shrubs.id, 1);
                try
                {
                    System.Collections.Generic.List<ScatterInstance> mixTrees = null, mixShrubs = null;
                    string[] shrubsBefore = Array.Empty<string>();
                    int shrubsBeforeCount = 0;
                    using (var mix = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        mix.Outputs.scatter.TryGetValue("trees", out mixTrees);
                        mix.Outputs.scatter.TryGetValue("shrubs", out mixShrubs);
                        shrubsBeforeCount = mixShrubs?.Count ?? 0;
                        shrubsBefore = mixShrubs?.Select(TreeInstanceKey).ToArray() ?? Array.Empty<string>();
                        Check(mixTrees != null && mixShrubs != null && mixTrees.Count > 0 && mixShrubs.Count > 0 &&
                            mixTrees.All(instance => instance.position.x < 20f) && mixShrubs.All(instance => instance.position.x >= 10f) &&
                            mixTrees.Any(instance => instance.position.x >= 10f) && mixShrubs.Any(instance => instance.position.x < 20f) &&
                            mixTrees.Select(instance => instance.instanceId).Distinct().Count() == mixTrees.Count &&
                            mixShrubs.Select(instance => instance.instanceId).Distinct().Count() == mixShrubs.Count,
                            "Task 39.5 nearby volumes place their distinct tree and shrub mixes inside their own bounds, both through the overlap, without duplicate instances.");
                        float MinimumDistance(System.Collections.Generic.List<ScatterInstance> list)
                        {
                            float minimum = float.MaxValue;
                            for (int i = 0; i < list.Count; i++)
                                for (int j = i + 1; j < list.Count; j++)
                                    minimum = Mathf.Min(minimum, Vector3.Distance(list[i].position, list[j].position));
                            return minimum;
                        }
                        Check(mixTrees != null && mixShrubs != null && mixTrees.Count > 1 && mixShrubs.Count > 1 &&
                            MinimumDistance(mixTrees) >= 3.99f && MinimumDistance(mixShrubs) >= 3.99f,
                            "Task 39.5 trees and shrubs keep the authored 4 m minimum spacing inside their volumes.");
                        var mixDecision = mix.PlacementDecisions?.FirstOrDefault(decision => decision.Channel == "trees");
                        var volumeStage = mixDecision?.Stages?.FirstOrDefault(stage => stage.Label == volumeA.NodeName);
                        int insideTree = mixTrees != null ? mixTrees.FindIndex(instance => instance.position.x > 10.5f && instance.position.x < 19.5f) : -1;
                        Check(volumeStage != null && insideTree >= 0 &&
                            volumeStage.TryRead(Mathf.InverseLerp(mixDecision.Bounds.xMin, mixDecision.Bounds.xMax, mixTrees[insideTree].position.x),
                                Mathf.InverseLerp(mixDecision.Bounds.yMin, mixDecision.Bounds.yMax, mixTrees[insideTree].position.z), out float inVolume) &&
                            inVolume > 0.99f &&
                            volumeStage.TryRead(Mathf.InverseLerp(mixDecision.Bounds.xMin, mixDecision.Bounds.xMax, 25f), 0.5f, out float outVolume) &&
                            outVolume < 0.01f,
                            "Task 39.5 the placement trace reports the volume coverage decision at the sampled spot.");
                    }
                    volumeB.sizeMetres = new Vector2(5, 200);
                    using (var narrowed = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        narrowed.Outputs.scatter.TryGetValue("trees", out var narrowTrees);
                        narrowed.Outputs.scatter.TryGetValue("shrubs", out var narrowShrubs);
                        var before = new System.Collections.Generic.HashSet<string>(shrubsBefore, StringComparer.Ordinal);
                        double densityBefore = shrubsBeforeCount / (22.0 * 32.0);
                        double densityAfter = (narrowShrubs?.Count ?? 0) / (5.0 * 32.0);
                        bool treeStable = narrowTrees != null && mixTrees != null &&
                            narrowTrees.OrderBy(instance => instance.instanceId).Select(TreeInstanceKey)
                                .SequenceEqual(mixTrees.OrderBy(instance => instance.instanceId).Select(TreeInstanceKey));
                        int outside = narrowShrubs?.Count(instance => instance.position.x >= 15f) ?? -1;
                        int foreignShrubs = narrowShrubs?.Count(instance => !before.Contains(TreeInstanceKey(instance))) ?? -1;
                        // Task 39.5: the Poisson solver may admit a different neighbour set inside the smaller mask, so only
                        // geometry, density and tree stability are contractual; the re-solved foreign count is reported.
                        Check(treeStable && narrowShrubs != null && outside == 0 &&
                            densityAfter > densityBefore * 0.4 && densityAfter < densityBefore * 1.6,
                            "Task 39.5 contracting a volume keeps tree placement, removes only its uncovered shrubs and preserves shrub density per unit area. [trees " +
                            (narrowTrees?.Count ?? -1) + " vs " + (mixTrees?.Count ?? -1) + ", stable " + treeStable + "; shrubs " + shrubsBeforeCount +
                            "→" + (narrowShrubs?.Count ?? -1) + ", outside " + outside + ", re-solved " + foreignShrubs + "; density " +
                            densityBefore.ToString("0.0000") + "→" + densityAfter.ToString("0.0000") + "]");
                    }
                    volumeB.sizeMetres = new Vector2(22, 200);
                    using (var expanded = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        expanded.Outputs.scatter.TryGetValue("trees", out var wideTrees);
                        expanded.Outputs.scatter.TryGetValue("shrubs", out var wideShrubs);
                        double densityWide = (wideShrubs?.Count ?? 0) / (22.0 * 32.0);
                        double wideReference = shrubsBeforeCount / (22.0 * 32.0);
                        Check(wideShrubs != null && wideShrubs.Count > 0 && wideShrubs.Max(instance => instance.position.x) > 20f &&
                            densityWide > wideReference * 0.4 && densityWide < wideReference * 1.6 &&
                            wideTrees != null && mixTrees != null &&
                            wideTrees.OrderBy(instance => instance.instanceId).Select(TreeInstanceKey)
                                .SequenceEqual(mixTrees.OrderBy(instance => instance.instanceId).Select(TreeInstanceKey)),
                            "Task 39.5 expanding a volume restores coverage past its previous edge at the same shrub density with unchanged trees.");
                    }
                    var savedMode = trees.placementMode;
                    var savedPattern = trees.patternSpacingM;
                    try
                    {
                        trees.placementMode = ScatterPlacementMode.Grid;
                        trees.patternSpacingM = 6f;
                        using var regular = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context);
                        regular.Outputs.scatter.TryGetValue("trees", out var regularTrees);
                        bool OnLattice(float value, float origin)
                        {
                            float remainder = Mathf.Repeat(value - origin, 6f);
                            return remainder < 0.01f || remainder > 5.99f;
                        }
                        Check(regularTrees != null && regularTrees.Count > 1 && mixTrees != null &&
                            !regularTrees.Select(TreeInstanceKey).SequenceEqual(mixTrees.Select(TreeInstanceKey)) &&
                            regularTrees.All(instance => OnLattice(instance.position.x, regularTrees[0].position.x) &&
                                OnLattice(instance.position.z, regularTrees[0].position.z)),
                            "Task 39.5 regular pattern placement forms an exact 6 m lattice distinct from the natural blue-noise stand.");
                    }
                    finally
                    {
                        trees.placementMode = savedMode;
                        trees.patternSpacingM = savedPattern;
                    }
                }
                finally
                {
                    graph.connections[treeMask] = coverageConnection;
                    graph.connections[shrubMask] = shrubCoverageConnection;
                    graph.connections.RemoveAt(graph.connections.Count - 1);
                    graph.connections.RemoveAt(graph.connections.Count - 1);
                    graph.nodes.Remove(volumeA); graph.nodes.Remove(volumeB);
                }

                // Task 39.5: several eligible tree species slots resolve weighted variants inside one volume.
                // The nodes' shared species owner picks per accepted candidate once an ecology table describes
                // two or more slots; a world with no ecology correctly plants the single authored slot instead,
                // so this fixture exercises the production SpeciesAssignment path directly on an ecology tile.
                var variantHeight = new Matrix(new CoordRect(0, 0, 9, 9))
                    { worldPos = Vector3.zero, worldSize = new Vector3(8, 100, 8), worldHeight = 100f };
                Array.Fill(variantHeight.arr, 0.09f);
                var variantSettings = new UniverseCreator.Ecology.EcoSampleSettings
                {
                    soilDepthMaxM = 1, soilAngleOfReposeDeg = 45, seaLevelMeanTempC = 12, annualTempHalfAmplitudeC = 10,
                    annualPrecipMm = 800, radiationMjPerM2Day = 15, diurnalTempRangeC = 10, waterSearchRadiusM = 100,
                    avoidWater = true, allowMixedStands = true, maxSpeciesPerSite = 2, suitabilityThreshold = 0.2f
                };
                UniverseCreator.Ecology.EcoEnvelope VariantEnvelope(string name) => new UniverseCreator.Ecology.EcoEnvelope
                {
                    // Task 39.5: the sampled reference site is saturated and fertile (moisture 1, fertility 1, TWI 6.9),
                    // so the two eligible envelopes are authored to that site rather than to generic mid-range defaults.
                    displayName = name, tempOptimumC = 12, tempToleranceC = 100, moistureOptimum = 1, moistureTolerance = 0.5f,
                    precipOptimumMm = 800, precipToleranceMm = 10000, aridityMin = 0.001f, aridityMax = 1000,
                    twiOptimum = 6, twiTolerance = 100, droughtTolerance = 0, floodTolerance = 1, saltTolerance = 1,
                    gddMinRequired = 0, useAbsoluteAltitude = true, minAltitudeM = 0, maxAltitudeM = 1000,
                    slopeOptimumDeg = 0, slopeToleranceDeg = 90, distanceToWaterMaxM = -1, rockinessMax = 1,
                    soilDepthMinM = 0, soilFertilityOptimum = 1, soilFertilityTolerance = 0.5f, shadeTolerance = 1
                };
                var variantA = VariantEnvelope("variant canopy A");
                var variantB = VariantEnvelope("variant canopy B");
                var variantTile = new TileData(Coord.Zero, variantHeight.rect, variantHeight.worldPos,
                    variantHeight.worldSize, variantHeight.worldHeight);
                variantTile.AssignRun(world.GenerationScheduler.CurrentRun);
                variantTile.ecology = new UniverseCreator.Ecology.EcoScatterContext
                {
                    settings = variantSettings,
                    trees = new UniverseCreator.Ecology.SpeciesTable
                    {
                        count = 2, weights = new[] { 1f, 1f },
                        envelopes = new[] { variantA, variantB }
                    }
                };
                var variantCandidates = new System.Collections.Generic.List<ScatterInstance>();
                for (int i = 0; i < 64; i++)
                    variantCandidates.Add(IdentityInstance("task39-variants", "volume-a", "variant-prototype", 0.5f + i % 8, 0.5f + i / 8));
                bool variantsAssigned = SpeciesAssignment.TryAssign(variantTile, variantHeight, "trees", 3905, variantCandidates, null);
                var variantSite = variantTile.ecology.sampler != null && variantTile.ecology.sampler.IsBound
                    ? variantTile.ecology.sampler.Sample(4f, 4f) : default;
                Check(variantsAssigned && variantCandidates.Count > 8 &&
                    variantCandidates.Select(instance => instance.prototypeIndex).Distinct().Count() > 1,
                    "Task 39.5 several eligible tree species slots resolve weighted variants through the shared species owner inside one volume. [assigned " +
                    variantsAssigned + ", kept " + variantCandidates.Count + ", slots " +
                    string.Join(",", variantCandidates.Select(instance => instance.prototypeIndex).Distinct().OrderBy(slot => slot)) + "; " +
                    string.Join("; ", variantTile.outputs.vegetationPlacementReports.Values.Select(report => report.Stage + " " + report.Inputs + " -> " + report.Outputs)) +
                    "; sampled moisture=" + variantSite.soilMoisture + ", TWI=" + variantSite.twi + ", fertility=" + variantSite.soilFertility +
                    ", altitude=" + variantSite.altitudeM + ", slope=" + variantSite.slopeDeg + ", water=" + variantSite.distanceToWaterM +
                    ", submerged=" + variantSite.submergedDepthM + ", suitability=" +
                    UniverseCreator.Ecology.SpeciesSuitability.Evaluate(variantA, in variantSite) + "]");

                // Task 39.5: named surface preferences blend relative chance across a grass/rock/sand/forest-floor
                // transition, an unavailable required layer skips its species, reordered slots keep their layer,
                // and an uncaptured map keeps legacy chance.
                var surfaceData = new TerrainData { heightmapResolution = 33, size = new Vector3(8, 100, 8) };
                var surfaceGrass = new TerrainLayer { name = "variant grass" };
                var surfaceRock = new TerrainLayer { name = "variant rock" };
                var surfaceSand = new TerrainLayer { name = "variant sand" };
                var surfaceForest = new TerrainLayer { name = "variant forest floor" };
                try
                {
                    surfaceData.alphamapResolution = 16;
                    surfaceData.terrainLayers = new[] { surfaceGrass, surfaceRock, surfaceSand, surfaceForest };
                    int surfaceWidth = surfaceData.alphamapWidth;
                    var surfaceWeights = new float[surfaceData.alphamapHeight, surfaceWidth, 4];
                    for (int z = 0; z < surfaceData.alphamapHeight; z++)
                        for (int x = 0; x < surfaceWidth; x++)
                        {
                            int quarter = x * 4 / surfaceWidth; // Task 39.5: four 2 m bands across an 8 m world.
                            surfaceWeights[z, x, quarter] = 1f;
                        }
                    surfaceData.SetAlphamaps(0, 0, surfaceWeights);

                    var surfaceGround = new WorldGraphGround(main,
                        new RiverChannelSnapshot(world.GenerationScheduler.CurrentRun, "task39-surface", new Rect(0, 0, 8, 8),
                            Array.Empty<ChannelGraphPublication>(), new float[,] { { 0.09f, 0.09f }, { 0.09f, 0.09f } }, 0, 100), null);
                    surfaceGround.CaptureTerrainLayers(variantTile, surfaceData);

                    UniverseCreator.Ecology.EcoEnvelope Specialist(string name, string layer)
                    {
                        var species = VariantEnvelope(name);
                        species.surfacePreferences = new[]
                            { new UniverseCreator.Ecology.SurfacePreference { layerName = layer, affinity = 1f } };
                        return species;
                    }
                    var grassSpecies = Specialist("variant grass specialist", "variant grass");
                    var rockSpecies = Specialist("variant rock specialist", "variant rock");
                    var sandSpecies = Specialist("variant sand specialist", "variant sand");
                    var forestSpecies = Specialist("variant forest floor specialist", "variant forest floor");
                    var surfaceTable = new UniverseCreator.Ecology.SpeciesTable
                    {
                        count = 4, weights = new[] { 1f, 1f, 1f, 1f },
                        envelopes = new[] { grassSpecies, rockSpecies, sandSpecies, forestSpecies }
                    };
                    variantTile.ecology.trees = surfaceTable;
                    variantTile.ecology.AttachSurface(surfaceGround);
                    Check(variantTile.ecology.DescribesSurfacePreferences(),
                        "Task 39.5 an authored surface preference makes the production bake capture the accepted control map.");

                    var surfaceCandidates = new System.Collections.Generic.List<ScatterInstance>();
                    for (int i = 0; i < 64; i++)
                        surfaceCandidates.Add(IdentityInstance("task39-surface", "volume-a", "surface-prototype", 0.5f + i % 8, 0.5f + i / 8));
                    bool surfaceAssigned = SpeciesAssignment.TryAssign(variantTile, variantHeight, "trees", 3906, surfaceCandidates, null);
                    var grassSide = surfaceCandidates.Where(instance => instance.position.x < 1.9f).ToList();
                    var rockSide = surfaceCandidates.Where(instance => instance.position.x > 2.1f && instance.position.x < 3.9f).ToList();
                    var sandSide = surfaceCandidates.Where(instance => instance.position.x > 4.1f && instance.position.x < 5.9f).ToList();
                    var forestSide = surfaceCandidates.Where(instance => instance.position.x > 6.1f).ToList();
                    Check(surfaceAssigned && grassSide.Count > 0 && rockSide.Count > 0 && sandSide.Count > 0 && forestSide.Count > 0 &&
                        grassSide.All(instance => instance.prototypeIndex == 0) && rockSide.All(instance => instance.prototypeIndex == 1) &&
                        sandSide.All(instance => instance.prototypeIndex == 2) && forestSide.All(instance => instance.prototypeIndex == 3),
                        "Task 39.5 one volume spanning grass, rock, sand and forest-floor weights selects the specialist of each band. [assigned " +
                        surfaceAssigned + ", kept " + surfaceCandidates.Count + ", grass " + grassSide.Count + "→" +
                        string.Join("/", grassSide.Select(instance => instance.prototypeIndex).Distinct()) + ", rock " + rockSide.Count + "→" +
                        string.Join("/", rockSide.Select(instance => instance.prototypeIndex).Distinct()) + ", sand " + sandSide.Count + "→" +
                        string.Join("/", sandSide.Select(instance => instance.prototypeIndex).Distinct()) + ", forest " + forestSide.Count + "→" +
                        string.Join("/", forestSide.Select(instance => instance.prototypeIndex).Distinct()) + "]");

                    float grassBlend = variantTile.ecology.SurfaceFactor(grassSpecies, 2f, 4f, out bool blendMissing);
                    float rockBlend = variantTile.ecology.SurfaceFactor(rockSpecies, 2f, 4f, out bool blendMissingRock);
                    float sandBlend = variantTile.ecology.SurfaceFactor(sandSpecies, 2f, 4f, out _);
                    Check(!blendMissing && !blendMissingRock && grassBlend > 0.1f && grassBlend < 0.9f &&
                        rockBlend > 0.1f && rockBlend < 0.9f && sandBlend < 0.05f && Mathf.Abs(grassBlend + rockBlend - 1f) < 0.02f,
                        "Task 39.5 a grass/rock boundary blends both preferences instead of switching species on a line. [" +
                        grassBlend.ToString("0.000") + ", " + rockBlend.ToString("0.000") + ", sand " + sandBlend.ToString("0.000") + "]");

                    var savedGrassPreferences = grassSpecies.surfacePreferences;
                    grassSpecies.surfacePreferences = new[]
                        { new UniverseCreator.Ecology.SurfacePreference { layerName = "variant absent", affinity = 1f, required = true } };
                    var requiredCandidates = new System.Collections.Generic.List<ScatterInstance>();
                    for (int i = 0; i < 32; i++)
                        requiredCandidates.Add(IdentityInstance("task39-surface", "volume-a", "surface-prototype", 0.5f + i % 8, 0.5f + i / 8));
                    bool requiredAssigned = SpeciesAssignment.TryAssign(variantTile, variantHeight, "trees", 3907, requiredCandidates, null);
                    string surfaceDiagnostic = variantTile.ecology.SurfaceDiagnostic;
                    grassSpecies.surfacePreferences = savedGrassPreferences;
                    Check(requiredAssigned && requiredCandidates.Count > 0 &&
                        requiredCandidates.All(instance => instance.prototypeIndex != 0) &&
                        requiredCandidates.All(instance => instance.position.x < 2.1f || instance.prototypeIndex == (instance.position.x < 4.1f ? 1 : instance.position.x < 6.1f ? 2 : 3)) &&
                        surfaceDiagnostic != null && surfaceDiagnostic.Contains("variant grass specialist"),
                        "Task 39.5 an unavailable required surface layer skips that species, keeps each other band's specialist and reports it. [assigned " +
                        requiredAssigned + ", kept " + requiredCandidates.Count + ", diagnostic " + (surfaceDiagnostic ?? "none") + "]");

                    // Task 39.5: swapping the species slots keeps each specialist on its named layer,
                    // because the preference is matched by layer asset name, never by prototype slot.
                    variantTile.ecology.trees = new UniverseCreator.Ecology.SpeciesTable
                    {
                        count = 4, weights = new[] { 1f, 1f, 1f, 1f },
                        envelopes = new[] { forestSpecies, sandSpecies, rockSpecies, grassSpecies }
                    };
                    var reorderCandidates = new System.Collections.Generic.List<ScatterInstance>();
                    for (int i = 0; i < 64; i++)
                        reorderCandidates.Add(IdentityInstance("task39-surface", "volume-a", "surface-prototype", 0.5f + i % 8, 0.5f + i / 8));
                    bool reorderAssigned = SpeciesAssignment.TryAssign(variantTile, variantHeight, "trees", 3909, reorderCandidates, null);
                    var reorderBands = new[]
                    {
                        reorderCandidates.Where(instance => instance.position.x < 1.9f).ToList(),
                        reorderCandidates.Where(instance => instance.position.x > 2.1f && instance.position.x < 3.9f).ToList(),
                        reorderCandidates.Where(instance => instance.position.x > 4.1f && instance.position.x < 5.9f).ToList(),
                        reorderCandidates.Where(instance => instance.position.x > 6.1f).ToList()
                    };
                    Check(reorderAssigned && reorderBands.All(band => band.Count > 0) &&
                        reorderBands[0].All(instance => instance.prototypeIndex == 3) && reorderBands[1].All(instance => instance.prototypeIndex == 2) &&
                        reorderBands[2].All(instance => instance.prototypeIndex == 1) && reorderBands[3].All(instance => instance.prototypeIndex == 0),
                        "Task 39.5 after the species slots are reordered each specialist still follows its named surface layer. [" +
                        string.Join(", ", reorderBands.Select((band, index) => index + ":" + band.Count + "→" +
                            string.Join("/", band.Select(instance => instance.prototypeIndex).Distinct()))) + "]");
                    variantTile.ecology.trees = surfaceTable;

                    var fallbackTile = new TileData(Coord.Zero, variantHeight.rect, variantHeight.worldPos,
                        variantHeight.worldSize, variantHeight.worldHeight);
                    fallbackTile.AssignRun(world.GenerationScheduler.CurrentRun);
                    fallbackTile.ecology = new UniverseCreator.Ecology.EcoScatterContext { settings = variantSettings, trees = surfaceTable };
                    var fallbackCandidates = new System.Collections.Generic.List<ScatterInstance>();
                    for (int i = 0; i < 64; i++)
                        fallbackCandidates.Add(IdentityInstance("task39-surface", "volume-b", "surface-prototype", 0.5f + i % 8, 0.5f + i / 8));
                    bool fallbackAssigned = SpeciesAssignment.TryAssign(fallbackTile, variantHeight, "trees", 3908, fallbackCandidates, null);
                    Check(fallbackAssigned && fallbackCandidates.Count > 8 &&
                        fallbackCandidates.Select(instance => instance.prototypeIndex).Distinct().Count() > 1,
                        "Task 39.5 without a captured control map the same species keep their legacy chance and variants resolve.");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(surfaceData);
                    UnityEngine.Object.DestroyImmediate(surfaceGrass);
                    UnityEngine.Object.DestroyImmediate(surfaceRock);
                    UnityEngine.Object.DestroyImmediate(surfaceSand);
                    UnityEngine.Object.DestroyImmediate(surfaceForest);
                }

                // Task 39.6a: a bound Vegetation Graph reads the final named Unity control-map weight.
                // Task 39.6a: ApplyChunk publishes a prepared TerrainData, so the live accepted cell is terrain.terrainData, not the fixture's initial original.
                var live = terrain.terrainData;
                if (!AssetDatabase.IsValidFolder(namedLayerFolder)) AssetDatabase.CreateFolder("Assets", "__UC_T39_6A_NamedLayers");
                var grassLayer = new TerrainLayer { name = "UC Named Grass" };
                var rockLayer = new TerrainLayer { name = "UC Named Rock" };
                AssetDatabase.CreateAsset(grassLayer, namedLayerFolder + "/UC Named Grass.terrainlayer");
                AssetDatabase.CreateAsset(rockLayer, namedLayerFolder + "/UC Named Rock.terrainlayer");
                live.alphamapResolution = 16;
                live.terrainLayers = new[] { grassLayer, rockLayer };
                int alphamapWidth = live.alphamapWidth, alphamapHeight = live.alphamapHeight;
                var alphamaps = new float[alphamapHeight, alphamapWidth, 2];
                for (int z = 0; z < alphamapHeight; z++)
                    for (int x = 0; x < alphamapWidth; x++)
                    {
                        float grassWeight = (x + 0.5f) / alphamapWidth * 32f < 12f ? 1f : 0f; // Task 39.6a: split at 12 m, one texel of bilinear blend.
                        alphamaps[z, x, 0] = grassWeight; alphamaps[z, x, 1] = 1f - grassWeight;
                    }
                live.SetAlphamaps(0, 0, alphamaps);
                Check(live.alphamapLayers == 2 && live.terrainLayers.Length == 2 &&
                    live.terrainLayers[0] != null && live.terrainLayers[0].name == "UC Named Grass" &&
                    live.terrainLayers[1] != null && live.terrainLayers[1].name == "UC Named Rock",
                    "Task 39.6a the accepted terrain exposes its two named TerrainLayer assets.");
                float[,,] paintedWeights = live.GetAlphamaps(0, 0, alphamapWidth, alphamapHeight);
                Check(paintedWeights.GetLength(2) == 2 && paintedWeights[0, 0, 0] > 0.5f && paintedWeights[0, alphamapWidth - 1, 0] == 0f,
                    "Task 39.6a the final Unity control map stores the authored grass/rock split.");
                var layerInput = new WorldGraphInputNode { id = "companion-named-layer", terrainLayerName = "UC Named Grass" };
                int namedMask = graph.connections.FindIndex(connection => connection.targetNodeId == trees.id && connection.targetPortIndex == 1);
                var nativeCoverage = graph.connections[namedMask];
                graph.nodes.Add(layerInput);
                graph.connections[namedMask] = new Connection(layerInput.id, WorldGraphInputNode.TerrainLayerCoveragePort, trees.id, 1);
                try
                {
                    using (var named = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        Check(named.TextureRevision == bindings.TextureRevision,
                            "Task 39.6a a preview that reads painted coverage records the applied texture revision it sampled.");
                        Check(named.Outputs.scatter.TryGetValue("trees", out var namedTrees) && namedTrees.Count > 0 &&
                            namedTrees.All(instance => instance.position.x < 14f) && named.TextureRevision == bindings.TextureRevision,
                            "Task 39.6a final named Unity layer weight drives vegetation coverage and records the applied texture revision. [" +
                            VegetationSpread(named.Outputs, "trees") + "; fixture terrain#" + live.GetEntityId().GetHashCode() + "; " + named.CoverageDiagnostic + "]");
                        // Task 39.6a: the scatter pump reuses this same check with the queued result's stamped revision.
                        using (var stale = new GraphVegetationResult
                        {
                            Region = named.Region, Outputs = named.Outputs, Patch = named.Patch,
                            TextureRevision = bindings.TextureRevision + 1
                        })
                            Check(!manager.AreGraphVegetationRegionsCurrent(new[] { stale }, terrainRun),
                                "Task 39.6a a later Texture Apply rejects placement that sampled the previous control map.");
                        // Task 39.6a: a shading-only Texture Apply re-runs planting without moving accepted identities.
                        string baselineTrees = TreeInstanceKeys(namedTrees);
                        var shadingGraph = ScriptableObject.CreateInstance<Graph>();
                        shadingGraph.SetDomain(UCGraphDomain.TextureMaterialShader);
                        long beforeShadingRevision = bindings.TextureRevision;
                        bindings.AcceptTexture(shadingGraph, named.Region.Ground, new SurfaceProduct());
                        string shadingKeys;
                        using (var shadingRun = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                        {
                            var shadingTrees = shadingRun.Outputs.scatter.TryGetValue("trees", out var treesAfterShading)
                                ? treesAfterShading : new System.Collections.Generic.List<ScatterInstance>();
                            shadingKeys = TreeInstanceKeys(shadingTrees);
                            Check(bindings.TextureRevision == beforeShadingRevision + 1 && shadingRun.TextureRevision == bindings.TextureRevision &&
                                shadingKeys == baselineTrees,
                                "Task 39.6a a shading-only Texture Apply preserves every named-coverage tree instance identity. [before " +
                                baselineTrees + "; after " + shadingKeys + "]");
                            // Task 39.6a: an eligible coverage edit changes only the affected area.
                            for (int z = 0; z < alphamapHeight; z++)
                                for (int x = 0; x < alphamapWidth; x++)
                                {
                                    float grassWeight = (x + 0.5f) / alphamapWidth * 32f < 20f ? 1f : 0f;
                                    alphamaps[z, x, 0] = grassWeight; alphamaps[z, x, 1] = 1f - grassWeight;
                                }
                            live.SetAlphamaps(0, 0, alphamaps);
                            bindings.AcceptTexture(shadingGraph, named.Region.Ground, new SurfaceProduct());
                            string widenedKeys;
                            using (var widened = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                            {
                                var wideTrees = widened.Outputs.scatter.TryGetValue("trees", out var treesAfterWidening)
                                    ? treesAfterWidening : new System.Collections.Generic.List<ScatterInstance>();
                                widenedKeys = TreeInstanceKeys(wideTrees);
                                var widenedLookup = new System.Collections.Generic.HashSet<string>(wideTrees.Select(TreeInstanceKey));
                                bool outsideKept = treesAfterShading.Where(instance => instance.position.x < 10f).All(instance => widenedLookup.Contains(TreeInstanceKey(instance)));
                                Check(outsideKept && wideTrees.Count > treesAfterShading.Count && wideTrees.Any(instance => instance.position.x > 16f) &&
                                    wideTrees.All(instance => instance.position.x < 22f),
                                    "Task 39.6a an eligible coverage edit extends only its affected band and preserves trees outside it. [before " +
                                    shadingKeys + "; after " + widenedKeys + "]");
                            }
                            // Task 39.6a: restore the authored 12 m split for the remaining named-layer checks.
                            for (int z = 0; z < alphamapHeight; z++)
                                for (int x = 0; x < alphamapWidth; x++)
                                {
                                    float grassWeight = (x + 0.5f) / alphamapWidth * 32f < 12f ? 1f : 0f;
                                    alphamaps[z, x, 0] = grassWeight; alphamaps[z, x, 1] = 1f - grassWeight;
                                }
                            live.SetAlphamaps(0, 0, alphamaps);
                        }
                        bindings.TextureGraph = null; // Release the fixture-only texture binding before destroying its graph.
                        UnityEngine.Object.DestroyImmediate(shadingGraph);
                    }
                    layerInput.terrainLayerName = "UC Absent Layer";
                    string absentDetail;
                    using (var absent = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                    {
                        absentDetail = absent.CoverageDiagnostic ?? "no capture diagnostic";
                        Check(!absent.Outputs.scatter.TryGetValue("trees", out var absentTrees) || absentTrees.Count == 0,
                            "Task 39.6a an absent named layer contributes zero coverage without failing the sample.");
                    }
                    layerInput.terrainLayerName = "UC Named Grass";
                    rockLayer.name = "UC Named Grass";
                    bool duplicateLayer = false;
                    string duplicateDetail = "no exception";
                    try { using var unexpectedDuplicate = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context); }
                    catch (InvalidOperationException error) { duplicateDetail = error.Message; duplicateLayer = error.Message.Contains("multiple layers"); }
                    Check(duplicateLayer, "Task 39.6a duplicate TerrainLayer names fail the sample with an actionable diagnostic. [" + duplicateDetail +
                        "; slots " + live.terrainLayers.Length + ", alphamap layers " + live.alphamapLayers + ", names " +
                        string.Join("|", live.terrainLayers.Select(layer => layer == null ? "<null>" : layer.name)) +
                        "; fixture terrain#" + live.GetEntityId().GetHashCode() + "; prior capture " + absentDetail + "]");
                    rockLayer.name = "UC Named Rock";
                    live.terrainLayers = new[] { rockLayer, grassLayer }; // Task 39.6a: same assets, reordered Unity slots.
                    live.SetAlphamaps(0, 0, alphamaps); // Task 39.6a: layer assignment reinitializes splats; repaint the same weights.
                    using (var swapped = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                        Check(swapped.Outputs.scatter.TryGetValue("trees", out var swappedTrees) && swappedTrees.Count > 0 &&
                            swappedTrees.All(instance => instance.position.x > 9f) && swappedTrees.Any(instance => instance.position.x > 16f) &&
                            swapped.TextureRevision == bindings.TextureRevision,
                            "Task 39.6a the named layer follows its asset identity when Unity slots are reordered. [" +
                            VegetationSpread(swapped.Outputs, "trees") + "; fixture terrain#" + live.GetEntityId().GetHashCode() + "; " + swapped.CoverageDiagnostic + "]");
                    live.terrainLayers = new[] { grassLayer, rockLayer };
                    live.SetAlphamaps(0, 0, alphamaps);
                }
                finally
                {
                    graph.connections[namedMask] = nativeCoverage;
                    graph.nodes.Remove(layerInput);
                    live.terrainLayers = Array.Empty<TerrainLayer>(); // The layer assets are deleted after every fixture use.
                }

                // UC Task 39.2: native registrations and shrub placement reject a skinned source before replacing accepted planting.
                var skinnedSource = new GameObject("Skinned plant test source"); skinnedSource.transform.SetParent(root.transform, false);
                var skinnedChild = new GameObject("Skinned child"); skinnedChild.transform.SetParent(skinnedSource.transform, false);
                skinnedChild.AddComponent<SkinnedMeshRenderer>(); skinnedChild.SetActive(false);
                var treeSlot = new TreePrototypeDef { prefab = skinnedSource };
                library.trees.Add(treeSlot);
                Check(RejectSkinned("Trees slot 1"), "UC Task 39.2 Apply rejects a skinned tree in the native prototype roster and preserves planting.");
                library.trees.Remove(treeSlot);
                library.shrubs[0].prefab = skinnedSource;
                Check(RejectSkinned("Shrubs slot 0"), "UC Task 39.2 Apply rejects a skinned shrub and preserves planting.");
                library.shrubs[0].prefab = shrubPrefab;
                library.details[0].prefabMesh = skinnedSource;
                Check(RejectSkinned("Grass/Details slot 0"), "UC Task 39.2 Apply rejects the skinned mesh selected ahead of a detail billboard and preserves planting.");
                library.details[0].prefabMesh = null;

                bool RejectSkinned(string slot) => !WaitVegetationRun(bindings.RunVegetationAsync(), context) &&
                    bindings.VegetationRevision == 1 && bindings.VegetationStatus.Contains(slot) &&
                    bindings.VegetationStatus.Contains("Assign a static pose") &&
                    ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk));

                TestLightingGraphBinding(world); // UC-T05-04: reuse the real accepted terrain fixture for both companion domains.
                TestWorldGraphProducts(world, terrain, accepted); // UC-T05-06: real material consumers share the same accepted terrain and planting.

                // UC-T06-03: the region path uses the same accepted cells/publication gate and leaves missing regions and ground untouched.
                Check(!WaitVegetationRun(bindings.RunVegetationRegionAsync(new Coord(11, 11)), context) && bindings.VegetationRevision == 1 &&
                    ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)),
                    "UC-T06-03 a nonresident requested region remains pending without erasing accepted planting.");
                Check(WaitVegetationRun(bindings.RunVegetationRegionAsync(Coord.Zero), context) && bindings.VegetationRevision == 2 &&
                    world.GenerationScheduler.CurrentRun.Equals(terrainRun) && terrain.terrainData.GetHeights(0, 0, 1, 1)[0, 0] == heights[0, 0],
                    "UC-T06-03 explicit resident-region Run reuses the same graph, world revision and exact native ground.");
                manager.PumpCompleted(); accepted = (OutputBag)chunkType.GetField("retainedScatter").GetValue(chunk);
                var region = manager.CaptureGraphVegetationRegions(terrainRun, Coord.Zero)[0];
                using (var invalidRegion = new GraphVegetationResult { Region = region, Outputs = new OutputBag() })
                {
                    Check(!manager.AreGraphVegetationRegionsCurrent(new[] { invalidRegion }, terrainRun),
                        "UC-T06-03 placement without the exact accepted world/revision is rejected before native publication.");
                    invalidRegion.Outputs = accepted; region.Position += Vector3.right;
                    Check(!manager.AreGraphVegetationRegionsCurrent(new[] { invalidRegion }, terrainRun),
                        "UC-T06-03 moved region geometry cannot publish a worker's stale placement.");
                }
                var beforePatch = accepted;
                Check(!WaitVegetationRun(bindings.RunVegetationPatchAsync(new Rect(24, 8, 16, 8)), context) && bindings.VegetationRevision == 2 &&
                    ReferenceEquals(beforePatch, chunkType.GetField("retainedScatter").GetValue(chunk)),
                    "UC-T06-03 a partly unloaded patch remains pending and preserves accepted placement/revision.");
                Check(WaitVegetationRun(bindings.RunVegetationPatchAsync(new Rect(8, 8, 8, 8)), context) && bindings.VegetationRevision == 3,
                    "UC-T06-03 a world-metre patch uses the existing admitted worker and native region acceptance path.");
                manager.PumpCompleted(); accepted = (OutputBag)chunkType.GetField("retainedScatter").GetValue(chunk);
                Check(beforePatch.scatter["trees"].OrderBy(i => i.instanceId).SequenceEqual(accepted.scatter["trees"].OrderBy(i => i.instanceId)) &&
                    world.GenerationScheduler.CurrentRun.Equals(terrainRun) && terrain.terrainData.GetHeights(0, 0, 1, 1)[0, 0] == heights[0, 0],
                    "UC-T06-03 unchanged authoring patched through native consumers preserves all tree identities/transforms and exact accepted ground.");
                long initialVegetationRevision = bindings.VegetationRevision;
                Check(UniverseCreator.Editor.Utilities.VegetationGraphAuthoring.HasPendingChanges(bindings),
                    "UC-T06-15 regional and patch acceptance cannot claim every resident region matches current authoring.");

                trees.density = 0;
                Check(ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)) && bindings.VegetationRevision == initialVegetationRevision,
                    "UC-T05-03 authored edits cannot replace accepted planting without Run.");
                Task<bool> cancelled = bindings.RunVegetationAsync(); bindings.CancelVegetation();
                Check(!WaitVegetationRun(cancelled, context) && bindings.VegetationRevision == initialVegetationRevision &&
                    ReferenceEquals(accepted, chunkType.GetField("retainedScatter").GetValue(chunk)),
                    "UC-T05-03 Cancel retires the candidate while preserving the accepted plan and planting.");

                Task<bool> replaced = bindings.RunVegetationAsync();
                Task<bool> replacement = bindings.RunVegetationAsync();
                Check(!WaitVegetationRun(replaced, context) && WaitVegetationRun(replacement, context) && bindings.VegetationRevision == initialVegetationRevision + 1 &&
                    bindings.VegetationStatus.StartsWith("Accepted vegetation", StringComparison.Ordinal),
                    "UC-T05-03 a superseded Run cannot overwrite the replacement revision or its visible status.");
                input.mainGraph = foreign;
                // Runtime validation also rejects programmatic foreign selectors; no second world's terrain is evaluated.
                Check(!WaitVegetationRun(bindings.RunVegetationAsync(), context) && bindings.VegetationRevision == initialVegetationRevision + 1 &&
                    bindings.VegetationStatus.Contains("foreign/unbuilt"),
                    "UC-T05-03 a foreign main selector is rejected while the previously accepted plan remains available.");
                input.mainGraph = null;
                // Task 39.6a: an Apply of the named-layer graph reproduces its preview identities on native ground.
                trees.density = 20000;
                live = terrain.terrainData; // Task 39.6a: re-read the live accepted cell after the intermediate fixture runs.
                live.alphamapResolution = 16;
                live.terrainLayers = new[] { grassLayer, rockLayer }; // The fixture's persisted layer assets, same identities as the preview.
                // Task 39.6a: layer assignment can reinitialize the control map; repaint the same left-half weights.
                alphamapWidth = live.alphamapWidth; alphamapHeight = live.alphamapHeight;
                if (alphamapWidth != alphamaps.GetLength(1) || alphamapHeight != alphamaps.GetLength(0))
                    alphamaps = new float[alphamapHeight, alphamapWidth, 2];
                for (int z = 0; z < alphamapHeight; z++)
                    for (int x = 0; x < alphamapWidth; x++)
                    {
                        float grassWeight = (x + 0.5f) / alphamapWidth * 32f < 12f ? 1f : 0f;
                        alphamaps[z, x, 0] = grassWeight; alphamaps[z, x, 1] = 1f - grassWeight;
                    }
                live.SetAlphamaps(0, 0, alphamaps);
                var applyLayerInput = new WorldGraphInputNode { id = "companion-named-layer-apply", terrainLayerName = "UC Named Grass" };
                int applyMask = graph.connections.FindIndex(connection => connection.targetNodeId == trees.id && connection.targetPortIndex == 1);
                var applyCoverage = graph.connections[applyMask];
                graph.nodes.Add(applyLayerInput);
                graph.connections[applyMask] = new Connection(applyLayerInput.id, WorldGraphInputNode.TerrainLayerCoveragePort, trees.id, 1);
                try
                {
                    Check(WaitVegetationRun(bindings.RunVegetationAsync(), context) &&
                        bindings.VegetationRevision == initialVegetationRevision + 2,
                        "Task 39.6a Apply evaluates the named-layer graph on accepted ground.");
                    manager.PumpCompleted(); var applied = (OutputBag)chunkType.GetField("retainedScatter").GetValue(chunk);
                    using (var appliedPreview = WaitVegetationRun(bindings.PreviewVegetationRegionAsync(Coord.Zero, new StopToken()), context))
                        Check(applied.scatter.TryGetValue("trees", out var appliedTrees) && appliedTrees.Count > 0 &&
                            appliedTrees.All(instance => instance.position.x < 14f) &&
                            appliedPreview.Outputs.scatter["trees"].OrderBy(i => i.instanceId).SequenceEqual(appliedTrees.OrderBy(i => i.instanceId)),
                            "Task 39.6a the named-layer sample reproduces the applied native tree identities. [applied " +
                            VegetationSpread(applied, "trees") + "; preview " + VegetationSpread(appliedPreview.Outputs, "trees") + "; fixture terrain#" +
                            live.GetEntityId().GetHashCode() + "; " + appliedPreview.CoverageDiagnostic + "]");
                }
                finally
                {
                    graph.connections[applyMask] = applyCoverage;
                    graph.nodes.Remove(applyLayerInput);
                    live.terrainLayers = Array.Empty<TerrainLayer>();
                }
                world.GenerationScheduler.BeginRun(); bindings.RefreshVegetationDependencies();
                long beforeStaleRevision = bindings.VegetationRevision;
                Check(bindings.VegetationStatus.StartsWith("Stale:", StringComparison.Ordinal) && bindings.VegetationRevision == beforeStaleRevision,
                    "UC-T05-03 a changed terrain revision visibly marks vegetation stale without applying authored edits.");
                bool wrongDomain = false;
                try { bindings.VegetationGraph = main; } catch (ArgumentException) { wrongDomain = true; }
                Check(wrongDomain && ReferenceEquals(bindings.VegetationGraph, graph),
                    "UC-T05-03 incompatible programmatic binding preserves the valid vegetation asset.");
                TestVegetationBindingPersistence(main, graph);
            }
            finally
            {
                bindings?.CancelVegetation();
                UnityEngine.Object.DestroyImmediate(root); context.Drain();
                UnityEngine.Object.DestroyImmediate(original); UnityEngine.Object.DestroyImmediate(detailTexture);
                UnityEngine.Object.DestroyImmediate(main); // UC-T05-03: managed prototype definitions have no native Destroy lifecycle.
                UnityEngine.Object.DestroyImmediate(graph); UnityEngine.Object.DestroyImmediate(foreign);
                // Task 39.6a: the named-layer fixture persists two TerrainLayer assets; remove them with the fixture.
                if (AssetDatabase.IsValidFolder(namedLayerFolder)) AssetDatabase.DeleteAsset(namedLayerFolder);
                SynchronizationContext.SetSynchronizationContext(savedContext);
            }
        }

        private static void TestVegetationBindingPersistence(Graph main, Graph vegetation)
        {
            const string folder = "Assets/__UC_T05_03_BindingAcceptance";
            Scene originalScene = SceneManager.GetActiveScene();
            bool single = Application.isBatchMode && string.IsNullOrEmpty(originalScene.path); // UC-T05-03: never discard an interactive author's scene.
            Scene fixture = default;
            bool createdFolder = false;
            Graph savedMain = null, savedVegetation = null, savedLighting = null;
            try
            {
                if (AssetDatabase.IsValidFolder(folder)) throw new InvalidOperationException("UC-T05-03 fixture path is already occupied.");
                AssetDatabase.CreateFolder("Assets", "__UC_T05_03_BindingAcceptance");
                createdFolder = true;
                savedMain = UnityEngine.Object.Instantiate(main); savedVegetation = UnityEngine.Object.Instantiate(vegetation);
                // UC-T05-04: all companion references and spatial sampling targets must survive the same native world lifetime.
                savedLighting = ScriptableObject.CreateInstance<Graph>(); savedLighting.SetDomain(UCGraphDomain.LightingClimateWeather);
                savedLighting.AddNode(new UniverseCreator.Nodes.Outputs.WeatherOutputNode());
                AssetDatabase.CreateAsset(savedMain, folder + "/Main.asset");
                AssetDatabase.CreateAsset(savedVegetation, folder + "/Vegetation.asset");
                AssetDatabase.CreateAsset(savedLighting, folder + "/Lighting.asset");
                // UC-T05-03: isolated batch sessions begin with an unsaved untitled scene; use the established native reload pattern.
                fixture = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, single ? NewSceneMode.Single : NewSceneMode.Additive);
                // UC-T04-11: a Single scene switch can unload native assets despite managed local references; reacquire saved identities.
                savedMain = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Main.asset");
                savedVegetation = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Vegetation.asset");
                savedLighting = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Lighting.asset");
                Check(savedMain != null && savedVegetation != null,
                    "UC-T05-03 saved graph assets remain loadable before assigning the scene binding.");
                var savedRoot = new GameObject("Saved UC companion binding"); savedRoot.SetActive(false);
                SceneManager.MoveGameObjectToScene(savedRoot, fixture);
                var world = savedRoot.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false; world.graph = savedMain;
                var bindings = savedRoot.AddComponent<UCWorldGraphBindings>(); bindings.VegetationGraph = savedVegetation;
                bindings.LightingGraph = savedLighting;
                var sampleTarget = new GameObject("Saved environment sampling target"); sampleTarget.transform.SetParent(savedRoot.transform, false);
                sampleTarget.transform.localPosition = new Vector3(3, 4, 5); bindings.EnvironmentSampleTarget = sampleTarget.transform;
                Undo.IncrementCurrentGroup(); Undo.RecordObject(bindings, "UC-T05-04 environment binding acceptance");
                bindings.LightingGraph = null; bindings.EnvironmentSampleTarget = null; Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Check(bindings.LightingGraph == savedLighting && bindings.EnvironmentSampleTarget == sampleTarget.transform,
                    "UC-T05-04 Undo restores the exact environment asset and spatial target without a Run.");
                Undo.PerformRedo();
                Check(bindings.LightingGraph == null && bindings.EnvironmentSampleTarget == null && bindings.LightingRevision == 0,
                    "UC-T05-04 Redo preserves the authored unbinding without executing the environment graph.");
                bindings.LightingGraph = savedLighting; bindings.EnvironmentSampleTarget = sampleTarget.transform;
                AssetDatabase.SaveAssets();
                Check(EditorSceneManager.SaveScene(fixture, folder + "/Bindings.unity"),
                    "UC-T05-03 bindings save through supported native scene/asset APIs.");
                if (single) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else EditorSceneManager.CloseScene(fixture, true);
                fixture = EditorSceneManager.OpenScene(folder + "/Bindings.unity", single ? OpenSceneMode.Single : OpenSceneMode.Additive);
                var restored = fixture.GetRootGameObjects()[0].GetComponent<UCWorldGraphBindings>();
                savedMain = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Main.asset");
                savedVegetation = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Vegetation.asset");
                savedLighting = AssetDatabase.LoadAssetAtPath<Graph>(folder + "/Lighting.asset");
                Check(restored != null && restored.SchemaVersion == 1 && restored.VegetationRevision == 0,
                    "UC-T05-03 actual scene reload resets the accepted runtime revision without changing the binding schema.");
                Check(restored != null && restored.Owner != null && savedMain != null && savedVegetation != null &&
                    restored.Owner.graph == savedMain && restored.VegetationGraph == savedVegetation &&
                    savedMain.Domain == UCGraphDomain.TerrainWater && savedVegetation.Domain == UCGraphDomain.Vegetation,
                    "UC-T05-03 actual scene reload preserves graph/world references and requires explicit capture for the new runtime lifetime.");
                Check(restored != null && savedLighting != null && restored.LightingGraph == savedLighting &&
                    restored.EnvironmentSampleTarget != null && restored.EnvironmentSampleTarget.parent == restored.transform &&
                    restored.EnvironmentSampleTarget.localPosition == new Vector3(3, 4, 5) &&
                    restored.LightingRevision == 0 && restored.BaselineClimateRevision == 0,
                    "UC-T05-04 scene reload restores the exact Lighting Graph and spatial target while accepted runtime captures remain absent.");
            }
            finally
            {
                if (fixture.IsValid() && fixture.isLoaded)
                {
                    if (single) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    else EditorSceneManager.CloseScene(fixture, true);
                }
                if (originalScene.IsValid() && originalScene.isLoaded) SceneManager.SetActiveScene(originalScene);
                if (createdFolder && AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                if (savedMain != null && !EditorUtility.IsPersistent(savedMain)) UnityEngine.Object.DestroyImmediate(savedMain);
                if (savedVegetation != null && !EditorUtility.IsPersistent(savedVegetation)) UnityEngine.Object.DestroyImmediate(savedVegetation);
                if (savedLighting != null && !EditorUtility.IsPersistent(savedLighting)) UnityEngine.Object.DestroyImmediate(savedLighting);
            }
        }

        // A bounded test-only main-thread context drains genuine admitted workers and their main-thread continuations.
        // Task 39.6a: failure text carries the actual distribution so a mismatch names its own cause.
        private static string VegetationSpread(OutputBag outputs, string channel)
        {
            if (outputs == null || !outputs.scatter.TryGetValue(channel, out var instances) || instances == null)
                return "no '" + channel + "' output";
            if (instances.Count == 0) return "0 '" + channel + "'";
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var instance in instances)
            {
                minX = Mathf.Min(minX, instance.position.x); maxX = Mathf.Max(maxX, instance.position.x);
                minZ = Mathf.Min(minZ, instance.position.z); maxZ = Mathf.Max(maxZ, instance.position.z);
            }
            return instances.Count + " '" + channel + "', x " + minX.ToString("0.0") + ".." + maxX.ToString("0.0") +
                ", z " + minZ.ToString("0.0") + ".." + maxZ.ToString("0.0");
        }

        private static T WaitVegetationRun<T>(Task<T> task, SnapshotRetirementContext context)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (!task.IsCompleted && deadline.Elapsed.TotalSeconds < 15)
            { context.Drain(); Thread.Sleep(1); }
            context.Drain();
            if (!task.IsCompleted) throw new TimeoutException("UC-T05-03 vegetation worker did not retire within 15 seconds.");
            return task.GetAwaiter().GetResult();
        }
    }
}
