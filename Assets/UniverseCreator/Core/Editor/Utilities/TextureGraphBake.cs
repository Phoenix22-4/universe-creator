// UC-T07-09: capture one graph revision and stage each region against its own accepted fields.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Texturing;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Utilities
{
    internal sealed class TextureBakeCache : IDisposable
    {
        internal sealed class Region
        {
            internal ProductMemoryBudget Memory;
            internal Vector3 Position, Size;
            internal CoordRect Rect;
            internal Guid GroundVersion;
            internal Func<bool> InputsCurrent;
            internal readonly Dictionary<string, RetainedProduct> Products = new Dictionary<string, RetainedProduct>();
        }
        private readonly Dictionary<UnityEngine.Terrain, Region> regions = new Dictionary<UnityEngine.Terrain, Region>();
        private readonly ProductMemoryBudget standaloneMemory = new ProductMemoryBudget(512L * 1024 * 1024); // UC-T07-09: warm standalone bakes share the same admitted owner.
        private Graph graph;
        internal ProductMemoryBudget MemoryFor(UniverseCreatorObject world) => world != null ? world.ProductMemory : standaloneMemory;
        internal Dictionary<string, RetainedProduct> ForRegion(Graph source, UnityEngine.Terrain terrain, TileData tile, Guid version, Func<bool> inputsCurrent)
        {
            if (!ReferenceEquals(graph, source)) { Dispose(); graph = source; }
            if (!regions.TryGetValue(terrain, out Region region))
            {
                if (regions.Count >= 256) throw new InvalidOperationException("Texture bake cache exceeds 256 terrain regions.");
                region = new Region(); regions.Add(terrain, region);
            }
            if (!ReferenceEquals(region.Memory, tile.MemoryBudget) || region.Position != tile.worldPos || region.Size != tile.worldSize ||
                !region.Rect.Equals(tile.rect) || region.GroundVersion != version || (region.InputsCurrent != null && !region.InputsCurrent()) || region.Products.Count > 4096)
            { Forget(region); region.Memory = tile.MemoryBudget; region.Position = tile.worldPos; region.Size = tile.worldSize; region.Rect = tile.rect; region.GroundVersion = version; }
            region.InputsCurrent = inputsCurrent;
            return new Dictionary<string, RetainedProduct>(region.Products); // UC-T07-09: cancelled staging cannot overwrite the last accepted cache.
        }
        internal void Accept(UnityEngine.Terrain terrain, TileData tile)
        {
            Region region = regions[terrain];
            tile.AcceptRetainedProducts(region.Products); region.Products.Clear();
            foreach (var product in tile.retained) region.Products.Add(product.Key, product.Value);
        }
        private static void Forget(Region region)
        {
            foreach (RetainedProduct product in region.Products.Values) region.Memory?.Forget(product.memoryEntry);
            region.Products.Clear();
        }
        public void Dispose() { foreach (Region region in regions.Values) Forget(region); regions.Clear(); graph = null; }
    }

    internal sealed class TextureGraphBake : IDisposable
    {
        private static readonly HashSet<TextureGraphBake> active = new HashSet<TextureGraphBake>(); // UC-T07-10: scene/reload/shutdown retires captured bakes through this same owner.
        private static readonly Dictionary<UniverseCreatorObject, object> explicitRequests = new Dictionary<UniverseCreatorObject, object>();
        private static TextureGraphBake automatic;
        private sealed class Region
        {
            internal UnityEngine.Terrain Terrain;
            internal TerrainData Native;
            internal TileData Tile;
            internal RiverChannelSnapshot Ground;
            internal IncrementalGraphEvaluation Evaluation;
            internal Vector3 Position, Size;
        }
        private readonly Graph source;
        private readonly Graph mainGraph;
        private readonly UniverseCreatorObject world;
        private readonly GenerationSnapshot snapshot;
        private readonly GenerationRunId run;
        private readonly StopToken stop;
        private readonly TextureBakeCache cache;
        private readonly Func<bool> graphCurrent;
        private readonly UCWorldGraphBindings automaticBinding;
        private readonly WorldGraphWaterInput water;
        private readonly WorldGraphEnvironmentInput environment;
        private readonly List<Region> regions = new List<Region>();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly bool separateRegionAssets;
        private int index;
        private bool disposed;
        internal string Status { get; private set; }
        internal bool IsComplete { get; private set; }
        internal bool Succeeded { get; private set; }
        internal int AppliedRegions { get; private set; }
        internal long AttemptedLimit { get; private set; }
        internal bool NeedsRefresh { get; private set; }

        internal TextureGraphBake(Graph graph, UnityEngine.Terrain selected, UniverseCreatorObject selectedWorld, int resolution,
            TextureBakeCache cache, Graph expectedMain = null, UCWorldGraphBindings automaticBinding = null)
        {
            GraphExecutionGuard.RequireMainThread("Texture Run/Apply capture");
            if (graph == null || cache == null || (selectedWorld == null && (selected == null || selected.terrainData == null)))
                throw new ArgumentException("Select a Texture Graph and a UC world or standalone terrain.");
            if (resolution != 129 && resolution != 257 && resolution != 513) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (!graph.HasSupportedDomainMetadata || (graph.Domain != UCGraphDomain.TextureMaterialShader && graph.Domain != UCGraphDomain.LegacyMixed)) // UC-T07-09: actual serialized Texture Graph domain.
                throw new ArgumentException("Select an explicit Texture Graph or migrate the legacy graph.");
            source = graph; this.cache = cache; this.automaticBinding = automaticBinding;
            var terrainWorld = selected != null ? selected.GetComponentInParent<UniverseCreatorObject>(true) : null;
            if (selectedWorld != null && selected != null && terrainWorld != selectedWorld)
                throw new ArgumentException("Choose a terrain owned by the selected UC world.");
            world = selectedWorld != null ? selectedWorld : terrainWorld;
            mainGraph = world != null ? world.graph : null;
            if (expectedMain != null && expectedMain != mainGraph)
                throw new ArgumentException("Select the Main Node Graph assigned to the target UC world.");
            bool explicitWorldGraph = world != null && graph.Domain == UCGraphDomain.TextureMaterialShader;
            if (explicitWorldGraph && (mainGraph == null || !mainGraph.HasSupportedDomainMetadata || mainGraph.Domain != UCGraphDomain.TerrainWater))
                throw new ArgumentException("Assign a Main Node Graph with the TerrainWater domain to the target UC world.");
            run = world != null ? world.GenerationScheduler.CurrentRun : default;
            stop = world != null ? world.GenerationScheduler.CreateStopToken(run) : new StopToken();
            graphCurrent = GraphPreviewScheduler.CaptureDependencies(graph, 4096);
            try
            {
                snapshot = GenerationSnapshot.CaptureForDomains(graph, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu, world, true);
                bool acceptedRequired = TextureFunctionCallNode.UsesAcceptedWorldInputs(snapshot.Graph);
                if (acceptedRequired && world == null) throw new InvalidOperationException("Bind this graph to a UC world and Run its Main Graph to publish accepted ground.");
                water = world != null ? WorldGraphWaterInput.Capture(world) : null;
                var bindings = world != null ? world.GetComponent<UCWorldGraphBindings>() : null;
                environment = bindings?.CaptureEnvironmentInputs(true);
                UnityEngine.Terrain[] targets = world != null ? Array.FindAll(world.GetComponentsInChildren<UnityEngine.Terrain>(true),
                    terrain => terrain.GetComponentInParent<UniverseCreatorObject>(true) == world) : new[] { selected }; // UC-T07-09: nested foreign worlds retain their own Apply authority.
                separateRegionAssets = targets.Length > 1;
                var memory = cache.MemoryFor(world);
                AttemptedLimit = memory.LimitBytes;
                int acceptedTargets = 0;
                foreach (UnityEngine.Terrain terrain in targets)
                {
                    if (terrain == null || terrain.terrainData == null) continue;
                    var position = terrain.transform.position;
                    var size = terrain.terrainData.size;
                    Vector3 centre = position + size * 0.5f;
                    RiverChannelSnapshot ground = null;
                    if (explicitWorldGraph)
                    {
                        // Task 38: released, stale and unaccepted holders never block ready regions or receive their materials.
                        if (!RiverChannelRegistry.TryGetCommittedSnapshot(world, centre.x, centre.z, out ground) ||
                            !ground.Run.Equals(run) || !world.GenerationScheduler.IsCurrent(run) ||
                            !ground.Bounds.Equals(new Rect(position.x, position.z, size.x, size.z)) ||
                            !RiverChannelRegistry.OwnsMainGraph(ground, mainGraph)) continue;
                        acceptedTargets++;
                        if (automaticBinding != null && automaticBinding.HasTextureFor(graph, ground, terrain)) continue;
                    }
                    if (regions.Count == 256) throw new InvalidOperationException("Texture Run/Apply supports up to 256 accepted terrain regions.");
                    var tile = new TileData(Coord.Zero, new CoordRect(0, 0, resolution, resolution), terrain.transform.position, terrain.terrainData.size, terrain.terrainData.size.y);
                    tile.AttachMemory(memory); tile.AssignRun(run); tile.RetainGenerationInputs(snapshot);
                    if (world != null) tile.SetFullWorld(snapshot.Settings.worldPos, snapshot.Settings.worldSize); // Accepted world origin includes the authored origin offset.
                    var region = new Region { Terrain = terrain, Native = terrain.terrainData, Tile = tile, Position = position, Size = size };
                    regions.Add(region);
                    if (explicitWorldGraph)
                    {
                        if (!WorldGraphProducts.TryAcquireGround(world, mainGraph, centre, out var handle, out var diagnostic))
                            throw new InvalidOperationException(diagnostic);
                        tile.OwnGraphInput(handle);
                        if (!handle.TryGet(run, GraphProductUnits.WorldMetres, out region.Ground)) throw new InvalidOperationException("Pending: accepted terrain changed during capture.");
                        if (bindings != null) bindings.BindAcceptedInputs(tile, mainGraph, region.Ground, water, environment);
                        else tile.BindWorldGraphInputs(mainGraph, region.Ground, water, environment);
                    }
                    else if (acceptedRequired) throw new InvalidOperationException("Migrate this world-input graph to the Texture domain before Run/Apply.");
                    Guid version = region.Ground?.GroundVersion ?? Guid.Empty;
                    tile.retained = cache.ForRegion(source, terrain, tile, version, () => InputsCurrent(region));
                    region.Evaluation = new IncrementalGraphEvaluation(snapshot.Graph, tile, stop);
                }
                if (regions.Count == 0)
                {
                    if (acceptedTargets == 0) throw new InvalidOperationException("Pending: waiting for loaded, accepted terrain from this world's Main Node Graph.");
                    Finish(true, "Texture Graph is current on the loaded accepted terrain.");
                    return;
                }
                Status = "Run: captured " + regions.Count + " terrain regions; applied materials are unchanged while baking.";
                active.Add(this);
            }
            catch { Dispose(); throw; }
        }

        private static bool HasCommittedDomains(OutputBag outputs)
        {
            if (outputs == null) return false;
            foreach (var pair in outputs.materialDomains)
                if (pair.Value != null && !pair.Value.PreviewOnly) return true;
            return false;
        }

        private bool InputsCurrent(Region region)
        {
            if (region.Terrain == null || region.Native == null || region.Terrain.terrainData != region.Native ||
                region.Terrain.transform.position != region.Position || region.Native.size != region.Size) return false;
            if (world == null) return !run.IsAssigned;
            if (world.graph != mainGraph || !world.GenerationScheduler.IsCurrent(run) ||
                (automaticBinding != null && (!automaticBinding.isActiveAndEnabled || automaticBinding.TextureGraph != source)) ||
                (water != null && !water.IsCurrent()) || (environment != null && !environment.IsCurrent())) return false;
            if (region.Ground == null) return true;
            Vector3 centre = region.Position + region.Size * 0.5f;
            return RiverChannelRegistry.TryGetCommittedSnapshot(world, centre.x, centre.z, out var current) &&
                current.GroundVersion == region.Ground.GroundVersion && RiverChannelRegistry.OwnsMainGraph(current, mainGraph);
        }

        internal void Pump()
        {
            if (disposed || IsComplete) return;
            AttemptedLimit = cache.MemoryFor(world).LimitBytes;
            try
            {
                if (stop.StopRequested) { Finish(false, "Texture bake cancelled; previously applied materials remain available."); return; }
                if (!graphCurrent()) { NeedsRefresh = true; Finish(false, "Pending: graph/function settings changed. Run/Apply again to use the new revision."); return; }
                foreach (Region region in regions)
                    if (!InputsCurrent(region)) { NeedsRefresh = true; Finish(false, "Pending: accepted world inputs or terrain bounds changed. Run/Apply again."); return; }
                var slice = Stopwatch.StartNew();
                while (index < regions.Count && slice.Elapsed.TotalMilliseconds < 3 && !stop.StopRequested)
                {
                    Region region = regions[index];
                    region.Evaluation.StepNext();
                    if (region.Evaluation.IsComplete)
                    {
                        if (region.Tile.outputs.surface == null)
                        {
                            // UC-T40.2: a Material Domain graph commits through this same captured revision; terrain
                            // materials stay untouched whenever the graph has no Shader Output.
                            if (region.Tile.outputs.materialDomains.Count == 0)
                                throw new InvalidOperationException("Connect a Shader Output or a Material Domain Output before applying.");
                            foreach (var pair in region.Tile.outputs.materialDomains)
                            {
                                MaterialDomainProduct domain = pair.Value;
                                if (domain == null || domain.PreviewOnly) continue;
                                try { domain.Validate(); }
                                catch (ArgumentException error)
                                { throw new InvalidOperationException("Material Domain " + domain.Domain + ": " + error.Message, error); }
                            }
                        }
                        else
                        {
                            region.Tile.outputs.surface.ValidateTextureChannels();
                            bool existing = region.Tile.outputs.surfaceShaderTarget == (int)ShaderTarget.ExistingMaterial;
                            Shader shader = existing ? region.Terrain.materialTemplate?.shader : Shader.Find(UCShaderProps.ShaderName);
                            if (shader == null) throw new InvalidOperationException("Assign the requested shader/material before Run/Apply.");
                            ShaderOutputDescriptor.ValidateProperties(region.Tile.outputs.surface, shader, existing);
                        }
                        index++;
                    }
                }
                if (index < regions.Count)
                {
                    var current = regions[index];
                    Status = "Baking region " + (index + 1) + "/" + regions.Count + ": " + current.Evaluation.Completed + "/" + current.Evaluation.Total + " node outputs. Cancel keeps applied materials.";
                    return;
                }
                // All graph/pixel work finishes before the commit. Unity's asset/terrain writes remain one
                // bounded main-thread commit, with no yield or cancellation between coherent region assignments.
                foreach (Region region in regions) cache.Accept(region.Terrain, region.Tile);
                var binding = world != null ? world.GetComponent<UCWorldGraphBindings>() : null;
                if (world != null && source.Domain == UCGraphDomain.TextureMaterialShader && binding == null) binding = Undo.AddComponent<UCWorldGraphBindings>(world.gameObject);
                // UC-T40.2: commit domain consumers once, before any terrain write, so a missing target or
                // renderer feature leaves the accepted terrain material untouched.
                bool hasDomains = HasCommittedDomains(regions[0].Tile.outputs);
                if (hasDomains && !UCMaterialDomainApplier.Apply(regions[0].Tile.outputs, regions[0].Tile.MemoryBudget))
                    throw new InvalidOperationException("Material Domain Apply failed. Inspect the selected target, required consumer and installed renderer features.");
                bool anySurface = false;
                foreach (Region region in regions)
                {
                    // UC-T39.1: accepted cells keep their asset identity when they stream in alone.
                    if (region.Ground != null || separateRegionAssets)
                    {
                        string owner = region.Ground != null ? region.Ground.OwnerId : regions.IndexOf(region).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        using (var digest = System.Security.Cryptography.SHA256.Create())
                        {
                            string suffix = BitConverter.ToString(digest.ComputeHash(System.Text.Encoding.UTF8.GetBytes(owner))).Replace("-", string.Empty);
                            // Separate region folders preserve spatially baked layer references; sharing one layer asset
                            // would overwrite every prior cell with the final cell's maps. The full owner digest is path-safe.
                            region.Tile.outputs.surfaceOutputFolder = ShaderOutputNode.SanitiseFolder(region.Tile.outputs.surfaceOutputFolder) + "/Region_" + suffix;
                        }
                    }
                    if (region.Tile.outputs.surface != null)
                    {
                        if (!UCTextureGraphApplier.Apply(region.Tile.outputs, region.Terrain, region.Tile.MemoryBudget, out SurfaceProduct surface))
                            throw new InvalidOperationException("Material Apply failed for " + region.Terrain.name + ". Inspect the graph's shader/resources and retry Run/Apply.");
                        if (binding != null && region.Ground != null && source.Domain == UCGraphDomain.TextureMaterialShader)
                            binding.AcceptTexture(source, region.Ground, surface, region.Terrain);
                        anySurface = true;
                    }
                    AppliedRegions++;
                }
                if (binding != null) EditorUtility.SetDirty(binding);
                AssetDatabase.SaveAssets();
                string commit = anySurface || !hasDomains ? "terrain regions" : "regions (Material Domain only)";
                Finish(true, "Applied captured Texture Graph to " + AppliedRegions + " " + commit + " in " + elapsed.Elapsed.TotalMilliseconds.ToString("F1") + " ms elapsed. Shader parameter edits can use their runtime parameter path.");
            }
            catch (Exception error) { Finish(false, error.Message + (AppliedRegions > 0 ? " " + AppliedRegions + " completed regions remain applied; retry the whole world." : string.Empty)); }
        }

        internal void Cancel() => stop?.RequestStop();

        // Task 38: an explicit budget retry keeps its chosen size without racing bound Apply.
        internal static bool ReserveExplicit(UniverseCreatorObject world, object requester)
        {
            if (world == null) return true;
            if (explicitRequests.TryGetValue(world, out var existing)) return ReferenceEquals(existing, requester);
            CancelAutomaticFor(world);
            explicitRequests.Add(world, requester);
            return true;
        }

        internal static bool OwnsExplicit(UniverseCreatorObject world, object requester) =>
            ReferenceEquals(world, null) || (world != null && explicitRequests.TryGetValue(world, out var existing) && ReferenceEquals(existing, requester));

        internal static void ReleaseExplicit(UniverseCreatorObject world, object requester)
        {
            if (!ReferenceEquals(world, null) && explicitRequests.TryGetValue(world, out var existing) && ReferenceEquals(existing, requester))
                explicitRequests.Remove(world);
        }

        internal static bool PumpBoundWorld(UCWorldGraphBindings binding)
        {
            foreach (var bake in active) if (bake.world == binding.Owner) return true;
            if (explicitRequests.ContainsKey(binding.Owner)) return false;
            if (automatic != null) return binding.TextureRefreshPending;
            if (!binding.TakeTextureRefresh() || binding.TextureGraph == null) return false;

            var cache = new TextureBakeCache(); // Task 38: release retained work when each automatic bake finishes.
            long attemptedLimit = binding.Owner.ProductMemory.LimitBytes;
            try
            {
                automatic = new TextureGraphBake(binding.TextureGraph, null, binding.Owner, 257, cache, binding.Owner.graph, binding);
                binding.SetTextureBakeStatus(automatic.Status, attemptedLimit);
                return true;
            }
            catch (Exception error)
            {
                cache.Dispose();
                binding.SetTextureBakeStatus(error.Message, attemptedLimit);
                return false;
            }
        }

        internal static void PumpAutomatic()
        {
            if (automatic == null) return;
            automatic.Pump();
            var binding = automatic.automaticBinding;
            if (binding != null)
            {
                binding.SetTextureBakeStatus(automatic.Status, automatic.AttemptedLimit);
                if (automatic.NeedsRefresh && binding.TextureGraph == automatic.source) binding.QueueTextureRefresh();
            }
            if (automatic.IsComplete) RetireAutomatic();
        }

        internal static void CancelAutomaticFor(UniverseCreatorObject world)
        {
            if (automatic != null && automatic.world == world) RetireAutomatic();
        }

        private static void RetireAutomatic()
        {
            automatic.Dispose();
            automatic.cache.Dispose();
            automatic = null;
        }

        internal static void CancelAll()
        {
            foreach (var bake in new List<TextureGraphBake>(active))
                bake.Finish(false, "Texture bake retired for scene/Play mode/reload/shutdown; Run/Apply again when ready."); // UC-T07-10: no pending GPU readback or partially evaluated tile survives.
            if (automatic != null) RetireAutomatic();
            explicitRequests.Clear();
        }
        private void Finish(bool success, string message) { Succeeded = success; IsComplete = true; Status = message; Dispose(); }
        public void Dispose()
        {
            if (disposed) return; disposed = true; stop?.RequestStop(); active.Remove(this);
            foreach (Region region in regions) region.Tile.ReleaseProductMemory(); snapshot?.Release();
        }
    }
}
