// UC-T09-04: native retirement/restoration preserves actual terrain content, not just generation inputs.
using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private static void TestTerrainResidency()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var root = new GameObject("UC-T09-04 dormant native world"); root.SetActive(false);
            var layerA = new TerrainLayer(); var layerB = new TerrainLayer();
            var detailTexture = new Texture2D(2, 2);
            var tree = GameObject.CreatePrimitive(PrimitiveType.Cube); tree.name = "UC native tree prototype"; tree.SetActive(false);
            Material treeMaterial = null;
            UniverseCreator.Nodes.Graph graph = null;
            TerrainData source = null, restored = null;
            try
            {
                // UC biome acceptance: this cube tests native prototype persistence, not SpeedTree rendering.
                // Unity's terrain prototype validator requires the native soft-occlusion shader for this mesh.
                Shader treeShader = Shader.Find("Nature/Tree Soft Occlusion Leaves");
                Check(treeShader != null, "UC-T09-04 native tree fixture has its required terrain-tree shader.");
                if (treeShader == null) return;
                treeMaterial = new Material(treeShader);
                tree.GetComponent<MeshRenderer>().sharedMaterial = treeMaterial;
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.graph = null; world.generateCollider = true; world.retireDormantTerrain = true; world.maxHeightMeters = 100;
                var host = new GameObject("ChunkManager"); host.transform.SetParent(root.transform, false);
                var manager = host.AddComponent<ChunkManager>(); manager.enabled = false; manager.Initialize(world);
                var ground = new GameObject("Terrain_0_0"); ground.transform.SetParent(host.transform, false);
                var terrain = ground.AddComponent<UnityEngine.Terrain>(); var collider = ground.AddComponent<TerrainCollider>();
                const int alphaSize = 129; // UC repair 37: native graph splats may include both endpoints.
                source = new TerrainData { heightmapResolution = 33, size = new Vector3(32, 100, 32),
                    alphamapResolution = alphaSize, baseMapResolution = 32, terrainLayers = new[] { layerA, layerB } };
                source.SetHeights(0, 0, CommitHeights(33, 0.2f));
                float[,] baseline = source.GetHeights(0, 0, 33, 33);
                float[,] sculpt = source.GetHeights(0, 0, 33, 33); sculpt[11, 17] = 0.42f;
                for (int row = 2; row < 31; row++) sculpt[row, 16] = 0.08f; // UC Scene/Play repair: retained river-bed samples.
                source.SetHeights(0, 0, sculpt);
                var holeMap = new bool[32, 32];
                for (int z = 0; z < 32; z++) for (int x = 0; x < 32; x++) holeMap[z, x] = x != 13 || z != 15;
                source.SetHoles(0, 0, holeMap);
                var alpha = new float[alphaSize, alphaSize, 2];
                for (int z = 0; z < alphaSize; z++) for (int x = 0; x < alphaSize; x++)
                { alpha[z, x, 0] = x == alphaSize - 1 ? 1f : 0f; alpha[z, x, 1] = 1f - alpha[z, x, 0]; }
                source.SetAlphamaps(0, 0, alpha);
                source.SetDetailResolution(32, 8); source.SetDetailScatterMode(DetailScatterMode.InstanceCountMode);
                source.detailPrototypes = new[] { new DetailPrototype { prototypeTexture = detailTexture,
                    minWidth = 1, maxWidth = 2, minHeight = 1, maxHeight = 2, renderMode = DetailRenderMode.GrassBillboard } };
                var detail = new int[32, 32]; detail[9, 21] = 7; source.SetDetailLayer(0, 0, 0, detail);
                source.treePrototypes = new[] { new TreePrototype { prefab = tree, bendFactor = 0.25f } };
                source.SetTreeInstances(new[] { new TreeInstance { prototypeIndex = 0, position = new Vector3(0.3f, 0.17f, 0.6f),
                    widthScale = 1.2f, heightScale = 0.8f, rotation = 0.7f, color = Color.white, lightmapColor = Color.white } }, false);
                source.wavingGrassAmount = 0.4f; source.wavingGrassSpeed = 0.6f; source.wavingGrassStrength = 0.2f;
                terrain.terrainData = source; collider.terrainData = source;
                var marker = new GameObject("Authored placement"); marker.transform.SetParent(ground.transform, false);
                marker.transform.localPosition = new Vector3(6, 28, 12); Vector3 markerPosition = marker.transform.position;
                float[,] expectedHeight = source.GetHeights(0, 0, 33, 33);
                float[,,] expectedAlpha = source.GetAlphamaps(0, 0, alphaSize, alphaSize);
                int[,] expectedDetail = source.GetDetailLayer(0, 0, 32, 32, 0);
                TreeInstance expectedTree = source.treeInstances[0];
                Type type = typeof(ChunkManager).GetNestedType("Chunk", BindingFlags.NonPublic);
                object chunk = Activator.CreateInstance(type, true);
                SetCommitField(type, chunk, "go", ground); SetCommitField(type, chunk, "terrain", terrain);
                SetCommitField(type, chunk, "data", source); SetCommitField(type, chunk, "resolution", 33);
                SetCommitField(type, chunk, "cell", new Coord(0, 0)); SetCommitField(type, chunk, "appliedHeights", baseline);
                var pool = (IList)typeof(ChunkManager).GetField("pool", flags).GetValue(manager); pool.Add(chunk);
                ((IDictionary)typeof(ChunkManager).GetField("byCell", flags).GetValue(manager)).Add(new Coord(0, 0), chunk);
                var retire = typeof(ChunkManager).GetMethod("TryRetireDormantTerrain", flags);
                var restore = typeof(ChunkManager).GetMethod("RestoreDormantTerrain", flags);
                Check(!(bool)retire.Invoke(manager, new[] { (object)world, chunk }) && terrain.terrainData == source,
                    "UC-T09-04 borrowed native terrain is never destroyed by dormant retirement.");
                SetCommitField(type, chunk, "ownsCommittedData", true);
                SetCommitField(type, chunk, "resident", true);
                Check(!(bool)retire.Invoke(manager, new[] { (object)world, chunk }),
                    "UC-T09-04 demanded native terrain cannot retire while resident.");
                SetCommitField(type, chunk, "resident", false);
                var lease = world.ProductMemory.Reserve(0, 100000); SetCommitField(type, chunk, "committedNativeMemory", lease);
                Check((bool)retire.Invoke(manager, new[] { (object)world, chunk }) && terrain.terrainData == null &&
                    collider.terrainData == null && !collider.enabled && source == null && manager.DormantTerrainCount == 1 && manager.DormantTerrainBytes > 0,
                    "UC-T09-04 only completed owned capture detaches/destroys native data and accounts recoverable bytes.");
                long dormantBytes = world.ProductMemory.ManagedBytes;
                // UC-T09-04: native foliage must survive Unity serialization, not merely an in-memory capture.
                var payload = ground.GetComponent<UCTerrainDormantState>();
                string serializedPayload = JsonUtility.ToJson(payload);
                JsonUtility.FromJsonOverwrite(serializedPayload, payload);
                Check(serializedPayload.Contains("PrototypeIndex") && serializedPayload.Contains("NavMeshLod") && serializedPayload.Contains("NoiseSeed"),
                    "UC-T09-04 dormant payload serializes trees and detail prototypes through supported managed records.");
                CheckTerrainRebuildGrids(payload, baseline, sculpt);
                var far = new TerrainData();
                try
                {
                    foreach (var step in payload.RestoreFarStages(far)) { }
                    Check(far.alphamapResolution == 128 && far.GetAlphamaps(127, 63, 1, 1)[0, 0, 0] > 0.98f &&
                        far.GetAlphamaps(126, 63, 1, 1)[0, 0, 0] == 0f,
                        "UC repair 37: far splat filtering retains paint from the last column of an endpoint-inclusive native map.");
                }
                finally { UnityEngine.Object.DestroyImmediate(far); }
                var stages = ((IEnumerable)restore.Invoke(manager, new[] { (object)world, chunk })).GetEnumerator();
                Check(stages.MoveNext() && terrain.terrainData == null,
                    "UC-T09-04 partial restoration stays detached, with no premature collision or presentation.");
                ((IDisposable)stages).Dispose();
                Check(world.ProductMemory.NativeBytes == 0 && world.ProductMemory.ManagedBytes == dormantBytes &&
                    manager.DormantTerrainCount == 1 && ground.GetComponent<UCTerrainDormantState>() != null,
                    "UC-T09-04 cancellation retires staging reservations and preserves the only recoverable payload.");
                // UC-T09-04: actual pump admission must hold a refused payload and retry after another owner releases memory.
                SetCommitField(type, chunk, "resident", true);
                typeof(ChunkManager).GetField("built", flags).SetValue(manager, true);
                var pump = typeof(ChunkManager).GetMethod("PumpTerrainResidency", flags);
                Action advanceResidency = () =>
                {
                    typeof(ChunkManager).GetField("commitPumpStarted", flags).SetValue(manager, Time.realtimeSinceStartupAsDouble);
                    typeof(ChunkManager).GetField("commitPumpSteps", flags).SetValue(manager, 0);
                    pump.Invoke(manager, new[] { (object)world });
                };
                var pressure = world.ProductMemory.Reserve(world.ProductMemory.LimitBytes - world.ProductMemory.ManagedBytes - world.ProductMemory.NativeBytes);
                try
                {
                    advanceResidency();
                    string failure = manager.ReadinessDiagnostic;
                    advanceResidency();
                    Check(failure.Length > 0 && manager.ReadinessDiagnostic == failure && terrain.terrainData == null &&
                        ground.GetComponent<UCTerrainDormantState>() != null && world.ProductMemory.NativeBytes == 0,
                        "UC-T09-04 failed native admission exposes the landing hold and preserves recovery without unchanged-frame retries.");
                }
                finally { pressure.Dispose(); }
                var version = typeof(UCTerrainDormantState).GetField("version", flags);
                version.SetValue(payload, 0);
                advanceResidency(); // Increased headroom permits one attempt; malformed recovery is still refused.
                Check(manager.ReadinessDiagnostic.Contains("version") && terrain.terrainData == null && manager.DormantTerrainCount == 1,
                    "UC-T09-04 increased headroom retries admission but never publishes an invalid saved payload.");
                version.SetValue(payload, 1);
                Check(manager.RetryTerrainResidency() == 1 && terrain.terrainData == null && world.ProductMemory.NativeBytes == 0,
                    "UC-T09-04 explicit retry clears the corrected hold without synchronous uploads, activation or regeneration.");
                for (int attempt = 0; attempt < 64 && ground.GetComponent<UCTerrainDormantState>() != null; attempt++) advanceResidency();
                restored = terrain.terrainData;
                Check(restored != null && collider.terrainData == restored && manager.DormantTerrainCount == 0 && manager.DormantTerrainBytes == 0 &&
                    ground.GetComponent<UCTerrainDormantState>() == null && marker.transform.position == markerPosition &&
                    ReferenceEquals(type.GetField("appliedHeights").GetValue(chunk), baseline),
                    "UC-T09-04 restoration preserves authored placement/baseline identity and releases dormant bytes only after native publication.");
                var actualHeight = restored.GetHeights(0, 0, 33, 33); var actualHole = restored.GetHoles(0, 0, 32, 32);
                var actualAlpha = restored.GetAlphamaps(0, 0, alphaSize, alphaSize); var actualDetail = restored.GetDetailLayer(0, 0, 32, 32, 0);
                bool equalHeights = true, equalHoles = true, equalAlphas = true, equalDetails = true;
                for (int z = 0; z < 33; z++) for (int x = 0; x < 33; x++) equalHeights &= actualHeight[z, x] == expectedHeight[z, x];
                for (int z = 0; z < 32; z++) for (int x = 0; x < 32; x++)
                { equalHoles &= actualHole[z, x] == holeMap[z, x]; equalDetails &= actualDetail[z, x] == expectedDetail[z, x]; }
                for (int z = 0; z < alphaSize; z++) for (int x = 0; x < alphaSize; x++) for (int channel = 0; channel < 2; channel++)
                    equalAlphas &= actualAlpha[z, x, channel] == expectedAlpha[z, x, channel];
                Check(equalHeights && equalHoles && equalAlphas && equalDetails,
                    "UC-T09-04 all native sculpt/paint/hole/detail samples survive the owned retirement round trip exactly.");
                TreeInstance actualTree = restored.treeInstances[0];
                Check(actualTree.position == expectedTree.position && actualTree.rotation == expectedTree.rotation &&
                    actualTree.widthScale == expectedTree.widthScale && actualTree.heightScale == expectedTree.heightScale &&
                    restored.terrainLayers[0] == layerA && restored.terrainLayers[1] == layerB && restored.treePrototypes[0].prefab == tree &&
                    restored.detailPrototypes[0].prototypeTexture == detailTexture && restored.detailResolutionPerPatch == 8 &&
                    restored.baseMapResolution == 32 && restored.wavingGrassAmount == 0.4f && restored.wavingGrassSpeed == 0.6f,
                    $"UC-T09-04 shared prototypes/settings and unsnapped native tree transforms remain unchanged. tree={actualTree.position}/{expectedTree.position}, rotation={actualTree.rotation}/{expectedTree.rotation}, scale={actualTree.widthScale}/{actualTree.heightScale}, patch={restored.detailResolutionPerPatch}, base={restored.baseMapResolution}, grass={restored.wavingGrassAmount}/{restored.wavingGrassSpeed}");
                // UC Scene/Play repair: serialized dormant recovery has no managed bake/sculpt baseline after a domain reload.
                graph = ScriptableObject.CreateInstance<UniverseCreator.Nodes.Graph>(); world.graph = graph;
                SetCommitField(type, chunk, "resident", false);
                Check((bool)retire.Invoke(manager, new[] { (object)world, chunk }),
                    "UC Scene/Play repair: accepted native river ground completes a second recoverable retirement.");
                SetCommitField(type, chunk, "appliedHeights", null); SetCommitField(type, chunk, "restoredAcceptedData", null);
                SetCommitField(type, chunk, "bakedThisSession", false);
                var reopened = ((IEnumerable)restore.Invoke(manager, new[] { (object)world, chunk })).GetEnumerator();
                try { while (reopened.MoveNext()) { } }
                finally { ((IDisposable)reopened).Dispose(); }
                restored = terrain.terrainData;
                bool recoveredHeights = restored != null;
                if (recoveredHeights)
                {
                    var reopenedHeights = restored.GetHeights(0, 0, 33, 33);
                    for (int z = 0; z < 33; z++) for (int x = 0; x < 33; x++) recoveredHeights &= reopenedHeights[z, x] == expectedHeight[z, x];
                }
                Check(recoveredHeights && manager.TryGetChunkReadiness(new Coord(0, 0), out var recovered) && recovered.TerrainAccepted &&
                    (TerrainData)type.GetField("restoredAcceptedData").GetValue(chunk) == restored && !(bool)type.GetField("bakedThisSession").GetValue(chunk),
                    "UC Scene/Play repair: dormant reload accepts the recovered native identity and every sculpt/river sample without certifying a pristine bake.");
                typeof(ChunkManager).GetMethod("ReleaseAcceptedMemory", flags).Invoke(manager, new[] { chunk });
                // UC midday acceptance: report the actual outstanding owner before changing retirement behavior.
                Check(world.ProductMemory.ManagedBytes == 0 && world.ProductMemory.NativeBytes == 0 && layerA != null && layerB != null && tree != null,
                    $"UC-T09-04 owner teardown releases native/dormant reservations while borrowed layers/prototypes survive. managed={world.ProductMemory.ManagedBytes}, native={world.ProductMemory.NativeBytes}, layers={layerA != null}/{layerB != null}, tree={tree != null}, playing={Application.isPlaying}");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                if (source != null) UnityEngine.Object.DestroyImmediate(source);
                if (restored != null) UnityEngine.Object.DestroyImmediate(restored);
                UnityEngine.Object.DestroyImmediate(tree); UnityEngine.Object.DestroyImmediate(detailTexture);
                if (treeMaterial != null) UnityEngine.Object.DestroyImmediate(treeMaterial);
                if (graph != null) UnityEngine.Object.DestroyImmediate(graph);
                UnityEngine.Object.DestroyImmediate(layerA); UnityEngine.Object.DestroyImmediate(layerB);
            }
        }

        // UC repair 37: exercise the same one-writer admission used by native archive capture.
        private static async Task TestBudgetedTerrainArchive()
        {
            string root = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "UC_TerrainArchiveTest");
            Guid world = Guid.NewGuid();
            var candidate = UCTerrainRebuildArchive.Begin(root, world, Guid.NewGuid(), new CoordRect(0, 0, 1, 1));
            var holder = new GameObject("UC archive metadata");
            var data = new TerrainData { heightmapResolution = 513, size = new Vector3(1000, 100, 1000),
                alphamapResolution = 32, baseMapResolution = 32 };
            var layer = new TerrainLayer();
            var secondLayer = new TerrainLayer();
            ProductMemoryBudget.Lease metadata = null;
            try
            {
                data.terrainLayers = new[] { layer, secondLayer };
                data.SetDetailResolution(32, 8);
                float[,] applied = CommitHeights(513, 0.2f);
                data.SetHeights(0, 0, applied);
                data.SetHoles(19, 23, new bool[1, 1]);
                data.SetAlphamaps(7, 11, new float[,,] { { { 0.25f, 0.75f } } });
                float expectedAlpha = data.GetAlphamaps(7, 11, 1, 1)[0, 0, 1];
                float[,] pristine = CommitHeights(513, 0.4f);
                var budget = new ProductMemoryBudget(1024);
                bool refused = false;
                try { await candidate.CaptureCellAsync(0, 0, data, holder, applied, pristine, budget); }
                catch (InvalidOperationException) { refused = true; }
                Check(refused && holder.GetComponent<UCTerrainDormantState>() == null && budget.ManagedBytes == 0,
                    "UC repair 37: native archive capture refuses excess work before attaching metadata or allocating grids.");

                budget.Resize(32 * 1024 * 1024);
                var pending = candidate.CaptureCellAsync(0, 0, data, holder, applied, pristine, budget);
                long writingBytes = budget.ManagedBytes;
                bool blocked = false;
                try { candidate.Publish(); }
                catch (InvalidOperationException) { blocked = true; }
                applied[0, 0] = 0.9f;
                var saved = await pending;
                metadata = saved.Memory;
                Check(blocked && writingBytes > budget.ManagedBytes && budget.ManagedBytes == saved.State.RebuildMetadataBytes && saved.Bytes > 0,
                    "UC repair 37: disk capture keeps scratch pinned until writing completes and retains only the accounted holder metadata.");
                EdgeSet savedEdges = saved.State.RebuildEdges;
                Check(savedEdges != null && savedEdges.Matches(513) && savedEdges.west[0] == 0.2f && savedEdges.south[0] == 0.2f,
                    "UC repair 37: evicted native grids leave their exact seam samples in the saved holder.");
                budget.Resize(saved.State.RebuildMetadataBytes + saved.State.RebuildGridReadBytes);
                refused = false;
                try { await candidate.ReadCellAsync(0, 0, saved.State, budget); }
                catch (InvalidOperationException) { refused = true; }
                Check(refused && budget.ManagedBytes == saved.State.RebuildMetadataBytes,
                    "UC repair 37: a restore that cannot afford both baselines returns its earlier grid reservation.");

                budget.Resize(32 * 1024 * 1024);
                var read = candidate.ReadCellAsync(0, 0, saved.State, budget);
                long readingBytes = budget.ManagedBytes;
                var loaded = await read;
                float nativeHeight, alpha;
                bool hole;
                using (loaded.GridMemory)
                using (loaded.BaselineMemory)
                {
                    Check(readingBytes == saved.State.RebuildMetadataBytes + saved.State.RebuildGridReadBytes + saved.State.RebuildBaselineBytes &&
                        budget.ManagedBytes == readingBytes,
                        "UC repair 37: restoring a disk cell pins its grids and baselines before decode and through upload.");
                    Check(loaded.Grids.Applied[0, 0] == 0.2f && loaded.Grids.Pristine[0, 0] == 0.4f && loaded.Grids.Applied.Length == 513 * 513,
                        "UC repair 37: the disk worker saves owned 513-sample baselines even if a later edit changes the source array.");
                    nativeHeight = loaded.Grids.Heights[256]; alpha = loaded.Grids.Alphas[0]; hole = loaded.Grids.Holes[0];
                }
                loaded = default;

                long heightHeadroom = saved.State.RebuildMetadataBytes + saved.State.RebuildHeightBytes;
                budget.Resize(heightHeadroom);
                refused = false;
                try { await candidate.ReadHeightCellAsync(0, 0, saved.State, budget, pristine: true); }
                catch (InvalidOperationException) { refused = true; }
                Check(refused && budget.ManagedBytes == saved.State.RebuildMetadataBytes,
                    "UC repair 37: refusing height-only decode scratch releases its earlier height reservation.");
                budget.Resize(heightHeadroom + 256 * 1024);
                var pristineRead = await candidate.ReadHeightCellAsync(0, 0, saved.State, budget, pristine: true);
                using (pristineRead.Memory)
                    Check(pristineRead.Heights.Length == 513 * 513 && pristineRead.Heights[0, 0] == 0.4f &&
                        budget.ManagedBytes == heightHeadroom && budget.NativeBytes == 0,
                        "UC repair 37: a height-only read retains the exact 513-sample pristine grid within a single-grid budget.");
                pristineRead = default;
                var settledRead = await candidate.ReadHeightCellAsync(0, 0, saved.State, budget, pristine: false);
                using (settledRead.Memory)
                    Check(settledRead.Heights.Length == 513 * 513 && settledRead.Heights[0, 256] == nativeHeight &&
                        budget.ManagedBytes == heightHeadroom && budget.NativeBytes == 0,
                        "UC repair 37: a settled-ground read uses native heights within the same one-grid budget.");
                settledRead = default;
                Check(budget.ManagedBytes == saved.State.RebuildMetadataBytes,
                    "UC repair 37: disposing height-only leases leaves only archive metadata pinned.");
                CheckLegacyArchiveHeights(saved.State, data);

                budget.Resize(saved.State.RebuildMetadataBytes + saved.State.RebuildGridReadBytes);
                refused = false;
                try { await candidate.RewriteCellAsync(0, 0, saved.State, budget, _ => true); }
                catch (InvalidOperationException) { refused = true; }
                Check(refused && budget.ManagedBytes == saved.State.RebuildMetadataBytes,
                    "UC repair 37: a candidate correction refuses insufficient scratch before decoding the cell.");

                budget.Resize(32 * 1024 * 1024);
                bool failed = false;
                try
                {
                    await candidate.RewriteCellAsync(0, 0, saved.State, budget, grids =>
                    {
                        grids.Applied[0, 0] = 0.8f;
                        throw new IOException("UC test candidate correction failed.");
                    });
                }
                catch (IOException error) when (error.Message == "UC test candidate correction failed.") { failed = true; }
                Check(failed && budget.ManagedBytes == saved.State.RebuildMetadataBytes && ReferenceEquals(savedEdges, saved.State.RebuildEdges),
                    "UC repair 37: a failed candidate correction releases scratch and keeps the saved seam witness.");

                await CheckArchivedSeamSource(candidate, saved.State, budget);
                var reopened = await candidate.ReadCellAsync(0, 0, saved.State, budget);
                using (reopened.GridMemory)
                using (reopened.BaselineMemory)
                {
                    // UC-T09-04: compare archived native samples with Unity's own encoding.
                    float featheredHeight = reopened.Grids.Applied[128, 1];
                    data.SetHeights(0, 0, new[,] { { 0.6f, featheredHeight } });
                    var nativeSeam = data.GetHeights(0, 0, 2, 1);
                    float savedFeather = reopened.Grids.Heights[128 * 513 + 1];
                    Check(reopened.Grids.Applied[0, 0] == 0.6f && reopened.Grids.Heights[0] == nativeSeam[0, 0] &&
                        reopened.Grids.Applied[512, 0] == 0.6f && reopened.Grids.Heights[512 * 513] == nativeSeam[0, 0] &&
                        featheredHeight > 0.2f && featheredHeight < 0.6f && savedFeather == nativeSeam[0, 1] &&
                        reopened.Grids.Heights[256] == nativeHeight && reopened.Grids.Pristine[0, 0] == 0.4f &&
                        reopened.Grids.Holes[0] == hole && reopened.Grids.Alphas[0] == alpha,
                        "UC repair 37: the saved seam updates the applied and native height grids and keeps the center, pristine baseline, holes and paint. " +
                        $"Native edge {reopened.Grids.Heights[0]:R}/{reopened.Grids.Heights[512 * 513]:R}, Unity {nativeSeam[0, 0]:R}; " +
                        $"feather applied {featheredHeight:R}, native {savedFeather:R}, Unity {nativeSeam[0, 1]:R}.");
                    string serializedMetadata = JsonUtility.ToJson(saved.State);
                    var restored = new TerrainData();
                    try
                    {
                        foreach (var step in saved.State.RestoreRebuildStages(restored, reopened.Grids))
                        {
                            // The resumable native upload must never attach the grids to the serialized holder.
                            if (step.Stage == ChunkCommitStage.AllocateTerrain)
                                Check(JsonUtility.ToJson(saved.State) == serializedMetadata,
                                    "UC repair 37: a staged native restore keeps the saved holder metadata-only while uploading.");
                        }
                        Check(restored.heightmapResolution == 513 && restored.terrainLayers.Length == 2 &&
                            Mathf.Abs(restored.GetHeights(0, 512, 1, 1)[0, 0] - 0.6f) < 0.0001f &&
                            restored.IsHole(19, 23) && Mathf.Abs(restored.GetAlphamaps(7, 11, 1, 1)[0, 0, 1] - expectedAlpha) < 0.0001f,
                            "UC repair 37: the detached restore uploads the corrected 513-sample terrain, hole and painted layer weights.");
                    }
                    finally { UnityEngine.Object.DestroyImmediate(restored); }
                }
                Check(saved.State.RebuildEdges.west[0] == 0.6f && saved.State.RebuildEdges.south[0] == 0.6f && savedEdges.west[0] == 0.2f,
                    "UC repair 37: a durable correction replaces the witness while readers can still hold the old samples.");
                await CheckArchivedResidencyPump(candidate, saved.State, expectedAlpha);
                UCTerrainDormantState.DestroyState(saved.State);
                metadata.Dispose(); metadata = null;
                Check(budget.ManagedBytes == 0, "UC repair 37: discarding candidate holder metadata returns its reservation.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(holder);
                metadata?.Dispose();
                UnityEngine.Object.DestroyImmediate(data);
                UnityEngine.Object.DestroyImmediate(layer);
                UnityEngine.Object.DestroyImmediate(secondLayer);
                candidate.Discard();
                Directory.Delete(Path.Combine(root, world.ToString("N")));
            }
        }

        // UC repair 37: legacy archives stored the native and pristine lattices far apart.
        private static void CheckLegacyArchiveHeights(UCTerrainDormantState state, TerrainData data)
        {
            int height = data.heightmapResolution, alpha = data.alphamapResolution;
            int layers = data.alphamapLayers, detail = data.detailResolution;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(1); // Version 1 stored pristine heights after the native grids and applied baseline.
            writer.Write(height);
            writer.Write(alpha);
            writer.Write(layers);
            writer.Write(detail);
            writer.Write(0); // This fixture has no detail prototypes.
            long heightBytes = (long)height * height * sizeof(float);
            long precedingBytes = 2 * heightBytes + (long)(height - 1) * (height - 1) + (long)alpha * alpha * layers * sizeof(float);
            long nativeStart = stream.Position;
            stream.SetLength(stream.Position + precedingBytes + heightBytes);
            writer.Write(0.25f);
            stream.Position = nativeStart + precedingBytes;
            writer.Write(0.375f);
            stream.Position = stream.Length - sizeof(float);
            writer.Write(0.625f);
            writer.Write(0x5543454E);

            stream.Position = 0;
            var pristine = state.CreateRebuildHeightReader(pristine: true)(stream);
            stream.Position = 0;
            var settled = state.CreateRebuildHeightReader(pristine: false)(stream);
            stream.Position = 0;
            var full = state.CreateRebuildGridReader()(stream);
            Check(pristine[0, 0] == 0.375f && pristine[height - 1, height - 1] == 0.625f &&
                full.Pristine[0, 0] == 0.375f && full.Pristine[height - 1, height - 1] == 0.625f &&
                settled[0, 0] == 0.25f && full.Heights[0] == 0.25f && full.Applied[0, 0] == 0f,
                "UC repair 37: height-only reads and full restores preserve native and pristine heights in version 1 archives.");
        }

        private static async Task CheckArchivedResidencyPump(UCTerrainRebuildArchive archive,
            UCTerrainDormantState state, float expectedAlpha)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var root = new GameObject("UC archive restore world"); root.SetActive(false);
            var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
            world.worldSizeKm = 1f; world.chunkCountPerSide = 1; world.worldOriginOffset = new Vector2(150f, 350f);
            var host = new GameObject("ChunkManager"); host.transform.SetParent(root.transform, false);
            var manager = host.AddComponent<ChunkManager>(); manager.enabled = false; manager.Initialize(world);
            var ground = new GameObject("Terrain_0_0"); ground.transform.SetParent(host.transform, false);
            ground.transform.position = new Vector3(-350f, 0f, -150f);
            var terrain = ground.AddComponent<Terrain>(); var collider = ground.AddComponent<TerrainCollider>();
            Type managerType = typeof(ChunkManager);
            Type type = managerType.GetNestedType("Chunk", BindingFlags.NonPublic);
            var chunk = Activator.CreateInstance(type, true);
            var cell = new Coord(0, 0);
            SetCommitField(type, chunk, "cell", cell); SetCommitField(type, chunk, "runId", 1);
            SetCommitField(type, chunk, "go", ground); SetCommitField(type, chunk, "terrain", terrain);
            ((IList)managerType.GetField("pool", flags).GetValue(manager)).Add(chunk);
            ((IDictionary)managerType.GetField("byCell", flags).GetValue(manager)).Add(cell, chunk);
            managerType.GetField("built", flags).SetValue(manager, true);
            var read = managerType.GetField("archiveRestoreRead", flags);
            var retirement = managerType.GetField("archiveRestoreRetirement", flags);
            var active = managerType.GetField("residencyChunk", flags);
            var pump = managerType.GetMethod("PumpTerrainResidency", flags);
            var started = managerType.GetField("commitPumpStarted", flags);
            var steps = managerType.GetField("commitPumpSteps", flags);
            void Advance()
            {
                for (int attempt = 0; attempt < 64 && active.GetValue(manager) != null; attempt++)
                {
                    started.SetValue(manager, Time.realtimeSinceStartupAsDouble);
                    steps.SetValue(manager, 0);
                    pump.Invoke(manager, new object[] { world });
                }
            }

            try
            {
                var budget = world.ProductMemory;
                Check(manager.TryQueueArchivedTerrainRestore(cell, state, archive) &&
                    !manager.TryQueueArchivedTerrainRestore(cell, state, archive) &&
                    terrain.terrainData == null && collider.terrainData == null,
                    "UC repair 37: one queued archive read leaves native presentation and collision detached.");
                manager.CancelAll();
                var retiring = (Task)retirement.GetValue(manager);
                if (!retiring.IsCompleted)
                    Check(!manager.TryQueueArchivedTerrainRestore(cell, state, archive),
                        "UC repair 37: cancelling an in-flight read holds the slot until its leases retire.");
                await retiring;
                Check(budget.ManagedBytes == 0 && budget.NativeBytes == 0 && terrain.terrainData == null,
                    "UC repair 37: cancelling queued restoration disposes both read reservations.");

                Check(manager.TryQueueArchivedTerrainRestore(cell, state, archive),
                    "UC repair 37: the same cell can restore after cancellation.");
                SetCommitField(type, chunk, "runId", 2);
                await (Task)read.GetValue(manager);
                Advance();
                Check(active.GetValue(manager) == null && terrain.terrainData == null && collider.terrainData == null &&
                    budget.ManagedBytes == 0 && budget.NativeBytes == 0,
                    "UC repair 37: a superseded cell run cannot publish an earlier read or retain its scratch.");

                Check(manager.TryQueueArchivedTerrainRestore(cell, state, archive),
                    "UC repair 37: the current cell run can queue a fresh restore.");
                await (Task)read.GetValue(manager);
                Advance();
                var restored = terrain.terrainData;
                var applied = (float[,])type.GetField("appliedHeights").GetValue(chunk);
                var pristine = (float[,])type.GetField("graphHeights").GetValue(chunk);
                Check(active.GetValue(manager) == null && restored != null && collider.terrainData == restored &&
                    restored.heightmapResolution == 513 && restored.IsHole(19, 23) &&
                    Mathf.Abs(restored.GetAlphamaps(7, 11, 1, 1)[0, 0, 1] - expectedAlpha) < 0.0001f &&
                    applied[0, 0] == 0.6f && pristine[0, 0] == 0.4f &&
                    budget.ManagedBytes == state.RebuildBaselineBytes && budget.NativeBytes > 0,
                    "UC repair 37: the pump publishes full-detail terrain and both baselines, then returns upload scratch.");
                Check(manager.TrySampleGraphHeight(0f, 0f, out float interior) &&
                    manager.TrySampleGraphHeight(650f, 850f, out float boundary) &&
                    Mathf.Abs(interior - 40f) < 0.001f && Mathf.Abs(boundary - 40f) < 0.001f &&
                    !manager.TrySampleGraphHeight(651f, 850f, out _),
                    "UC repair 37: water reads the restored pristine height in an offset cell and at its outer edge.");
                managerType.GetMethod("ReleaseAcceptedMemory", flags).Invoke(manager, new[] { chunk });
                Check(budget.ManagedBytes == 0 && budget.NativeBytes == 0,
                    "UC repair 37: releasing restored terrain returns its native and baseline leases.");
            }
            finally
            {
                manager.CancelAll();
                if (retirement.GetValue(manager) is Task pending) await pending;
                managerType.GetMethod("ReleaseAcceptedMemory", flags).Invoke(manager, new[] { chunk });
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        // UC repair 37: a chunk can use a saved neighbour's edges before restoring its native terrain.
        private static async Task CheckArchivedSeamSource(UCTerrainRebuildArchive archive,
            UCTerrainDormantState state, ProductMemoryBudget budget)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var host = new GameObject("UC archive seam fixture"); host.SetActive(false);
            try
            {
                var manager = host.AddComponent<ChunkManager>();
                Type type = typeof(ChunkManager).GetNestedType("Chunk", BindingFlags.NonPublic);
                var west = Activator.CreateInstance(type, true);
                var east = Activator.CreateInstance(type, true);
                SetCommitField(type, west, "cell", new Coord(0, 0));
                SetCommitField(type, west, "dormantTerrain", state);
                SetCommitField(type, east, "cell", new Coord(1, 0));
                var heights = CommitHeights(513, 0.1f);
                SetCommitField(type, east, "appliedHeights", heights);
                var cells = (IDictionary)typeof(ChunkManager).GetField("byCell", flags).GetValue(manager);
                cells.Add(new Coord(0, 0), west);

                var donor = host.AddComponent<UCTerrainDormantState>();
                var edge = new EdgeSet();
                SeamWelder.Capture(CommitHeights(513, 0.6f), edge);
                donor.SetRebuildEdges(edge);
                var diagonal = Activator.CreateInstance(type, true);
                SetCommitField(type, diagonal, "dormantTerrain", donor);
                cells.Add(new Coord(0, 1), diagonal);

                var weld = typeof(ChunkManager).GetMethod("WeldChunkEdges", flags);
                var args = new[] { east, (object)false };
                bool first = (bool)weld.Invoke(manager, args);
                bool second = (bool)weld.Invoke(manager, args);
                Check(first && !second && heights[512, 0] == 0.2f && heights[128, 0] == 0.2f && heights[128, 1] > 0.1f &&
                    heights[128, SeamWelder.DefaultFeather] == 0.1f && heights[128, 256] == 0.1f,
                    "UC repair 37: a saved west owner beats a stale diagonal corner, and matching heights require no repeat upload.");

                SetCommitField(type, west, "dormantTerrain", donor);
                SetCommitField(type, west, "cell", new Coord(-1, 0));
                cells.Remove(new Coord(0, 0));
                cells.Add(new Coord(-1, 0), west);
                SetCommitField(type, diagonal, "dormantTerrain", state);
                cells.Remove(new Coord(0, 1));
                cells.Add(new Coord(-1, 1), diagonal);
                bool revised = await manager.WeldArchivedCellAsync(new Coord(0, 0), state, archive, budget);

                // Matching witnesses need no grid reservation, disk read or rewrite.
                budget.Resize(state.RebuildMetadataBytes);
                bool repeated = await manager.WeldArchivedCellAsync(new Coord(0, 0), state, archive, budget);
                budget.Resize(32 * 1024 * 1024);
                Check(revised && !repeated,
                    "UC repair 37: a matching saved seam skips disk work even when the budget cannot admit decode scratch.");
            }
            finally { UnityEngine.Object.DestroyImmediate(host); }
        }

        // UC-T09-04: exercise the fixed inputs with crossing feathers and a diagonal corner witness.
        private static void TestProtectedGrowthSeams()
        {
            const int side = 33;
            const int last = side - 1;
            var heights = CommitHeights(side, 0.1f);
            var west = new float[side]; var south = new float[side];
            var east = new float[side]; var north = new float[side];
            for (int i = 0; i < side; i++)
            {
                west[i] = 0.2f; south[i] = 0.3f;
                east[i] = 0.6f; north[i] = 0.7f;
            }
            var inputs = new ChunkManager.SeamInputs(west, south, 0.21f, 0.63f, 0.71f,
                east, north, 0.8f, pinEdges: true);
            var native = new float[side * side];
            for (int i = 0; i < native.Length; i++) native[i] = SeamWelder.EncodeNativeHeight(0.1f);
            bool changed = inputs.Apply(heights, native);
            Check(changed && heights[1, 0] == west[1] && heights[0, 1] == south[1] &&
                heights[1, last] == east[1] && heights[last, 1] == north[1] && heights[0, 0] == 0.21f &&
                heights[0, last] == 0.63f && heights[last, 0] == 0.71f && heights[last, last] == 0.8f,
                "UC-T09-04 fixed edges survive perpendicular feathering and fixed corners take precedence.");

            var data = new TerrainData { heightmapResolution = side };
            try
            {
                data.SetHeights(0, 0, heights);
                var expected = data.GetHeights(0, 0, side, side);
                int differences = 0;
                string firstDifference = string.Empty;
                for (int z = 0; z < side; z++)
                    for (int x = 0; x < side; x++)
                    {
                        float detached = native[z * side + x];
                        float actual = expected[z, x];
                        if (detached == actual) continue;
                        if (differences++ == 0)
                            firstDifference = $" first=({x},{z}) input={heights[z, x]:R} detached={detached:R} Unity={actual:R}";
                    }
                Check(differences == 0, "UC-T09-04 a detached four-sided seam encodes to the same heights as Unity upload and readback." +
                    $" differences={differences}{firstDifference}");

                // UC-T09-04: cover each native height code and the floats around each rounding boundary.
                const int sweepSide = 513;
                const int steps = 32766;
                const int sweepSamples = 4 * steps + 1;
                data.heightmapResolution = sweepSide;
                var sweep = new float[sweepSide, sweepSide];
                for (int i = 0; i < sweepSamples; i++)
                {
                    int sample = i / 4;
                    int point = i % 4;
                    float input = sample / (float)steps;
                    if (point != 0)
                    {
                        int boundary = BitConverter.SingleToInt32Bits((sample + 0.5f) / steps);
                        input = BitConverter.Int32BitsToSingle(boundary + point - 2);
                    }
                    sweep[i / sweepSide, i % sweepSide] = input;
                }
                data.SetHeights(0, 0, sweep);
                var readback = data.GetHeights(0, 0, sweepSide, sweepSide);
                differences = 0;
                firstDifference = string.Empty;
                for (int i = 0; i < sweepSamples; i++)
                {
                    float input = sweep[i / sweepSide, i % sweepSide];
                    float detached = SeamWelder.EncodeNativeHeight(input);
                    float actual = readback[i / sweepSide, i % sweepSide];
                    if (detached == actual) continue;
                    if (differences++ == 0)
                        firstDifference = $" first={i} input={input:R} detached={detached:R} Unity={actual:R}";
                }
                Check(differences == 0, "UC-T09-04 detached height encoding matches Unity across native codes and rounding boundaries." +
                    $" differences={differences}{firstDifference}");
            }
            finally { UnityEngine.Object.DestroyImmediate(data); }

            var edges = new EdgeSet();
            SeamWelder.Capture(heights, edges);
            Check(!inputs.NeedsCorrection(edges) && !inputs.Apply(heights, native),
                "UC-T09-04 settled corners override provisional endpoints without another native upload or archive rewrite.");
        }

        // UC repair 37: run the grid codec before the existing exact native restoration checks.
        private static void CheckTerrainRebuildGrids(UCTerrainDormantState payload, float[,] applied, float[,] pristine)
        {
            var write = payload.CaptureRebuildGridWriter(applied, pristine);
            using var archive = new MemoryStream();
            using (var compressed = new GZipStream(archive, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                write(compressed);

            using var truncated = new MemoryStream(archive.GetBuffer(), 0, (int)archive.Length / 2);
            bool refused = false;
            try
            {
                using var damaged = new GZipStream(truncated, CompressionMode.Decompress);
                payload.ReadRebuildGrids(damaged, out _, out _);
            }
            catch (IOException) { refused = true; }
            catch (InvalidDataException) { refused = true; }
            payload.ValidatePayload();
            Check(refused, "UC repair 37: a truncated terrain archive is rejected while the accepted payload survives.");

            CheckTerrainRebuildRevision(payload, write, out float[,] restoredApplied, out float[,] restoredPristine);
            bool exact = true;
            for (int z = 0; z < applied.GetLength(0); z++)
                for (int x = 0; x < applied.GetLength(1); x++)
                    exact &= applied[z, x] == restoredApplied[z, x] && pristine[z, x] == restoredPristine[z, x];
            Check(exact, "UC repair 37: the terrain archive restores distinct applied and pristine height lattices exactly.");
        }

        private static void CheckTerrainRebuildRevision(UCTerrainDormantState payload, Action<Stream> write,
            out float[,] restoredApplied, out float[,] restoredPristine)
        {
            string root = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "UC_TerrainArchiveTest");
            Guid world = Guid.NewGuid(), accepted = Guid.NewGuid(), next = Guid.NewGuid();
            string worldPath = Path.Combine(root, world.ToString("N"));
            string acceptedPath = Path.Combine(worldPath, accepted.ToString("N"));
            try
            {
                var original = UCTerrainRebuildArchive.Begin(root, world, accepted, new CoordRect(0, 0, 1, 1));
                original.WriteCell(0, 0, write);
                original.PreparePublication();
                bool preparedHidden = false, staleManifestRejected = false;
                try { UCTerrainRebuildArchive.OpenPublished(root, world, accepted); }
                catch (FileNotFoundException) { preparedHidden = true; }
                long cellBytes = original.WriteCell(0, 0, write);
                try { original.CompletePublication(); }
                catch (InvalidOperationException) { staleManifestRejected = true; }
                Check(preparedHidden && staleManifestRejected,
                    "UC repair 37: a prepared manifest stays hidden and a later cell write invalidates it.");
                original.PreparePublication();
                using (var readerDuringPublish = original.OpenCell(0, 0))
                {
                    Check(original.CompletePublication() == cellBytes + new FileInfo(Path.Combine(acceptedPath, "revision")).Length && cellBytes > 0,
                        "UC repair 37: the durable manifest publishes a complete revision while a cell reader is open.");
                    payload.ReadRebuildGrids(readerDuringPublish, out _, out _);
                }

                var candidate = UCTerrainRebuildArchive.Begin(root, world, next, new CoordRect(-1, -2, 2, 3));
                try
                {
                    candidate.WriteCell(-1, -2, write);
                    bool failedWrite = false, incomplete = false, unpublished = false, foreign = false;
                    try { candidate.WriteCell(-1, -2, stream => { stream.WriteByte(0); throw new IOException("Injected write failure"); }); }
                    catch (IOException) { failedWrite = true; }
                    try { candidate.Publish(); }
                    catch (InvalidOperationException) { incomplete = true; }
                    try { UCTerrainRebuildArchive.OpenPublished(root, world, next); }
                    catch (FileNotFoundException) { unpublished = true; }
                    try { UCTerrainRebuildArchive.OpenPublished(root, Guid.NewGuid(), accepted); }
                    catch (DirectoryNotFoundException) { foreign = true; }
                    using (var savedCandidateCell = candidate.OpenCell(-1, -2))
                        payload.ReadRebuildGrids(savedCandidateCell, out _, out _);
                    Check(failedWrite && incomplete && unpublished && foreign,
                        "UC repair 37: a failed cell rewrite preserves the complete cell, and a partial or foreign revision cannot open as accepted terrain.");
                }
                finally { candidate.Discard(); }
                Check(!Directory.Exists(Path.Combine(worldPath, next.ToString("N"))),
                    "UC-T09-04: discarding a partial signed archive removes its candidate files.");

                payload.ReleaseRebuildGrids();
                var reopened = UCTerrainRebuildArchive.OpenPublished(root, world, accepted);
                using (var manifest = new BinaryReader(File.OpenRead(Path.Combine(acceptedPath, "revision"))))
                    Check(manifest.ReadInt32() == 1 && manifest.ReadInt32() == 1 &&
                        reopened.GridCells.offset == Coord.Zero && reopened.GridCells.size == new Coord(1, 1),
                        "UC-T09-04: the original square manifest and its zero-based cell filename reopen unchanged.");
                using var acceptedCell = reopened.OpenCell(0, 0);
                payload.ReadRebuildGrids(acceptedCell, out restoredApplied, out restoredPristine);
            }
            finally
            {
                if (Directory.Exists(acceptedPath))
                {
                    File.Delete(Path.Combine(acceptedPath, "0_0.ucg"));
                    File.Delete(Path.Combine(acceptedPath, "0_0.ucg.tmp"));
                    File.Delete(Path.Combine(acceptedPath, "revision"));
                    File.Delete(Path.Combine(acceptedPath, "revision.tmp"));
                    Directory.Delete(acceptedPath);
                }
                if (Directory.Exists(worldPath)) Directory.Delete(worldPath);
            }
        }

        private static void TestRectangularTerrainArchive()
        {
            string root = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "UC_TerrainArchiveTest");
            Guid world = Guid.NewGuid(), revision = Guid.NewGuid();
            string worldPath = Path.Combine(root, world.ToString("N"));
            string revisionPath = Path.Combine(worldPath, revision.ToString("N"));
            var cells = new CoordRect(-2, -1, 3, 2);
            try
            {
                var candidate = UCTerrainRebuildArchive.Begin(root, world, revision, cells);
                long cellBytes = 0;
                for (int i = 0; i < cells.Count; i++)
                {
                    var cell = new Coord(cells.offset.x + i % cells.size.x, cells.offset.z + i / cells.size.x);
                    cellBytes += candidate.WriteCell(cell.x, cell.z, stream => stream.WriteByte((byte)i));
                }
                bool xOutside = false, zOutside = false;
                try { candidate.OpenCell(cells.Max.x, cells.offset.z).Dispose(); }
                catch (ArgumentOutOfRangeException error) { xOutside = error.ParamName == "x"; }
                try { candidate.WriteCell(cells.offset.x, cells.offset.z - 1, stream => stream.WriteByte(0)); }
                catch (ArgumentOutOfRangeException error) { zOutside = error.ParamName == "z"; }
                Check(xOutside && zOutside, "UC-T09-04: signed archive rejects reads and writes outside its own bounds.");

                long bytes = candidate.Publish();
                var reopened = UCTerrainRebuildArchive.OpenPublished(root, world, revision);
                bool exact = reopened.GridCells.offset == cells.offset && reopened.GridCells.size == cells.size;
                for (int i = 0; i < cells.Count; i++)
                {
                    Coord cell = reopened.CellAtIndex(i);
                    using var stream = reopened.OpenCell(cell.x, cell.z);
                    exact &= cell == new Coord(cells.offset.x + i % cells.size.x, cells.offset.z + i / cells.size.x) &&
                        reopened.CellIndex(cell.x, cell.z) == i && stream.ReadByte() == i && stream.ReadByte() == -1;
                }
                Check(exact && bytes == cellBytes + new FileInfo(Path.Combine(revisionPath, "revision")).Length,
                    "UC-T09-04: a rectangular archive reopens with signed coordinates, exact cell payloads and complete byte accounting.");

                CheckTerrainArchiveCarryForward(root, world, revisionPath, reopened);
            }
            finally
            {
                if (Directory.Exists(revisionPath))
                {
                    foreach (string file in Directory.EnumerateFiles(revisionPath)) File.Delete(file);
                    Directory.Delete(revisionPath);
                }
                if (Directory.Exists(worldPath)) Directory.Delete(worldPath);
            }
        }

        private static void CheckTerrainArchiveCarryForward(string root, Guid world, string sourcePath,
            UCTerrainRebuildArchive source)
        {
            Guid revision = Guid.NewGuid();
            string destinationPath = Path.Combine(Path.GetDirectoryName(sourcePath), revision.ToString("N"));
            var candidate = UCTerrainRebuildArchive.Begin(root, world, revision, new CoordRect(-3, -2, 5, 4));
            var cell = new Coord(-2, -1);
            const string cellFile = "-2_-1.ucg";
            try
            {
                bool refusedUnpublished = false, refusedDuplicate = false, refusedIncomplete = false;
                try { candidate.CarryForwardCell(candidate, cell.x, cell.z); }
                catch (InvalidOperationException) { refusedUnpublished = true; }

                long bytes = candidate.CarryForwardCell(source, cell.x, cell.z);
                try { candidate.CarryForwardCell(source, cell.x, cell.z); }
                catch (InvalidOperationException) { refusedDuplicate = true; }
                try { candidate.Publish(); }
                catch (InvalidOperationException) { refusedIncomplete = true; }

                byte[] before = File.ReadAllBytes(Path.Combine(sourcePath, cellFile));
                byte[] after = File.ReadAllBytes(Path.Combine(destinationPath, cellFile));
                Check(bytes == before.Length && before.AsSpan().SequenceEqual(after) &&
                    refusedUnpublished && refusedDuplicate && refusedIncomplete,
                    "UC-T09-04: expansion copies compressed cell bytes exactly and rejects unpublished sources, duplicate writes and incomplete publication.");
            }
            finally { candidate.Discard(); }

            using var original = source.OpenCell(cell.x, cell.z);
            Check(!Directory.Exists(destinationPath) && original.ReadByte() == 0 && original.ReadByte() == -1,
                "UC-T09-04: cancelling an expanded archive discards its copy and preserves the published source.");
        }
    }
}
