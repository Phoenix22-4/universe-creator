// UC-T03-11: production terrain-only regeneration and native scene reload, with contract-specific diagnostics.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Modifiers;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Selectors;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
#if UNITY_EDITOR_WIN
        // T09-07: Let a linked terrain provider exercise the actual bake without a dependency on its assembly.
        private static async Task RunConnectedTerrainFixture(float groundHeight, Action<MonoBehaviour, int> beforeBake,
            Action<int, Terrain[], long> afterBake)
        {
            const float verticalRange = 32f;
            const int side = 2;
            var root = new GameObject("UC connected pavement fixture") { hideFlags = HideFlags.DontSave };
            root.SetActive(false);
            var graph = ScriptableObject.CreateInstance<Graph>();
            ChunkManager manager = null;
            try
            {
                graph.nodes.AddRange(new Generator[]
                {
                    new ConstantNode { id = "ground", value = groundHeight / verticalRange },
                    new ThermalErosionNode { id = "thermal", iterations = 1, relax = 0f },
                    new HeightOutputNode { id = "height", heightScale = verticalRange, floorStrength = 0f,
                        continentalRiseStrength = 0f }
                });
                graph.AddConnection(new Connection("ground", 0, "thermal", 0));
                graph.AddConnection(new Connection("thermal", 0, "height", 0));

                var world = root.AddComponent<UniverseCreatorObject>();
                world.enabled = false;
                world.autoRegenerate = false;
                world.captureManualEditsOnRegenerate = false;
                world.graph = graph;
                world.worldSizeKm = 1.024f;
                world.chunkSizeMeters = 512f;
                world.maxHeightMeters = verticalRange;
                world.resolution = 513;
                world.maxConcurrentChunks = 1;
                world.generateCollider = true;
                world.ValidateSettings();
                var host = new GameObject("ChunkManager");
                host.transform.SetParent(root.transform, false);
                manager = host.AddComponent<ChunkManager>();
                // T09-07: Leave the provider discoverable after the linked editor refreshes the scene hierarchy.
                manager.Initialize(world);
                root.SetActive(true);

                for (int pass = 0; pass < 3; pass++)
                {
                    world.useNativeThermalErosion = pass == 1;
                    // The chunk manager exposes the provider contract used by linked road tools.
                    beforeBake(manager, pass);
                    long nativeStart = ThermalErosionNative.AcceptedPasses;
                    if (!world.RebuildChunks()) throw new InvalidOperationException("The connected terrain rebuild was refused.");
                    var run = world.GenerationScheduler.CurrentRun;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    do
                    {
                        world.PumpChunks();
                        if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic))
                            throw new InvalidOperationException(manager.ReadinessDiagnostic);
                        if (timer.Elapsed.TotalSeconds >= 120)
                            throw new TimeoutException("The connected terrain rebuild did not settle.");
                        await Task.Delay(10);
                    }
                    while (manager.IsRebuildingAll || manager.HasWork);

                    var tiles = new Terrain[side * side];
                    for (int z = 0; z < side; z++)
                    for (int x = 0; x < side; x++)
                    {
                        var position = new Vector3((x - .5f) * 512f, 0f, (z - .5f) * 512f);
                        if (!manager.TryGetAcceptedTerrainAt(position, out Terrain tile, out var state) || !state.Ready
                            || !state.AcceptedRun.Equals(run))
                            throw new InvalidOperationException($"The connected rebuild did not accept terrain cell ({x}, {z}).");
                        tiles[z * side + x] = tile;
                    }
                    afterBake(pass, tiles, ThermalErosionNative.AcceptedPasses - nativeStart);
                }
            }
            finally
            {
                if (manager != null) manager.CancelAll();
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(graph);
            }
        }
#endif

        /// <summary>Runs the complete Topic 3 numerical/native terrain regression groups in an isolated batch process.</summary>
        /// <remarks>Reports each contract group's exceptions as failures and exits zero only when every group passes.
        /// Scene/domain reload and visual/device acceptance use their separate gates.</remarks>
        /// <exception cref="InvalidOperationException">Called outside Unity batch mode.</exception>
        public static void RunTerrainRiverBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Terrain/river acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            var groups = new (string id, Action run)[] {
                ("UC-T03-01 lake-footprint production", TestRiverNetworkNodeCarvesTheTerrain),
                ("UC-T03-01/02", TestLowlandTrenchProduction), ("UC-T03-03", TestGroundNodeContracts),
                ("UC-T03-04", TestBoundedRiverSearch), ("UC-T03-05", TestRiverHierarchyTargets),
                ("UC-T03-06", TestDirectedRiverOutlets), ("UC-T03-07", TestLakeOutletSources),
                ("UC-T03-08", TestLakeDistributionScaling), ("UC-T03-09", TestCommittedRiverProfiles),
                ("UC-T03-10", TestFinalGroundComposition), ("UC-T03-11", TestTerrainRiverRegeneration),
                ("UC-T08-15", TestWaterRepairContracts),
                ("Task 37 underwater camera scope", TestUnderwaterCameraScope),
                ("UC-T08-15 native lake retries", TestSpawnerPlacesRealWaterObjects),
                ("Task 37 graph lake placement", TestGraphLakeSettlement),
                ("UC-T08-15 network confluences", TestRiverNetworkExtractsConfluencesAndMouth),
                ("UC-T08-15 manual course", TestRiverCourseInputMaskWire),
                ("UC-T08-15 saved sculpted river", TestManualRiverCourseOwnership),
                ("UC-T08-15 manual descending beds", TestRiverBedUphillCourseStillDescends),
                ("UC-T08-15 channel carve", TestRiverCarveCutsDescendingChannel),
                ("UC-T08-15 mouths", TestRiverMouthBlendsToWaterSurface),
                ("UC-T08-15 fill", TestRiverFillWetsChannelNotBank) };
            foreach (var group in groups)
                try { group.run(); }
                catch (Exception error) { Check(false, group.id + " terrain/river contract exception: " + error); }
            ExitTerrainRiverGate();
        }

        private static void TestUnderwaterCameraScope()
        {
            var fixture = new GameObject("UC underwater view fixture");
            int strengthId = Shader.PropertyToID("_UCUnderwaterOn");
            int tintId = Shader.PropertyToID("_UCUnderwaterColor");
            int parametersId = Shader.PropertyToID("_UCUnderwaterParams");
            int depthId = Shader.PropertyToID("_UCWaterDepthAvailable");
            int opaqueId = Shader.PropertyToID("_UCWaterOpaqueAvailable");
            float incomingStrength = Shader.GetGlobalFloat(strengthId);
            Color incomingTint = Shader.GetGlobalColor(tintId);
            float incomingDepth = Shader.GetGlobalFloat(depthId), incomingOpaque = Shader.GetGlobalFloat(opaqueId);
            var wetCamera = new GameObject("Submerged camera", typeof(Camera)).GetComponent<Camera>();
            var dryCamera = new GameObject("Dry camera", typeof(Camera)).GetComponent<Camera>();
            wetCamera.transform.SetParent(fixture.transform);
            dryCamera.transform.SetParent(fixture.transform);
            try
            {
                var volume = fixture.AddComponent<UCWaterVolume>();
                const float surface = 500f;
                var centre = new Vector3(8192f, surface, 8192f);
                volume.surfaceLevel = surface;
                // Task 37: isolate the immersion fade from the default animated surface.
                volume.surface.waveHeight = 0f;
                volume.maxDepth = 30f;
                volume.worldBounds = UCWaterVolume.ExtendDown(new Bounds(centre, new Vector3(50f, 0f, 50f)), volume.maxDepth);
                volume.underwaterColor = new Color(0.08f, 0.24f, 0.4f);
                volume.underwaterBrightness = 1f;
                var view = wetCamera.gameObject.AddComponent<UCUnderwaterView>();
                view.evaluateInEditor = true;
                view.crossFadeMetres = 0.5f;
                wetCamera.transform.position = centre - Vector3.up * 0.25f;
                dryCamera.transform.position = centre + Vector3.up * 2f;
                UCUnderwaterView.BeginCameraView(wetCamera, true, true);
                try
                {
                    CheckWithin(Shader.GetGlobalFloat(strengthId), 0.5f, 0.01f, "Task 37 shallow camera fades into its water.");
                    Check(Shader.GetGlobalColor(tintId) == volume.underwaterColor && Shader.GetGlobalVector(parametersId).z == surface &&
                          ReferenceEquals(view.Volume, volume), "Task 37 underwater camera uses the sampled body's colour and level.");
                    UCUnderwaterView.BeginCameraView(dryCamera, false, false);
                    try
                    {
                        CheckClose(Shader.GetGlobalFloat(strengthId), 0f, "Task 37 a nested dry view does not inherit the water tint.");
                        Check(Shader.GetGlobalFloat(depthId) == 0f && Shader.GetGlobalFloat(opaqueId) == 0f,
                            "Task 37 a nested view uses its own water texture availability.");
                    }
                    finally { UCUnderwaterView.EndCameraView(dryCamera); }
                    CheckWithin(Shader.GetGlobalFloat(strengthId), 0.5f, 0.01f, "Task 37 the submerged view regains its tint after a nested view.");
                    Check(Shader.GetGlobalFloat(depthId) == 1f && Shader.GetGlobalFloat(opaqueId) == 1f,
                        "Task 37 the submerged view regains access to its render textures after a nested view.");
                }
                finally { UCUnderwaterView.EndCameraView(wetCamera); }
                Check(Shader.GetGlobalFloat(strengthId) == incomingStrength && Shader.GetGlobalColor(tintId) == incomingTint &&
                      Shader.GetGlobalFloat(depthId) == incomingDepth && Shader.GetGlobalFloat(opaqueId) == incomingOpaque,
                    "Task 37 underwater render restores the caller's shader state.");

                wetCamera.transform.position = dryCamera.transform.position;
                UCUnderwaterView.BeginCameraView(wetCamera, true, true);
                try { Check(!view.IsSubmerged && Shader.GetGlobalFloat(strengthId) == 0f, "Task 37 surfacing clears the underwater tint on the next draw."); }
                finally { UCUnderwaterView.EndCameraView(wetCamera); }
            }
            finally { UnityEngine.Object.DestroyImmediate(fixture); Shader.SetGlobalFloat(strengthId, incomingStrength); }
        }

        private static Graph TerrainRiverGateGraph()
        {
            var graph = ScriptableObject.CreateInstance<Graph>();
            graph.nodes.AddRange(new Generator[] {
                new LowlandTrenchGround { id = "gate-ground" },
                new RiverNetworkNode { id = "gate-river", seaLevel = 0.35f, solveResolution = 64,
                    channelInitiationFraction = 0.001f, slopeAreaThreshold = 0, trunkChannelWidthMetres = 32, autoTrunkWidth = false },
                new HeightOutputNode { id = "gate-height", seaLevel = 0.35f, heightScale = 600 } });
            graph.AddConnection(new Connection("gate-ground", 0, "gate-river", 0));
            graph.AddConnection(new Connection("gate-river", 0, "gate-height", 0));
            return graph;
        }

        private static void TestTerrainRiverRegeneration()
        {
            var root = new GameObject("UC terrain-only regeneration owner"); root.SetActive(false);
            Graph graph = TerrainRiverGateGraph();
            try { var world = root.AddComponent<UniverseCreatorObject>(); world.graph = graph; CheckTerrainRiverRegeneration(world, null); }
            finally { UnityEngine.Object.DestroyImmediate(root); UnityEngine.Object.DestroyImmediate(graph); }
        }

        // Task 37: exercise the same RebuildChunks entry and settlement queue as the Inspector.
        private static void TestGraphLakeSettlement() => TestGraphLakeSettlementAsync(null).GetAwaiter().GetResult();

        /// <summary>Verifies graph-selected lake and ocean publication after a disk-backed rebuild in isolated Unity batch mode.</summary>
        /// <exception cref="InvalidOperationException">Called outside batch mode.</exception>
        public static async void RunArchiveLakeSettlementBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Archive lake acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            string archiveRoot = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp",
                "UCArchiveLake_" + Guid.NewGuid().ToString("N"));
            try
            {
                TestCompactArchiveGround();
                await TestGraphLakeSettlementAsync(archiveRoot);
                await TestBoundedArchiveCommitAsync(Path.Combine(archiveRoot, "Bounded"));
            }
            catch (Exception error) { Check(false, "Task 37 archive graph lake exception: " + error); }
            ExitTerrainRiverGate();
        }

        private static void TestCompactArchiveGround()
        {
            const int rows = 65, columns = 67;
            var bounds = new Rect(-130f, 205f, 660f, 640f);
            var heights = new float[rows, columns];
            var relief = new float[rows, columns];
            var surface = new bool[rows - 1, columns - 1];
            var biomes = new Matrix(new CoordRect(13, -7, columns, rows))
            {
                worldPos = new Vector3(bounds.xMin, 0f, bounds.yMin),
                worldSize = new Vector3(bounds.width, 1f, bounds.height)
            };
            for (int z = 0; z < rows; z++)
            for (int x = 0; x < columns; x++)
            {
                heights[z, x] = 0.3f + (x * 13 - z * 7) * 0.00007f;
                relief[z, x] = x > 3 && x < 8 ? (x - 4) * 0.001f : 0f;
                biomes.arr[z * columns + x] = UniverseCreator.Ecology.WhittakerBiome.Encode(x < 4 ? 1 : 0);
                if (z < rows - 1 && x < columns - 1) surface[z, x] = x != 21 || z != 5;
            }

            var ground = new RiverChannelSnapshot(new GenerationRunId(Guid.NewGuid(), 1), "compact fixture", bounds,
                Array.Empty<ChannelGraphPublication>(), heights, -12f, 600f, surface, relief, biomes);
            var compact = ground.CompactArchiveGround();
            bool matching = true;
            for (int z = 0; z < rows; z++)
            for (int x = 0; x < columns; x++)
            {
                float wx = bounds.xMin + x * 10f + (x < columns - 1 ? 3f : 0f);
                float wz = bounds.yMin + z * 10f + (z < rows - 1 ? 4f : 0f);
                bool denseGround = ground.TryGround(wx, wz, out float a);
                bool packedGround = compact.TryGround(wx, wz, out float b);
                matching &= denseGround == packedGround && a == b && ground.GroundNormal(wx, wz).Equals(compact.GroundNormal(wx, wz));
                matching &= ground.TryRelief(wx, wz, out a) && compact.TryRelief(wx, wz, out b) && a == b;
                matching &= ground.TryBiomeMembership(wx, wz, 1, out a) && compact.TryBiomeMembership(wx, wz, 1, out b) && a == b;
            }
            Check(matching && compact.GroundVersion == ground.GroundVersion,
                "Task 37 packing preserves exact heights, normals, relief, biomes, holes and the accepted version.");
            Check(compact.ArchiveGridBytes < ground.ArchiveGridBytes / 2,
                $"Task 37 smooth and sparse query grids pack below half size ({compact.ArchiveGridBytes}/{ground.ArchiveGridBytes} bytes).");
            heights[0, 0] = 0.65f;
            var replaced = compact.WithArchivedHeights(heights);
            Check(replaced.GroundVersion != compact.GroundVersion &&
                replaced.TryGround(bounds.xMin, bounds.yMin, out float updated) && Mathf.Abs(updated - 378f) < 0.001f &&
                compact.TryGround(bounds.xMin, bounds.yMin, out float prior) && Mathf.Abs(prior - 168f) < 0.001f &&
                !replaced.TryGround(bounds.xMin + 213f, bounds.yMin + 54f, out _),
                "Task 37 archived seam revisions replace only changed heights and keep the previously published query immutable.");
        }

        // UC repair 37: exercise automated native retirement in the same commit pump as a full rebuild.
        private static async Task TestBoundedArchiveCommitAsync(string archiveRoot)
        {
            const int samples = 513;
            var root = new GameObject("UC bounded archive commit") { hideFlags = HideFlags.DontSave };
            root.SetActive(false);
            var graph = ScriptableObject.CreateInstance<Graph>();
            // Keep the witness above the continental-rise floor in both revisions.
            var ground = new LowlandTrenchGround { id = "ground", groundOffset = 0.25f };
            graph.nodes.Add(ground);
            graph.nodes.Add(new HeightOutputNode { id = "height", heightScale = 600 });
            graph.AddConnection(new Connection("ground", 0, "height", 0));
            ChunkManager manager = null;
            try
            {
                var world = root.AddComponent<UniverseCreatorObject>();
                world.enabled = false;
                world.autoRegenerate = false;
                world.graph = graph;
                world.worldSizeKm = 2f;
                world.chunkSizeMeters = 1000f;
                world.chunkCountPerSide = 2;
                world.resolution = samples;
                world.maxHeightMeters = 600f;
                world.residentWindowPerSide = 1;
                world.bufferRingWidth = 0;
                world.maxConcurrentChunks = 1;
                world.generateCollider = true;
                bool defaultPreview = world.showWireframePreview;
                world.showWireframePreview = false;
                var host = new GameObject("ChunkManager");
                host.transform.SetParent(root.transform, false);
                manager = host.AddComponent<ChunkManager>();
                manager.enabled = false;
                manager.Initialize(world);
                var focus = new GameObject("Archive fixture focus").transform;
                focus.SetParent(root.transform, false);
                focus.localPosition = new Vector3(-500f, 0f, -500f);
                manager.focus = focus;
                root.SetActive(true);

                // UC repair 37: a rebuilt west cell owns the shared edge. It must leave
                // the old east surface alone until that cell's candidate commits.
                bool sawOptedOutPreview = false;
                manager.RebuildAll();
                await PumpBoundedArchiveFixtureAsync(manager, () => sawOptedOutPreview |= manager.SceneWireframeCount > 0);
                Check(!sawOptedOutPreview, "Task 37 an opted-out world does not register a Scene wireframe during a rebuild.");
                world.showWireframePreview = defaultPreview;
                bool foundWest = manager.TryGetAcceptedTerrainAt(focus.position, out var west, out _);
                bool foundEast = manager.TryGetAcceptedTerrainAt(focus.position + Vector3.right * 1000f, out var east, out _);
                if (!foundWest || !foundEast) throw new InvalidOperationException("The warm archive fixture could not find its original neighbouring cells.");
                Vector3 westCentre = focus.position, eastCentre = westCentre + Vector3.right * 1000f;
                if (!RiverChannelRegistry.TryGetCommittedSnapshot(world, westCentre.x, westCentre.z, out var originalWestGround) ||
                    !RiverChannelRegistry.TryGetCommittedSnapshot(world, eastCentre.x, eastCentre.z, out var originalEastGround) ||
                    !originalWestGround.TryGround(westCentre.x, westCentre.z, out float westGroundHeight) ||
                    !originalEastGround.TryGround(eastCentre.x, eastCentre.z, out float eastGroundHeight))
                    throw new InvalidOperationException("The warm archive fixture could not find the original ground publications.");
                TerrainData originalWest = west.terrainData, originalEast = east.terrainData;
                float oldEdge = originalEast.GetHeight(0, samples / 2);
                var originalWestId = originalWest.GetEntityId();
                var originalEastId = originalEast.GetEntityId();
                const int sculptSample = samples / 4;
                originalWest.SetHeights(sculptSample, sculptSample, new float[,] { { 0.81f } });
                originalWest.SetHoles(sculptSample, sculptSample, new bool[,] { { false } });
                float sculptedHeight = originalWest.GetHeight(sculptSample, sculptSample);

                // UC repair 37: cancel only after the candidate replaces the visible
                // cell and writes and retires the outer cell it also replaced.
                ground.groundOffset += 0.15f;
                manager.RebuildAll(default, archiveRoot, boundArchiveNative: true);
                bool cancelledAfterReplacement = false;
                bool sawSculptPreview = false;
                RiverChannelSnapshot cancelledGround = null;
                TerrainData cancelledWest = null;
                await PumpBoundedArchiveFixtureAsync(manager, () =>
                {
                    if (!sawSculptPreview && west.terrainData == originalWest &&
                        manager.TryGetSceneWireframe(new Coord(0, 0), out var vertices))
                    {
                        int side = ChunkWireframePreview.Divisions + 1;
                        int sample = ChunkWireframePreview.Divisions / 4;
                        sawSculptPreview = vertices.Count == side * side &&
                            Mathf.Abs(vertices[sample * side + sample].y - sculptedHeight) < 0.01f &&
                            !Array.Exists(manager.GetComponentsInChildren<MeshRenderer>(true), renderer => renderer.name == "WireframePreview");
                    }
                    if (cancelledAfterReplacement || manager.CapturedArchiveCellCount < 2 ||
                        west.terrainData == null || west.terrainData == originalWest || east.terrainData != null) return;
                    cancelledWest = west.terrainData;
                    RiverChannelRegistry.TryGetCommittedSnapshot(world, westCentre.x, westCentre.z, out cancelledGround);
                    cancelledAfterReplacement = true;
                    manager.CancelAll();
                });
                await manager.ArchiveCaptureRetirement;
                Check(sawSculptPreview, "Task 37 the Scene preview follows the previous sculpted surface and stays out of Game view.");
                Check(manager.SceneWireframeCount == 0, "Task 37 cancellation removes all registered Scene wireframes.");
                Check(cancelledAfterReplacement && cancelledWest == null && manager.OpenAcceptedTerrainArchive(out _) == null,
                    "Task 37 cancellation after native retirement destroys the unpublished replacement without publishing it.");
                Check(west.terrainData == originalWest && east.terrainData == originalEast &&
                    Mathf.Abs(west.terrainData.GetHeight(sculptSample, sculptSample) - sculptedHeight) < 0.01f &&
                    !west.terrainData.GetHoles(sculptSample, sculptSample, 1, 1)[0, 0],
                    "Task 37 cancellation restores both original terrains, including sculpted height and holes.");
                var westCollider = west.GetComponent<TerrainCollider>();
                var eastCollider = east.GetComponent<TerrainCollider>();
                Check(westCollider.enabled && westCollider.terrainData == originalWest &&
                    eastCollider.enabled && eastCollider.terrainData == originalEast &&
                    west.rightNeighbor == east && east.leftNeighbor == west,
                    "Task 37 cancellation restores both terrain colliders and shared neighbour links.");
                Check(cancelledGround != null && !cancelledGround.Run.Equals(originalWestGround.Run) &&
                    cancelledGround.OwnerId != originalWestGround.OwnerId &&
                    cancelledGround.TryGround(westCentre.x, westCentre.z, out float candidateHeight) && candidateHeight > westGroundHeight + 20f,
                    "Task 37 the unpublished candidate is queryable while its new ground is visible.");
                Check(cancelledGround != null &&
                    !RiverChannelRegistry.TrySampleGround(cancelledGround.Run.WorldId, westCentre.x, westCentre.z,
                        cancelledGround.Run.Revision, out _, out _) &&
                    !RiverChannelRegistry.TrySampleGround(cancelledGround.Run.WorldId, eastCentre.x, eastCentre.z,
                        cancelledGround.Run.Revision, out _, out _),
                    "Task 37 cancellation withdraws both records of the cancelled revision.");
                // Relinking native neighbours refreshes the ground versions within the restored run.
                bool recoveredWest = RiverChannelRegistry.TryGetCommittedSnapshot(world, westCentre.x, westCentre.z, out var restoredWest);
                bool recoveredEast = RiverChannelRegistry.TryGetCommittedSnapshot(world, eastCentre.x, eastCentre.z, out var restoredEast);
                Check(recoveredWest && recoveredEast &&
                    restoredWest.Run.Equals(originalWestGround.Run) && restoredEast.Run.Equals(originalEastGround.Run) &&
                    restoredWest.OwnerId == originalWestGround.OwnerId && restoredEast.OwnerId == originalEastGround.OwnerId &&
                    ReferenceEquals(restoredWest.Channels, originalWestGround.Channels) && ReferenceEquals(restoredEast.Channels, originalEastGround.Channels),
                    "Task 37 cancellation restores the previous runs, owners and channels for both cells.");
                float holeX = originalWestGround.Bounds.xMin + (sculptSample + 0.5f) * originalWestGround.Bounds.width / (samples - 1);
                float holeZ = originalWestGround.Bounds.yMin + (sculptSample + 0.5f) * originalWestGround.Bounds.height / (samples - 1);
                Check(recoveredWest && recoveredEast &&
                    restoredWest.TryGround(westCentre.x, westCentre.z, out float restoredWestHeight) && Mathf.Abs(restoredWestHeight - westGroundHeight) < 0.01f &&
                    restoredEast.TryGround(eastCentre.x, eastCentre.z, out float restoredEastHeight) && Mathf.Abs(restoredEastHeight - eastGroundHeight) < 0.01f &&
                    !restoredWest.TryGround(holeX, holeZ, out _),
                    "Task 37 restored registry queries see the previous heights and the retained native hole.");

                manager.RebuildAll(default, archiveRoot, boundArchiveNative: true);
                bool retiredWhileGenerating = false;
                bool sawMixedRevisions = false, oldEdgePreserved = true, candidateRaised = true;
                string candidateWestId = null, candidateEastId = null;
                float candidateWestEdge = float.NaN, observedEastEdge = float.NaN;
                string firstReplacement = null;
                await PumpBoundedArchiveFixtureAsync(manager, () =>
                {
                    TerrainData currentWest = west.terrainData, currentEast = east.terrainData;
                    bool westReplaced = currentWest != null && !currentWest.GetEntityId().Equals(originalWestId);
                    bool eastReplaced = currentEast != null && !currentEast.GetEntityId().Equals(originalEastId);
                    if (westReplaced && candidateWestId == null) candidateWestId = currentWest.GetEntityId().ToString();
                    if (eastReplaced && candidateEastId == null) candidateEastId = currentEast.GetEntityId().ToString();
                    if (firstReplacement == null && (westReplaced || eastReplaced))
                        firstReplacement = westReplaced ? (eastReplaced ? "both" : "west") : "east";
                    if (westReplaced && currentEast != null && !eastReplaced)
                    {
                        sawMixedRevisions = true;
                        observedEastEdge = currentEast.GetHeight(0, samples / 2);
                        candidateWestEdge = currentWest.GetHeight(samples - 1, samples / 2);
                        oldEdgePreserved &= Mathf.Abs(observedEastEdge - oldEdge) < 0.01f;
                        candidateRaised &= candidateWestEdge > oldEdge + 20f;
                    }
                    if (manager.IsRebuildingAll && manager.CapturedArchiveCellCount >= 2 &&
                        manager.TryGetChunkReadiness(new Coord(1, 0), out var outer) && !outer.TerrainAccepted)
                        retiredWhileGenerating = true;
                });
                string seamObservation = $"First replacement={firstReplacement ?? "none"}, west data={originalWestId}->{candidateWestId}, " +
                    $"east data={originalEastId}->{candidateEastId}, old east={oldEdge:F3} m, " +
                    $"observed east={observedEastEdge:F3} m, candidate west={candidateWestEdge:F3} m.";
                Console.WriteLine("UC_ARCHIVE_WARM_SEAM " + seamObservation);
                Check(sawMixedRevisions, "Task 37 the warm fixture observes the west candidate beside the old eastern terrain. " + seamObservation);
                if (sawMixedRevisions)
                {
                    Check(oldEdgePreserved, "Task 37 the previous revision's accepted eastern edge keeps its height. " + seamObservation);
                    Check(candidateRaised, "Task 37 the western seam uses the raised candidate ground. " + seamObservation);
                }

                var archive = manager.OpenAcceptedTerrainArchive(out var states);
                Check(retiredWhileGenerating && archive != null && states.Length == 4 && manager.SettledArchiveBytes > 0,
                    "Task 37 outer native terrain retires during generation and all four full-resolution cells are published.");
                Check(!RiverChannelRegistry.TrySampleGround(originalWestGround.Run.WorldId, westCentre.x, westCentre.z,
                        originalWestGround.Run.Revision, out _, out _) &&
                    !RiverChannelRegistry.TrySampleGround(originalEastGround.Run.WorldId, eastCentre.x, eastCentre.z,
                        originalEastGround.Run.Revision, out _, out _),
                    "Task 37 accepting the archive releases both previous ground publications.");
                manager.TryGetChunkReadiness(Coord.Zero, out var focusReadiness);
                var terrain = root.GetComponentsInChildren<Terrain>(true);
                int attached = 0;
                foreach (var holder in terrain) if (holder.terrainData != null) attached++;
                Check(terrain.Length == 4 && attached == 1 && focusReadiness.Ready,
                    "Task 37 a one-cell native window keeps its collider and does not reload outer cells after settlement.");
                using var stream = archive.OpenCell(1, 0);
                var grids = states[1].CreateRebuildGridReader()(stream);
                Check(grids.Heights.Length == samples * samples && grids.Pristine.GetLength(0) == samples,
                    "Task 37 the retired cell preserves all 513 height samples in both native and pristine grids.");
            }
            finally
            {
                if (manager != null)
                {
                    manager.CancelAll();
                    await manager.ArchiveCaptureRetirement;
                }
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(graph);
            }
        }

        private static async Task PumpBoundedArchiveFixtureAsync(ChunkManager manager, Action observe = null)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                manager.PumpCompleted();
                if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic)) throw new InvalidOperationException(manager.ReadinessDiagnostic);
                observe?.Invoke();
                if (timer.Elapsed.TotalSeconds >= 120) throw new TimeoutException("The bounded archive rebuild did not settle.");
                await Task.Delay(10);
            }
            while (manager.IsRebuildingAll || manager.HasWork);
        }

        private static async Task TestGraphLakeSettlementAsync(string archiveRoot)
        {
            var root = new GameObject("UC graph lake settlement") { hideFlags = HideFlags.DontSave };
            root.SetActive(false);
            root.transform.position = new Vector3(1024, 40, 1024);
            var graph = ScriptableObject.CreateInstance<Graph>();
            var spawner = new HydrologyNode { id = "spawner", targetLakeCount = 1,
                generateOcean = true, drainageResolution = 128, seaLevel = 0.36f };
            var fill = new LakeFillNode { id = "fill", drainageResolution = 128, seaLevel = spawner.seaLevel };
            var ground = new LowlandTrenchGround { id = "ground", basinPair = true };
            graph.nodes.AddRange(new Generator[] {
                ground,
                spawner, fill, new LakeBasinNode { id = "basin" },
                new HeightOutputNode { id = "height", heightScale = 600, seaLevel = spawner.seaLevel } });
            graph.AddConnection(new Connection("ground", 0, "spawner", 0));
            graph.AddConnection(new Connection("ground", 0, "fill", 0));
            graph.AddConnection(new Connection("spawner", 0, "fill", 1));
            graph.AddConnection(new Connection("ground", 0, "basin", 0));
            graph.AddConnection(new Connection("fill", 0, "basin", 1));
            graph.AddConnection(new Connection("fill", 2, "basin", 2));
            graph.AddConnection(new Connection("basin", 0, "height", 0));
            ChunkManager manager = null;
            try
            {
                var world = root.AddComponent<UniverseCreatorObject>();
                world.enabled = false;
                world.autoRegenerate = false;
                world.graph = graph;
                world.worldSizeKm = 2.048f;
                world.chunkSizeMeters = 2048f;
                world.maxHeightMeters = 600f;
                world.resolution = 129;
                world.generateCollider = true;
                var host = new GameObject("ChunkManager");
                host.transform.SetParent(root.transform, false);
                manager = host.AddComponent<ChunkManager>();
                manager.enabled = false;
                manager.Initialize(world);
                root.SetActive(true);

                async Task Rebuild()
                {
                    if (!world.RebuildChunks(archiveRoot)) throw new InvalidOperationException("The graph lake rebuild was refused.");
                    var run = world.GenerationScheduler.CurrentRun;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (timer.Elapsed.TotalSeconds < 120)
                    {
                        world.PumpChunks();
                        if (!string.IsNullOrEmpty(manager.ReadinessDiagnostic))
                            throw new InvalidOperationException(manager.ReadinessDiagnostic);
                        if (manager.TryGetChunkReadiness(Coord.Zero, out var state) &&
                            state.AcceptedRun.Equals(run) && state.DependentsReady) return;
                        if (archiveRoot == null) System.Threading.Thread.Sleep(2);
                        else await Task.Delay(10);
                    }
                    throw new TimeoutException("The graph lake rebuild did not settle.");
                }

                await Rebuild();
                var report = manager.GraphLakeReport(spawner.id);
                var waterRoot = world.transform.Find("WaterSystem");
                var lake = waterRoot != null ? waterRoot.Find("Lake 1")?.GetComponent<UCWaterBody>() : null;
                Check(report?.Basins?.Length == 1, "Task 37 one-cell rebuild retains the selected graph basin through native commit.");
                if (report?.Basins?.Length == 1)
                {
                    var basin = report.Basins[0];
                    Check(lake != null && lake.transform.Find(WaterSurfaceChild) != null &&
                        Mathf.Abs(lake.transform.position.x - basin.Floor.x) < 0.02f &&
                        Mathf.Abs(lake.transform.position.z - basin.Floor.z) < 0.02f &&
                        Mathf.Abs(lake.SurfaceWorldY() - basin.SpillMetres) < 0.02f,
                        "Task 37 settled lake has visible water at the selected world position and spill elevation.");
                }

                if (archiveRoot != null)
                {
                    var ocean = waterRoot?.Find("Ocean 1")?.GetComponent<UCWaterBody>();
                    Check(ocean != null && ocean.transform.Find(WaterSurfaceChild) != null,
                        "Task 37 archive settlement also publishes a visible ocean.");
                    Check(manager.SettledArchiveBytes > 0 && manager.OpenAcceptedTerrainArchive(out _) != null,
                        "Task 37 dependent readiness includes durable publication after water settlement.");

                    // Task 37: accepted Terrain holders belong to the world, beside the manager.
                    manager.TryGetAcceptedTerrainAt(root.transform.position, out var terrain, out _);
                    var native = terrain != null ? terrain.terrainData : null;
                    if (native == null || lake == null || ocean?.LastBuild == null)
                        throw new InvalidOperationException("The shoreline fixture requires an accepted cell, lake and ocean.");

                    var nativeOcean = ocean.LastBuild;
                    terrain.terrainData = null;
                    try
                    {
                        await ocean.RebuildArchivedLevelBodyAsync(manager, rebuildDig: false);
                        var savedOcean = ocean.LastBuild;
                        Check(savedOcean != null && savedOcean != nativeOcean &&
                            savedOcean.triangles.Length == nativeOcean.triangles.Length &&
                            savedOcean.shorelineSegmentsLocal.Length == nativeOcean.shorelineSegmentsLocal.Length &&
                            Mathf.Abs(savedOcean.maxDepth - nativeOcean.maxDepth) < 0.02f,
                            "Task 37 the ocean retains native shoreline coverage and depth without resident terrain.");

                        var rotated = new GameObject("UC rotated lake island fixture");
                        rotated.SetActive(false);
                        rotated.transform.SetParent(waterRoot);
                        rotated.transform.SetPositionAndRotation(
                            new Vector3(lake.transform.position.x, lake.SurfaceWorldY(), lake.transform.position.z),
                            Quaternion.Euler(0f, 23f, 0f));
                        var islandLake = rotated.AddComponent<UCWaterBody>();
                        islandLake.buildTrigger = UCWaterBody.BuildTrigger.Manual;
                        islandLake.SetKindOnce(WaterBodyKind.Lake);
                        islandLake.shape = UCWaterBody.ShapeMode.Rectangle;
                        islandLake.bedSource = UCWaterBody.BedSource.Terrain;
                        islandLake.digTerrain = true;
                        islandLake.surfaceOffsetMetres = 0f;
                        islandLake.sizeMetres = new Vector2(440f, 400f);
                        rotated.SetActive(true);
                        await islandLake.RebuildArchivedLevelBodyAsync(manager, rebuildDig: true);
                        var islands = islandLake.CarveLayer?.islandMask;
                        Check(islands != null && Array.Exists(islands, keep => keep) &&
                            Array.Exists(islands, keep => !keep) && islandLake.LastBuild != null &&
                            islandLake.LastBuild.shorelineSegmentsLocal.Length > 0,
                            "Task 37 a rotated lake reads pristine islands and settled shoreline without resident terrain.");
                    }
                    finally { terrain.terrainData = native; }
                    return;
                }

                await Rebuild();
                Check(lake != null && waterRoot.Find("Lake 1") == lake.transform && waterRoot.Find("Lake 2") == null,
                    "Task 37 repeating a graph lake rebuild preserves a matching lake without duplicating it.");

                ground.basinCentreZ += 256f;
                await Rebuild();
                var moved = manager.GraphLakeReport(spawner.id)?.Basins;
                var replacement = waterRoot != null ? waterRoot.Find("Lake 1")?.GetComponent<UCWaterBody>() : null;
                Check(lake == null && replacement != null && report?.Basins?.Length == 1 && moved?.Length == 1 &&
                    Mathf.Abs(moved[0].Floor.z - report.Basins[0].Floor.z) > 100f &&
                    Mathf.Abs(replacement.transform.position.z - moved[0].Floor.z) < 0.02f &&
                    replacement.transform.Find(WaterSurfaceChild) != null,
                    "Task 37 a changed graph replaces a stale lake when the selected count stays the same.");

                spawner.minLakeDepth = 0.9f;
                await Rebuild();
                Check(manager.GraphLakeReport(spawner.id)?.Basins?.Length == 0 &&
                    waterRoot != null && waterRoot.Find("Lake 1") == null && waterRoot.Find("Ocean 1") != null,
                    "Task 37 a graph that now selects zero basins clears old unsaved lakes and retains the ocean.");

                graph.RemoveNode(spawner.id);
                await Rebuild();
                var fillBasins = manager.GraphLakeReport(fill.id)?.Basins;
                var fillLake = waterRoot != null ? waterRoot.Find("Lake 1")?.GetComponent<UCWaterBody>() : null;
                Check(fillBasins?.Length > 0 && fillLake != null && fillLake.transform.Find(WaterSurfaceChild) != null &&
                    Mathf.Abs(fillLake.transform.position.z - fillBasins[0].Floor.z) < 0.02f &&
                    Mathf.Abs(fillLake.SurfaceWorldY() - fillBasins[0].SpillMetres) < 0.02f,
                    "Task 37 a reached Lake Fill without a Spawner places visible water at its selected basin.");

                graph.nodes.Add(new ConstantNode { id = "dry-mask", value = 0f });
                graph.AddConnection(new Connection("dry-mask", 0, fill.id, 1));
                await Rebuild();
                Check(manager.GraphLakeReport(fill.id)?.Basins?.Length == 0 && waterRoot.Find("Lake 1") == null,
                    "Task 37 a zero Lake Fill mask clears the published selection and removes its generated lake.");

                graph.RemoveNode(fill.id);
                graph.RemoveNode("basin");
                graph.AddConnection(new Connection(ground.id, 0, "height", 0));
                spawner.minLakeDepth = 0.002f;
                graph.nodes.Add(spawner);
                graph.AddConnection(new Connection(ground.id, 0, spawner.id, 0));
                await Rebuild();
                Check(manager.GraphLakeReport(spawner.id) == null && waterRoot.Find("Lake 1") == null &&
                    waterRoot.Find("Ocean 1") != null,
                    "Task 37 the native fallback keeps low pans dry after Height Output fills them.");

                ground.basinRimRise = 0.24f;
                await Rebuild();
                var heightOnlyLake = waterRoot.Find("Lake 1")?.GetComponent<UCWaterBody>();
                var lakePosition = heightOnlyLake != null ? heightOnlyLake.transform.position : Vector3.positiveInfinity;
                Check(manager.GraphLakeReport(spawner.id) == null && heightOnlyLake != null &&
                    Mathf.Min(Mathf.Abs(lakePosition.x - 320f), Mathf.Abs(lakePosition.x - 1728f)) < 96f &&
                    Mathf.Abs(lakePosition.z - ground.basinCentreZ) < 96f &&
                    heightOnlyLake.transform.Find(WaterSurfaceChild) != null && waterRoot.Find("Ocean 1") != null,
                    "Task 37 a height-only Spawner finds an inland bowl and places visible water through the native scan.");
            }
            finally
            {
                if (archiveRoot != null && manager != null)
                {
                    manager.CancelAll();
                    await manager.ArchiveCaptureRetirement;
                }
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(graph);
            }
        }

        // UC-T03-11: compare actual graph products and native readback across cold, retained and fresh-run evaluations.
        private static float[,] CheckTerrainRiverRegeneration(UniverseCreatorObject world, float[,] previous, bool preserveGround = false)
        {
            world.maxHeightMeters = 600; world.generateCollider = true;
            Graph graph = world.graph; GraphContentHasher.ComputeHashes(graph); graph.compiledPlan = CompiledGraphPlan.Build(graph);
            TerrainData native = TerrainBuilder.GetOrCreateTerrainData(null, 129, new Vector3(2048, 600, 2048));
            Dictionary<string, RetainedProduct> retained = null; float[,] baseline = previous;
            try
            {
                foreach (string phase in new[] { "Cold", "Retained", "Regenerated" })
                {
                    if (phase != "Retained") world.GenerationScheduler.BeginRun();
                    var tile = new TileData(Coord.Zero, new CoordRect(0, 0, 129, 129), Vector3.zero, new Vector3(2048, 600, 2048), 600);
                    tile.AssignRun(world.GenerationScheduler.CurrentRun); tile.AttachMemory(world.ProductMemory);
                    tile.retained = phase == "Retained" ? retained : new Dictionary<string, RetainedProduct>();
                    try
                    {
                        var evaluator = new GraphEvaluator(graph); evaluator.Evaluate(tile, new StopToken());
                        Check(tile.outputs.heightmap != null && tile.outputs.channelPublications.Length > 0,
                            "UC-T03-11 " + phase + " wired headwaters reach actual Height Output and owned channel publication.");
                        if (tile.outputs.heightmap == null) continue;
                        var bounds = new Bounds(new Vector3(1024, 300, 1024), new Vector3(2048, 600, 2048));
                        TerrainBuilder.ApplyOutputs(native, tile.outputs, world, null, bounds, 16, null);
                        float[,] readback = native.GetHeights(0, 0, 129, 129); bool equal = true, accepted = true;
                        for (int z = 0; z < 129; z++) for (int x = 0; x < 129; x++)
                        {
                            equal &= Mathf.Abs(readback[z, x] - tile.outputs.heightmap[z, x]) < 2e-5f &&
                                (baseline == null || Mathf.Abs(readback[z, x] - baseline[z, x]) < 2e-5f);
                            accepted &= RiverChannelRegistry.TrySampleGround(world, x * 16, z * 16, out float y, out var run) &&
                                run.Equals(tile.RunId) && Mathf.Abs(y - readback[z, x] * 600) < 0.02f;
                        }
                        Check(equal && accepted, "UC-T03-11 " + phase + " final native terrain and accepted ground match cold/retained/regenerated heights.");
                        bool trench = false;
                        for (int z = 8; z < 121 && !trench; z += 4) for (int x = 8; x < 121 && !trench; x += 4)
                            trench = RiverChannelRegistry.TrySampleCommitted(world, x * 16, z * 16, 32, out _, out _);
                        Check(trench, "UC-T03-11 " + phase + " guard-composed native terrain retains a readable bed and both banks.");
                        baseline ??= readback; retained = tile.retained;
                    }
                    finally { tile.ReleaseProductMemory(); }
                }
                Check(UCWaterSystemManager.ResolveHydrology(graph, null) == null && world.GetComponentsInChildren<UCWaterBody>(true).Length == 0,
                    "UC-T03-11 a terrain-only river graph produces native trenches without requesting or spawning scene water bodies.");
                return baseline;
            }
            finally
            {
                // UC-T03-11: reload acceptance must leave a live owner witness for scene unload to retire.
                if (!preserveGround) RiverChannelRegistry.Withdraw(world.GenerationScheduler.CurrentRun.WorldId);
                UnityEngine.Object.DestroyImmediate(native);
            }
        }

        /// <summary>Runs terrain-only river regeneration before and after an actual saved-scene unload/reload in an isolated batch.</summary>
        /// <remarks>Uses temporary Unity-authored fixture assets; preserves a saved startup scene and removes only its own fixtures.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode or with a nonempty unsaved startup scene.</exception>
        public static void RunTerrainRiverSceneReloadBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("River scene reload requires isolated batch mode.");
            checks = 0; failures.Clear();
            Scene original = SceneManager.GetActiveScene(); bool single = string.IsNullOrEmpty(original.path);
            Scene fixture = default; Graph graph = null;
            string folder = "Assets/UCTerrainRiverReload_" + Guid.NewGuid().ToString("N");
            try
            {
                if (!original.IsValid() || SceneManager.sceneCount != 1 || (single && original.GetRootGameObjects().Length != 0))
                    throw new InvalidOperationException("Start the river reload gate with a saved scene or an empty untitled scene.");
                AssetDatabase.CreateFolder("Assets", folder.Substring(7));
                fixture = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, single ? NewSceneMode.Single : NewSceneMode.Additive);
                graph = TerrainRiverGateGraph(); AssetDatabase.CreateAsset(graph, folder + "/Graph.asset");
                var root = new GameObject("UC river scene reload owner"); root.SetActive(false); SceneManager.MoveGameObjectToScene(root, fixture);
                var world = root.AddComponent<UniverseCreatorObject>(); world.graph = graph;
                ulong climateHash = PrepareClimateReloadFixture(world, folder); // UC repair: persisted acceptance crosses a real scene close/open.
                float[,] baseline = CheckTerrainRiverRegeneration(world, null, true);
                Guid formerWorld = world.GenerationScheduler.CurrentRun.WorldId;
                Check(RiverChannelRegistry.TrySampleGround(world, 1024, 1024, out _, out _),
                    "UC-T03-11 scene unload begins with a live accepted-ground owner witness.");
                Check(EditorSceneManager.SaveScene(fixture, folder + "/World.unity"), "UC-T03-11 native river fixture saves its authored graph and world.");
                if (single) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else EditorSceneManager.CloseScene(fixture, true); // UC-T03-11: Unity cannot close its only loaded scene.
                Check(!RiverChannelRegistry.TrySampleGround(formerWorld, 1024, 1024, 0, out _, out _),
                    "UC-T03-11 scene unload retires accepted river ground instead of persisting stale runtime records.");
                fixture = EditorSceneManager.OpenScene(folder + "/World.unity", single ? OpenSceneMode.Single : OpenSceneMode.Additive);
                world = fixture.GetRootGameObjects()[0].GetComponent<UniverseCreatorObject>();
                Check(world != null && world.graph != null && world.GenerationScheduler.CurrentRun.WorldId != formerWorld,
                    "UC-T03-11 scene reload restores authored graph settings with a fresh runtime owner.");
                if (world != null && world.graph != null)
                { CheckClimateReloadFixture(world, climateHash); CheckTerrainRiverRegeneration(world, baseline); }
            }
            catch (Exception error) { Check(false, "UC-T03-11 native river scene reload exception: " + error); }
            finally
            {
                if (fixture.IsValid() && fixture.isLoaded)
                { if (single) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); else EditorSceneManager.CloseScene(fixture, true); }
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                if (graph != null && !AssetDatabase.Contains(graph)) UnityEngine.Object.DestroyImmediate(graph);
            }
            ExitTerrainRiverGate();
        }

        private static void ExitTerrainRiverGate()
        {
            bool ok = failures.Count == 0; Debug.Log(Report(ok)); Console.WriteLine(Report(ok)); EditorApplication.Exit(ok ? 0 : 1);
        }
    }
}
