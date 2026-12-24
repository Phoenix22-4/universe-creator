// UC-T05-03: serialized world bindings and companion execution on the existing world authority/worker pool.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Scatter;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>Owns companion graph references and accepted vegetation, texture and environment products for one UC world.</summary>
    /// <remarks>Binding and accepted-ground changes use the world's scheduler and ChunkManager commit pump.</remarks>
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(UniverseCreatorObject))]
    public sealed partial class UCWorldGraphBindings : MonoBehaviour
    {
        [SerializeField, HideInInspector] private int schemaVersion = 1;
        [SerializeField, Tooltip("Vegetation/placement graph. A new binding uses the main world's accepted ground.")] private Graph vegetationGraph;
        private UniverseCreatorObject owner;
        private GenerationSnapshot acceptedVegetation;
        private Graph acceptedMain;
        private GenerationRunId acceptedTerrain;
        private StopToken pendingVegetation, streamingStop = new StopToken();
        private Task<bool> pendingTask;
        private Task streamingTask;
        private Queue<Coord> streaming = new Queue<Coord>(); // UC-T05-03: retired workers cannot drain a replacement plan's queue.
        internal bool HasStreamingVegetationWork => streaming.Count > 0 || streamingTask != null && !streamingTask.IsCompleted; // UC-T09-03: author Run and accepted-plan streaming are different readiness work.
        internal bool StreamingVegetationFailed { get; private set; } // UC-T09-03: a completed failed task cannot release dependent presentation.
        private long vegetationRevision;
        private Graph observedMain, observedVegetation, observedLighting, observedTexture;
        private GenerationRunId observedRun;
        private bool refreshVegetation, refreshLighting, refreshTexture;
        private long vegetationBudgetWait, lightingBudgetWait, textureBudgetWait;
#if UNITY_EDITOR
        private static readonly List<UCWorldGraphBindings> editorBindings = new List<UCWorldGraphBindings>();
        internal static IReadOnlyList<UCWorldGraphBindings> EditorBindings => editorBindings;
#endif

        /// <summary>Saved companion-binding schema, currently one; unsupported schemas cannot execute.</summary>
        public int SchemaVersion => schemaVersion;
        /// <summary>Bound world; the existing world.graph remains the authoritative main Node Graph.</summary>
        public UniverseCreatorObject Owner => owner != null ? owner : owner = GetComponent<UniverseCreatorObject>();
        /// <summary>Vegetation asset to activate on accepted ground. Null unbinds; incompatible metadata is rejected before assignment.</summary>
        /// <exception cref="ArgumentException">A non-null graph is not an explicitly supported Vegetation graph.</exception>
        public Graph VegetationGraph
        {
            get => vegetationGraph;
            set
            {
                if (value != null && (!value.HasSupportedDomainMetadata || value.Domain != UCGraphDomain.Vegetation))
                    throw new ArgumentException("Select an explicit Vegetation Graph asset.", nameof(value));
                if (!ReferenceEquals(vegetationGraph, value)) CancelVegetation();
                vegetationGraph = value;
            }
        }
        /// <summary>Last accepted companion revision; zero means no applied plan exists in this runtime lifetime.</summary>
        public long VegetationRevision => vegetationRevision;
        /// <summary>Current visible execution/dependency diagnostic; failures preserve the previously accepted plan.</summary>
        public string VegetationStatus { get; private set; } = "Pending: select a graph and build accepted main-world ground.";
        /// <summary>Whether a candidate Run is still evaluating; streaming from an accepted plan is separate.</summary>
        public bool IsVegetationRunning => pendingTask != null && !pendingTask.IsCompleted;
        // UC-T06-07: native ground refresh must have exactly one placement owner.
        internal bool UsesAcceptedVegetationGround => acceptedVegetation != null && ReferenceEquals(Owner.graph, acceptedMain) &&
            Owner.GenerationScheduler.IsCurrent(acceptedTerrain);

        /// <summary>Evaluates a frozen vegetation candidate against accepted terrain and publishes only after every current region succeeds.</summary>
        /// <returns>True after managed acceptance; false on missing inputs, cancellation, stale terrain or an explicitly reported error.</returns>
        /// <remarks>Main-thread entry. CPU work uses the existing admitted worker pool; native scatter drains through the existing chunk pump.</remarks>
        public Task<bool> RunVegetationAsync()
            => BeginVegetationRun(null);

        /// <summary>UC-T06-03: applies this world's Vegetation Graph to one resident accepted terrain region through the shared scatter pump.</summary>
        /// <param name="cell">Integer native terrain-region coordinate in the bound world; missing/stale/unloaded cells remain pending.</param>
        /// <returns>True after managed acceptance; false on missing inputs, cancellation, stale ground or reported failure.</returns>
        /// <remarks>Main thread. Other resident regions retain their applied placement. The newly accepted world authoring serves future streamed regions; this does not generate terrain.</remarks>
        public Task<bool> RunVegetationRegionAsync(Coord cell)
            => BeginVegetationRun(cell);

        /// <summary>UC-T06-03: replaces placement only inside a half-open world-metre rectangle, retaining prior accepted placement outside it.</summary>
        /// <param name="worldBounds">Absolute X/Z rectangle in metres; finite with positive width/depth. Each intersecting cell requires prior accepted placement.</param>
        /// <returns>True after managed acceptance; false for unavailable regions, cancellation, stale input or a reported failure.</returns>
        /// <exception cref="ArgumentException">Bounds are nonfinite, nonpositive or collapse at float precision.</exception>
        /// <remarks>Main thread. Existing world authoring/worker/native owners are reused. Unloaded cells remain pending; patch Run does not build terrain.</remarks>
        public Task<bool> RunVegetationPatchAsync(Rect worldBounds)
        {
            GraphVegetationPatch.ValidateBounds(worldBounds);
            return BeginVegetationRun(null, worldBounds);
        }

        private Task<bool> BeginVegetationRun(Coord? onlyCell, Rect? patch = null)
        {
            GraphExecutionGuard.RequireMainThread("Vegetation Graph Run");
            ObserveCompanionBindings();
            CancelVegetation();
            pendingVegetation = new StopToken();
            pendingTask = EvaluateVegetationAsync(pendingVegetation, onlyCell, patch);
            return pendingTask;
        }

        /// <summary>Cooperatively cancels only the pending vegetation candidate; accepted planting and terrain remain available.</summary>
        public void CancelVegetation()
        {
            refreshVegetation = false;
            vegetationBudgetWait = 0;
            pendingVegetation?.RequestStop();
            if (IsVegetationRunning) VegetationStatus = "Cancelled; the previous accepted plan is retained.";
        }

        /// <summary>Reports stale terrain dependencies without running either graph or changing accepted planting.</summary>
        /// <remarks>Main-thread status refresh for inspectors and runtime diagnostics.</remarks>
        public void RefreshVegetationDependencies()
        {
            // Task 38: keep the live run or budget diagnostic visible while an older plan is stale.
            if (!IsVegetationRunning && vegetationBudgetWait == 0 && acceptedVegetation != null &&
                (Owner == null || !ReferenceEquals(Owner.graph, acceptedMain) ||
                 !Owner.GenerationScheduler.IsCurrent(acceptedTerrain)))
                VegetationStatus = "Stale: waiting for accepted ground from the current Main Node Graph.";
        }

        private async Task<bool> EvaluateVegetationAsync(StopToken stop, Coord? onlyCell, Rect? patch)
        {
            GenerationSnapshot candidate = null;
            var results = new List<GraphVegetationResult>();
            var groundPins = new List<ProductMemoryBudget.Lease>(); // UC-T05-03: all captured regions stay admitted while sequential workers await their turn.
            try
            {
                var world = Owner;
                if (schemaVersion != 1 || world == null || vegetationGraph == null || !vegetationGraph.HasSupportedDomainMetadata ||
                    vegetationGraph.Domain != UCGraphDomain.Vegetation || world.graph == null ||
                    !world.graph.HasSupportedDomainMetadata || world.graph.Domain != UCGraphDomain.TerrainWater)
                { VegetationStatus = "Pending: bind explicit Vegetation and main TerrainWater assets to this world."; return false; }
                string prototypeIssue = ValidateVegetationPrototypes(vegetationGraph, world.scatterLibrary);
                if (prototypeIssue != null) { VegetationStatus = prototypeIssue; return false; }
                var chunks = world.Chunks;
                Graph main = world.graph, authored = vegetationGraph;
                GenerationRunId run = world.GenerationScheduler.CurrentRun;
                var regions = chunks != null ? chunks.CaptureGraphVegetationRegions(run, onlyCell) : new List<GraphVegetationRegion>();
                if (patch.HasValue) regions.RemoveAll(region => !new Rect(region.Position.x, region.Position.z, region.Size.x, region.Size.z).Overlaps(patch.Value));
                if (regions.Count == 0) { VegetationStatus = onlyCell.HasValue ? "Pending: the requested world region has no resident accepted ground." :
                    "Pending: build accepted main-world terrain before running vegetation."; return false; }
                if (patch.HasValue)
                {
                    // UC-T06-03: a partly resident patch must not claim acceptance for its missing ground.
                    bool covered = false;
                    await world.GenerationScheduler.RunWorkerAsync(run, 1, stop, () => covered = GraphVegetationPatch.HasCoverage(regions, patch.Value, stop));
                    if (stop.StopRequested || !world.GenerationScheduler.IsCurrent(run)) throw new OperationCanceledException();
                    if (!covered)
                    { VegetationStatus = "Pending: the full vegetation patch needs resident accepted ground; coverage is missing or exceeds the bounded coverage limit."; return false; }
                }
                if (patch.HasValue && regions.Exists(region => region.PriorOutputs == null || !region.PriorOutputs.RunId.Equals(run)))
                { VegetationStatus = "Pending: Apply vegetation to the intersecting regions before preserving their placement in a patch."; return false; }
                foreach (var region in regions)
                {
                    groundPins.Add(world.ProductMemory.Acquire(region.Ground, ProductMemoryFootprint.Estimate(region.Ground), 0, "vegetation-accepted-ground"));
                    if (patch.HasValue) groundPins.Add(world.ProductMemory.Acquire(region.PriorOutputs, ProductMemoryFootprint.Estimate(region.PriorOutputs), 0,
                        "vegetation-patch-prior")); // UC-T06-03: concurrent retirement cannot unaccount prior arrays while patch workers still read them.
                }
                var water = WorldGraphWaterInput.Capture(world); var environment = CaptureEnvironmentInputs(true); // UC-T05-06: one immutable shared input capture for the entire candidate.
                water.Pin(world.ProductMemory, groundPins); environment?.Pin(world.ProductMemory, groundPins);
                ValidateWorldInputs(vegetationGraph, world.graph);
                candidate = GenerationSnapshot.Capture(vegetationGraph, world, requireOutput: true);
                VegetationStatus = "Running vegetation against accepted terrain " + run.Revision + ".";
                foreach (var region in regions)
                {
                    if (stop.StopRequested || !world.GenerationScheduler.IsCurrent(run)) throw new OperationCanceledException();
                    results.Add(await EvaluateRegionAsync(world, main, candidate, region, run, stop, water: water, environment: environment, patch: patch));
                }
                if (stop.StopRequested || !ReferenceEquals(pendingVegetation, stop) || !ReferenceEquals(world.graph, main) ||
                    !ReferenceEquals(vegetationGraph, authored) || !chunks.AreGraphVegetationRegionsCurrent(results, run) ||
                    !water.IsCurrent() || (environment != null && !environment.IsCurrent()))
                {
                    if (ReferenceEquals(pendingVegetation, stop)) VegetationStatus = "Pending: terrain changed or Run was cancelled; the previous accepted plan is retained.";
                    return false;
                }
                long next = checked(vegetationRevision + 1);
                if (!world.GenerationScheduler.TryPublish(run, () =>
                {
                    streamingStop.RequestStop(); streaming.Clear(); streamingStop = new StopToken();
                    streaming = new Queue<Coord>(); streamingTask = null;
                    StreamingVegetationFailed = false; // UC-T09-03: explicit accepted replacement retires the previous failed streaming plan.
                    chunks.AcceptGraphVegetation(results, run);
                    var old = acceptedVegetation; acceptedVegetation = candidate; candidate = null;
                    acceptedTerrain = run; acceptedMain = main; vegetationRevision = next; old?.Release();
                })) return false;
                VegetationStatus = "Accepted vegetation " + vegetationRevision + (patch.HasValue ? "; world patch in " + regions.Count + " regions" :
                    onlyCell.HasValue ? "; one world region" : "; " + regions.Count + " world regions") + "; queued for the existing scatter pump.";
                return true;
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(pendingVegetation, stop)) VegetationStatus = "Cancelled or stale terrain; the previous accepted plan is retained.";
                return false;
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(pendingVegetation, stop))
                {
                    VegetationStatus = "Vegetation Run failed: " + ex.Message;
                    if (ProductMemoryBudget.IsCapacityFailure(ex.Message)) vegetationBudgetWait = Owner.ProductMemory.LimitBytes;
                    else Debug.LogError(VegetationStatus, this);
                }
                return false;
            }
            finally
            {
                foreach (var result in results) result?.Dispose();
                foreach (var pin in groundPins) pin.Dispose();
                candidate?.Release();
                Owner.Chunks?.NotifyReadinessDependencyCompleted(); // UC-T09-03: explicit companion acceptance/cancellation also wakes stationary readiness observation.
            }
        }

        private static string ValidateVegetationPrototypes(Graph graph, ScatterPrototypeLibrary library)
        {
            bool usesShrubs = false;
            foreach (var node in graph.nodes)
            {
                if (node == null || node.disabled || !(node is IOutputNode) || node.Category != NodeCategory.Scatter) continue;
                string channel = node is Nodes.Scatter.ScatterNodeBase scatter ? scatter.Channel : null;
                bool available = library != null;
                if (channel == "trees") available &= library != null && library.trees != null && library.HasTrees;
                else if (channel == "shrubs")
                {
                    usesShrubs = true;
                    available &= library != null && library.shrubs != null && library.HasShrubs;
                }
                else if (channel == "grass" || (channel != null && channel.StartsWith("detail_", StringComparison.Ordinal)))
                    available &= library != null && library.details != null && library.HasDetails;
                else available &= library != null && library.objects != null && library.objects.Exists(item => item != null && item.prefab != null);
                if (!available) return "Pending: assign licensed " + (channel ?? node.NodeName) + " prototypes in the bound world's Scatter Library.";
            }

            if (library == null) return null;
            // UC Task 39.2: native TerrainData registers all tree and detail sources, even when the graph emits no instances for a slot.
            return FindUnsupportedSource(library.trees, item => item?.prefab, "Trees")
                ?? FindUnsupportedSource(library.details, item => item?.RenderSource as GameObject, "Grass/Details")
                ?? (usesShrubs ? FindUnsupportedSource(library.shrubs, item => item?.prefab, "Shrubs") : null);

            static string FindUnsupportedSource<T>(List<T> entries, Func<T, GameObject> prefab, string category)
            {
                if (entries == null) return null;
                for (int slot = 0; slot < entries.Count; slot++)
                {
                    var source = prefab(entries[slot]);
                    string issue = ScatterApplier.SkinnedPlantSourceIssue(source);
                    if (issue != null) return $"Pending: Scatter Library, {category} slot {slot} ({source.name}). {issue}";
                }
                return null;
            }
        }

        private static void ValidateWorldInputs(Graph companion, Graph main)
        {
            foreach (var node in companion.nodes)
            {
                if (node is WorldGraphInputNode input && !ReferenceEquals(input.mainGraph, null) && !ReferenceEquals(input.mainGraph, main))
                    throw new InvalidOperationException("World Graph Input selects a foreign/unbuilt main graph; it must use this bound world's accepted graph.");
                if (node is Nodes.Scatter.ScatterNodeBase && !node.disabled &&
                    string.IsNullOrEmpty(companion.GetInputConnection(node.id, 0).sourceNodeId))
                    throw new InvalidOperationException("Missing Height input for " + node.NodeName + "; connect accepted Final Ground before applying vegetation."); // UC-T05-03: an unwired replacement must not erase valid planting silently.
            }
        }

#if UNITY_EDITOR
        /// <summary>Evaluates authored vegetation in one resident accepted cell without publishing or changing Apply status.</summary>
        /// <param name="cell">Integer terrain cell coordinate in the bound world.</param>
        /// <param name="stop">Non-null cooperative cancellation token owned by the preview caller.</param>
        /// <returns>The caller-owned result and its memory lease. Dispose after copying any display data.</returns>
        /// <exception cref="InvalidOperationException">A required graph, prototype, accepted surface or budget is unavailable.</exception>
        /// <exception cref="OperationCanceledException">The request was cancelled or its captured inputs changed.</exception>
        internal async Task<GraphVegetationResult> PreviewVegetationRegionAsync(Coord cell, StopToken stop)
        {
            GraphExecutionGuard.RequireMainThread("Vegetation placement preview");
            stop.ThrowIfStopRequested();
            var world = Owner;
            Graph authored = vegetationGraph;
            Graph main = world != null ? world.graph : null;
            if (schemaVersion != 1 || authored == null || !authored.HasSupportedDomainMetadata || authored.Domain != UCGraphDomain.Vegetation ||
                main == null || !main.HasSupportedDomainMetadata || main.Domain != UCGraphDomain.TerrainWater)
                throw new InvalidOperationException("Bind the Vegetation Graph and the Main Node Graph to this world first.");

            var chunks = world.Chunks;
            GenerationRunId run = world.GenerationScheduler.CurrentRun;
            var regions = chunks != null ? chunks.CaptureGraphVegetationRegions(run, cell) : null;
            if (regions == null || regions.Count == 0)
                throw new InvalidOperationException("Build or load accepted ground for cell " + cell + " before sampling placement.");

            string issue = ValidateVegetationPrototypes(authored, world.scatterLibrary);
            if (issue != null) throw new InvalidOperationException(issue);
            ValidateWorldInputs(authored, main);

            // Task 39.3: share the Apply evaluator and leases, with no route into the publication pump.
            var region = regions[0];
            var leases = new List<ProductMemoryBudget.Lease>();
            var water = WorldGraphWaterInput.Capture(world);
            var environment = CaptureEnvironmentInputs(true);
            GenerationSnapshot snapshot = null;
            GraphVegetationResult result = null;
            try
            {
                leases.Add(world.ProductMemory.Acquire(region.Ground, ProductMemoryFootprint.Estimate(region.Ground), 0, "vegetation-preview-ground"));
                water.Pin(world.ProductMemory, leases);
                environment?.Pin(world.ProductMemory, leases);
                snapshot = GenerationSnapshot.Capture(authored, world, requireOutput: true);
                result = await EvaluateRegionAsync(world, main, snapshot, region, run, stop, water: water, environment: environment, placementDiagnostics: true);
                if (stop.StopRequested || this == null || world == null || chunks == null || main != world.graph || authored != vegetationGraph ||
                    !chunks.AreGraphVegetationRegionsCurrent(new[] { result }, run) || !water.IsCurrent() ||
                    (environment != null && !environment.IsCurrent()))
                    throw new OperationCanceledException();

                var preview = result;
                result = null;
                return preview;
            }
            finally
            {
                result?.Dispose();
                snapshot?.Release();
                foreach (var lease in leases) lease.Dispose();
            }
        }
#endif

        private async Task<GraphVegetationResult> EvaluateRegionAsync(UniverseCreatorObject world, Graph main, GenerationSnapshot snapshot,
            GraphVegetationRegion region, GenerationRunId run, StopToken stop, Func<Generator, bool> outputFilter = null,
            WorldGraphWaterInput water = null, WorldGraphEnvironmentInput environment = null, Rect? patch = null, bool placementDiagnostics = false)
        {
            int resolution = region.Native != null ? Math.Min(257, region.Native.heightmapResolution) : 65; // UC-T05-04: independent baseline fields use a bounded world lattice.
            var tile = new TileData(region.Cell, new CoordRect(0, 0, resolution, resolution), region.Position, region.Size, region.Size.y);
            var result = new GraphVegetationResult { Region = region, Patch = patch };
            try
            {
                tile.AttachMemory(world.ProductMemory); tile.AssignRun(run); tile.RetainGenerationInputs(snapshot);
                if (region.Ground != null) BindAcceptedInputs(tile, main, region.Ground, water, environment); // UC-T05-06: typed leases use the existing tile retirement owner.
                Graph graph = snapshot.Graph;
                // Task 39.5: authored species surface preferences also require the accepted control map, so
                // capture it even when no named-weight port is wired. A preference-only graph with no native
                // cell falls back to legacy chance rather than failing the sample.
                bool wiredNamedLayer = graph.Domain == UCGraphDomain.Vegetation && graph.connections.Exists(link =>
                    link.sourcePortIndex == WorldGraphInputNode.TerrainLayerCoveragePort &&
                    graph.GetNodeById(link.sourceNodeId) is WorldGraphInputNode input && !input.disabled &&
                    graph.GetNodeById(link.targetNodeId) is Generator target && !target.disabled);
                bool authoredSurface = graph.Domain == UCGraphDomain.Vegetation && snapshot.Ecology != null &&
                    snapshot.Ecology.DescribesSurfacePreferences() && region.Native != null;
                if (graph.Domain == UCGraphDomain.Vegetation && tile.worldGraphGround != null && (wiredNamedLayer || authoredSurface))
                {
                    stop.ThrowIfStopRequested();
                    tile.worldGraphGround.CaptureTerrainLayers(tile, region.Native);
                    result.TextureRevision = TextureRevision;
                }
                tile.SetFullWorld(snapshot.Settings.worldPos, snapshot.Settings.worldSize);
                float north = snapshot.Settings.worldSize.z > 0 ? Mathf.Clamp01((region.Position.z + region.Size.z * 0.5f -
                    snapshot.Settings.worldPos.z) / snapshot.Settings.worldSize.z) : 0.5f;
                tile.ecology = snapshot.Ecology?.ForChunk(north);
                if (tile.ecology != null && tile.worldGraphGround != null && tile.worldGraphGround.HasTerrainLayers)
                    tile.ecology.AttachSurface(tile.worldGraphGround); // Task 39.5: the worker reads only the captured managed map.
                await world.GenerationScheduler.RunWorkerAsync(run, 1, stop, () =>
                {
                    new GraphEvaluator(graph).Evaluate(tile, stop, outputFilter);
                    if (patch.HasValue) GraphVegetationPatch.Merge(region.PriorOutputs, tile.outputs, region.Position, region.Size, patch.Value, stop);
                    // UC-T06-03: immutable hole coverage is managed worker work too; only native publication stays on the main thread.
                    if (region.Ground != null) foreach (var channel in tile.outputs.scatter.Values)
                        channel.RemoveAll(instance => !region.Ground.TryGround(instance.position.x, instance.position.z, out _));
                    if (region.Ground != null) foreach (var coverage in tile.outputs.detailLayers.Values)
                        for (int z = 0; z < coverage.GetLength(0); z++)
                        {
                            if (stop.StopRequested) throw new OperationCanceledException();
                            for (int x = 0; x < coverage.GetLength(1); x++)
                                if (!region.Ground.TryGround(region.Position.x + (x + 0.5f) / coverage.GetLength(1) * region.Size.x,
                                    region.Position.z + (z + 0.5f) / coverage.GetLength(0) * region.Size.z, out _)) coverage[z, x] = 0;
                        }
                });
                if (stop.StopRequested || !world.GenerationScheduler.IsCurrent(run)) throw new OperationCanceledException();
                if (result.TextureRevision.HasValue && tile.worldGraphGround != null)
                    result.CoverageDiagnostic = tile.worldGraphGround.CapturedLayerSummary + " | " + tile.worldGraphGround.SampleSummary; // Task 39.6a: exact captured names and sampled range.
                if (tile.ecology?.SurfaceDiagnostic != null)
                    result.CoverageDiagnostic = (result.CoverageDiagnostic == null ? "" : result.CoverageDiagnostic + " | ") +
                        tile.ecology.SurfaceDiagnostic; // Task 39.5: unavailable required layers are reported, not silently ignored.
                if (placementDiagnostics) result.PlacementDecisions = CapturePlacementDecisions(graph, tile, region); // Task 39.4: preview-only bounded stage samples.
                tile.TrackProductMemory(tile.outputs, "vegetation-output");
                result.Outputs = tile.outputs; result.Memory = tile.DetachProductMemory(tile.outputs);
                return result;
            }
            catch { result.Dispose(); throw; }
            finally { tile.ReleaseProductMemory(); }
        }

        // Task 39.4: preview-only diagnostic sampling. Reads cached main-thread products after the worker has stopped;
        // nothing here changes evaluation, placement or publication, and Apply never allocates these grids.
        private static PlacementDecisionSnapshot[] CapturePlacementDecisions(Graph graph, TileData tile, GraphVegetationRegion region)
        {
            var bounds = new Rect(region.Position.x, region.Position.z, region.Size.x, region.Size.z);
            if (!(bounds.width > 0f) || !(bounds.height > 0f)) return null;
            const int Side = 33;
            PlacementStageSample height = null, slope = null;
            if (region.Ground != null)
            {
                height = new PlacementStageSample { Label = "Accepted height", Side = Side, Values = new float[Side * Side] };
                slope = new PlacementStageSample { Label = "Accepted slope", Side = Side, Values = new float[Side * Side] };
                for (int z = 0; z < Side; z++)
                    for (int x = 0; x < Side; x++)
                    {
                        float wx = bounds.x + (x + 0.5f) / Side * bounds.width;
                        float wz = bounds.y + (z + 0.5f) / Side * bounds.height;
                        int i = z * Side + x;
                        if (region.Ground.TryGround(wx, wz, out float h))
                        {
                            height.Values[i] = h;
                            slope.Values[i] = Vector3.Angle(region.Ground.GroundNormal(wx, wz), Vector3.up);
                        }
                        else { height.Values[i] = float.NaN; slope.Values[i] = float.NaN; }
                    }
            }

            List<PlacementDecisionSnapshot> decisions = null;
            foreach (var node in graph.nodes)
            {
                if (!(node is ScatterNodeBase scatter) || scatter.disabled) continue;
                var stages = new List<PlacementStageSample>();
                CollectPlacementStages(graph, tile, scatter.id, 1, 0, bounds, Side, stages,
                    new HashSet<string>(StringComparer.Ordinal));
                (decisions ??= new List<PlacementDecisionSnapshot>()).Add(new PlacementDecisionSnapshot
                {
                    Channel = scatter.Channel, Bounds = bounds, Stages = stages.ToArray(),
                    AcceptedHeight = height, AcceptedSlope = slope,
                    DensityTarget = scatter.density, MinSpacingM = scatter.minSpacing,
                    ShoreClearanceM = scatter.shoreClearanceMetres, AvoidWater = scatter.avoidWater, Seed = scatter.seed
                });
            }
            return decisions?.ToArray();
        }

        private static void CollectPlacementStages(Graph graph, TileData tile, string nodeId, int port, int depth,
            Rect bounds, int side, List<PlacementStageSample> stages, HashSet<string> seen)
        {
            if (depth > 6 || stages.Count >= 8) return;
            Connection connection = graph.GetInputConnection(nodeId, port);
            if (string.IsNullOrEmpty(connection.sourceNodeId)) return;
            if (!(graph.GetNodeById(connection.sourceNodeId) is Generator source)) return;
            string key = source.id + ":" + connection.sourcePortIndex;
            if (!seen.Add(key)) return;
            if (tile.GetCached(source.id, connection.sourcePortIndex) is Matrix matrix)
            {
                PlacementStageSample sample = SamplePlacementStage(matrix, source.NodeName, bounds, side);
                if (sample != null) stages.Add(sample);
            }
            if (source is WorldGraphInputNode input)
            {
                if (stages.Count > 0 && connection.sourcePortIndex == WorldGraphInputNode.TerrainLayerCoveragePort)
                    stages[stages.Count - 1].Label = "Named coverage · " +
                        (string.IsNullOrEmpty(input.terrainLayerName) ? "(unnamed)" : input.terrainLayerName);
                return; // a world input is a leaf; never walk the whole world graph.
            }
            if (source is VegetationRegionMaskNode) return; // its height input is not a density stage.
            Port[] ports = source.GetInputs();
            if (ports == null) return;
            for (int i = 0; i < ports.Length; i++)
                if (ports[i].direction == PortDirection.Input && ports[i].type == PortType.Matrix)
                    CollectPlacementStages(graph, tile, source.id, i, depth + 1, bounds, side, stages, seen);
        }

        private static PlacementStageSample SamplePlacementStage(Matrix matrix, string label, Rect bounds, int side)
        {
            if (matrix == null || matrix.arr == null) return null;
            var sample = new PlacementStageSample { Label = label, Side = side, Values = new float[side * side] };
            for (int z = 0; z < side; z++)
                for (int x = 0; x < side; x++)
                {
                    float wx = bounds.x + (x + 0.5f) / side * bounds.width;
                    float wz = bounds.y + (z + 0.5f) / side * bounds.height;
                    Vector2 pixel = matrix.WorldToPixel(wx, wz);
                    bool inside = pixel.x >= matrix.rect.offset.x - 0.5f && pixel.x <= matrix.rect.offset.x + matrix.rect.size.x + 0.5f &&
                                  pixel.y >= matrix.rect.offset.z - 0.5f && pixel.y <= matrix.rect.offset.z + matrix.rect.size.z + 0.5f;
                    sample.Values[z * side + x] = inside ? matrix.GetInterpolated(pixel.x, pixel.y) : float.NaN; // Task 39.4: no edge clamping outside a stage's coverage.
                }
            return sample;
        }

        // Task 38: one refresh per binding/settlement, using the existing domain runners.
        private void ObserveCompanionBindings()
        {
            var world = Owner;
            var run = world.GenerationScheduler.CurrentRun;
            bool mainChanged = observedMain != world.graph || !observedRun.Equals(run);
            if (mainChanged || observedVegetation != vegetationGraph)
            { refreshVegetation = vegetationGraph != null; vegetationBudgetWait = 0; }
            if (mainChanged || observedLighting != lightingGraph)
            { refreshLighting = lightingGraph != null; lightingBudgetWait = 0; }
            if (mainChanged || observedTexture != textureGraph)
            { refreshTexture = textureGraph != null; textureBudgetWait = 0; }
            observedMain = world.graph; observedRun = run;
            observedVegetation = vegetationGraph; observedLighting = lightingGraph; observedTexture = textureGraph;
        }

        internal void PumpCompanionRefresh(Func<UCWorldGraphBindings, bool> pumpTexture = null,
            Func<UCWorldGraphBindings, Task<bool>> runVegetation = null)
        {
            if (!isActiveAndEnabled || Owner == null || !Owner.isActiveAndEnabled) return;
            ObserveCompanionBindings();
            if (Owner.graph == null || !Owner.GenerationScheduler.IsCurrent(observedRun)) return;
            if (vegetationBudgetWait != 0 || lightingBudgetWait != 0 || textureBudgetWait != 0)
            {
                long limit = Owner.ProductMemory.LimitBytes;
                if (vegetationBudgetWait != 0 && limit > vegetationBudgetWait)
                { vegetationBudgetWait = 0; refreshVegetation = vegetationGraph != null; }
                if (lightingBudgetWait != 0 && limit > lightingBudgetWait)
                { lightingBudgetWait = 0; refreshLighting = lightingGraph != null; }
                if (textureBudgetWait != 0 && limit > textureBudgetWait)
                { textureBudgetWait = 0; refreshTexture = textureGraph != null; }
            }
            var chunks = Owner.Chunks;
            if (IsLightingRunning || IsVegetationRunning) return;
            bool runLighting = refreshLighting && lightingBudgetWait == 0;
            bool runPlants = refreshVegetation && vegetationBudgetWait == 0;
            if (runLighting || runPlants || (TextureRefreshPending && pumpTexture != null))
            {
                if (chunks == null || chunks.IsGenerating) return;
                if (chunks.RestoreNextCompanionGround(observedRun, out string restoreDiagnostic)) return;
                if (restoreDiagnostic != null || !chunks.HasCompanionGround(observedRun))
                {
                    restoreDiagnostic ??= chunks.CompanionGroundPending(observedRun);
                    if (refreshLighting) LightingStatus = restoreDiagnostic;
                    if (refreshVegetation) VegetationStatus = restoreDiagnostic;
                    if (TextureRefreshPending && pumpTexture != null) TextureStatus = restoreDiagnostic;
                    return;
                }
                if (runLighting)
                {
                    _ = RunLightingAsync();
                    return;
                }
            }
            if (pumpTexture != null && pumpTexture(this)) return;
            if (runPlants) _ = runVegetation != null ? runVegetation(this) : RunVegetationAsync();
        }

        internal bool TextureRefreshPending => refreshTexture && textureBudgetWait == 0;

        internal bool TakeTextureRefresh()
        {
            ObserveCompanionBindings();
            if (!TextureRefreshPending) return false;
            refreshTexture = false;
            return true;
        }

        internal void QueueTextureRefresh() => refreshTexture = textureGraph != null;

        internal void SetTextureBakeStatus(string status, long attemptedLimit)
        {
            TextureStatus = status;
            if (ProductMemoryBudget.IsCapacityFailure(status)) textureBudgetWait = attemptedLimit;
        }

        internal void QueueRestoredCompanionGround()
        {
            refreshTexture |= textureGraph != null;
            refreshLighting |= lightingGraph != null && (acceptedLighting == null || lightingUsesGround);
            refreshVegetation |= vegetationGraph != null;
        }

        internal void OnGroundAccepted(ChunkManager chunks, Coord cell)
        {
            RetireStaleSurfaces(); // UC-T05-06: replacement/unload cannot indefinitely pin obsolete material regions.
            InvalidateLightingGround(); // UC-T05-04: a same-revision seam/re-cut cannot keep serving old environment ground fields.
            refreshTexture = textureGraph != null;
            if (lightingGraph != null && (acceptedLighting == null || lightingUsesGround)) refreshLighting = true;
            if (vegetationGraph != null && !UsesAcceptedVegetationGround) refreshVegetation = true;
            if (acceptedVegetation == null) return;
            RefreshVegetationDependencies();
            if (!ReferenceEquals(Owner.graph, acceptedMain) || !Owner.GenerationScheduler.IsCurrent(acceptedTerrain)) return;
            QueueVegetationRegion(chunks, cell); // UC-T06-11: ground and accepted-water events share exactly one streaming owner.
        }

        internal void OnAcceptedWaterChanged(Bounds changed)
        {
            if (!isActiveAndEnabled || !UsesAcceptedVegetationGround) return;
            var chunks = Owner.Chunks;
            if (chunks == null) return;
            float reach = acceptedVegetation.Ecology != null ? Mathf.Max(0f, acceptedVegetation.Ecology.settings.waterSearchRadiusM) : 0f;
            foreach (var region in chunks.CaptureGraphVegetationRegions(acceptedTerrain))
                if (WaterChangeAffectsRegion(changed, new Rect(region.Position.x, region.Position.z, region.Size.x, region.Size.z), reach))
                    QueueVegetationRegion(chunks, region.Cell);
        }

        internal static bool WaterChangeAffectsRegion(Bounds changed, Rect region, float reach)
        {
            // UC-T06-11: conservative XZ proximity reach; preserve every unaffected region and avoid reacting to animated waves.
            return changed.min.x - reach <= region.xMax && changed.max.x + reach >= region.xMin &&
                changed.min.z - reach <= region.yMax && changed.max.z + reach >= region.yMin;
        }

        private void QueueVegetationRegion(ChunkManager chunks, Coord cell)
        {
            chunks.RequireReadinessRefresh(cell); // UC-T09-03: ground/water-dependent region replacement must not reveal its old placement.
            if (!streaming.Contains(cell)) streaming.Enqueue(cell);
            if (streamingTask == null || streamingTask.IsCompleted) streamingTask = StreamVegetationAsync(chunks, streamingStop, streaming);
        }

        private async Task StreamVegetationAsync(ChunkManager chunks, StopToken stop, Queue<Coord> queue)
        {
            var snapshot = acceptedVegetation;
            Graph main = acceptedMain;
            GenerationRunId run = acceptedTerrain;
            using (snapshot.Acquire())
            {
                try
                {
                    while (!stop.StopRequested && queue.Count > 0 && Owner.GenerationScheduler.IsCurrent(run))
                    {
                        var water = WorldGraphWaterInput.Capture(Owner); var environment = CaptureEnvironmentInputs(true); // UC-T05-06: streaming also consumes accepted water/environment.
                        var regions = chunks.CaptureGraphVegetationRegions(run, queue.Dequeue());
                        foreach (var region in regions)
                        {
                            using (var result = await EvaluateRegionAsync(Owner, main, snapshot, region, run, stop, water: water, environment: environment))
                            {
                                var batch = new[] { result };
                                if (!stop.StopRequested && ReferenceEquals(snapshot, acceptedVegetation) && chunks.AreGraphVegetationRegionsCurrent(batch, run) &&
                                    water.IsCurrent() && (environment == null || environment.IsCurrent()))
                                    Owner.GenerationScheduler.TryPublish(run, () => chunks.AcceptGraphVegetation(batch, run));
                                else if (!stop.StopRequested && ReferenceEquals(snapshot, acceptedVegetation) && Owner.GenerationScheduler.IsCurrent(run))
                                {
                                    StreamingVegetationFailed = true;
                                    VegetationStatus = "Vegetation streaming held: accepted ground/water/environment changed during evaluation; rebuild the dependent region.";
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { /* A replaced accepted plan keeps ownership until this lease retires. */ }
                catch (Exception ex)
                {
                    if (ReferenceEquals(snapshot, acceptedVegetation))
                    { StreamingVegetationFailed = true; VegetationStatus = "Vegetation streaming failed: " + ex.Message; Debug.LogError(VegetationStatus, this); }
                }
                finally { chunks.NotifyReadinessDependencyCompleted(); } // UC-T09-03: wake stationary presentation even when the async worker is the last outstanding owner.
            }
        }

        private void OnDisable()
        {
#if UNITY_EDITOR
            editorBindings.Remove(this);
#endif
            CancelVegetation(); streamingStop.RequestStop(); streaming.Clear();
            acceptedVegetation?.Release(); acceptedVegetation = null; acceptedMain = null;
            RetireLightingGraphs(); // UC-T05-04: both companion domains retire under their existing world binding lifetime.
            RetireGraphProducts(); // UC-T05-06: independently pinned consumers survive producer retirement.
            RetireTextureQuality(); // UC-T07-11: retire only this world's per-terrain sampling overrides and reusable block reservation.
        }

        private void OnDestroy() => OnDisable(); // UC-T05-03: idempotent retirement also covers explicit component destruction.

        private void OnEnable()
        {
#if UNITY_EDITOR
            editorBindings.Add(this); // Task 38: late component creation is visible on the next Editor pump.
#endif
            InitializeTextureQuality(); // UC-T07-11: restored Player/Play lifetimes register already-applied materials without rerunning either graph.
            observedRun = default; // The next update recaptures saved bindings after a component/lifetime restart.
            if (acceptedVegetation == null) VegetationStatus = "Pending: vegetation activates when this world has accepted ground.";
        }
    }
}
