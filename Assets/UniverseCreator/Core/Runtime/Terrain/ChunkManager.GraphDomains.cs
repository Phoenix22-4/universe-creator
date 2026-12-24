// UC-T05-03: companion planting reuses accepted cells and the existing scatter commit/streaming pump.
using System;
using System.Collections.Generic;
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    internal sealed class GraphVegetationRegion
    {
        internal Coord Cell;
        internal TerrainData Native;
        internal Vector3 Position, Size;
        internal RiverChannelSnapshot Ground;
        internal OutputBag PriorOutputs; // UC-T06-03: captured accepted placement for a patch; publication rejects concurrent replacement.
    }

    internal sealed class GraphVegetationResult : IDisposable
    {
        internal GraphVegetationRegion Region;
        internal OutputBag Outputs;
        internal ProductMemoryBudget.Lease Memory;
        internal Rect? Patch;
        internal long? TextureRevision; // Task 39: only results that sample painted terrain depend on a texture Apply.
        internal string CoverageDiagnostic; // Task 39.6a: names the captured layer set when a named-weight sample is empty.
        internal PlacementDecisionSnapshot[] PlacementDecisions; // Task 39.4: bounded per-stage samples for the placement preview only.
        public void Dispose() { Memory?.Dispose(); Memory = null; Outputs = null; PlacementDecisions = null; }
    }

    // Task 39.4: one bounded grid per placement stage plus the accepted ground, captured only for preview.
    internal sealed class PlacementStageSample
    {
        internal string Label;
        internal int Side;
        internal float[] Values;

        internal bool TryRead(float u, float v, out float value)
        {
            value = float.NaN;
            if (Values == null || Side < 2) return false;
            int x = Mathf.Clamp(Mathf.FloorToInt(u * Side), 0, Side - 1);
            int z = Mathf.Clamp(Mathf.FloorToInt(v * Side), 0, Side - 1);
            value = Values[z * Side + x];
            return !float.IsNaN(value);
        }
    }

    internal sealed class PlacementDecisionSnapshot
    {
        internal string Channel;
        internal Rect Bounds;
        internal PlacementStageSample[] Stages; // Task 39.4: named upstream masks plus density/biome, in graph order.
        internal PlacementStageSample AcceptedHeight, AcceptedSlope;
        internal float DensityTarget, MinSpacingM, ShoreClearanceM;
        internal bool AvoidWater;
        internal int Seed;
    }

    public partial class ChunkManager
    {
        [SerializeField, HideInInspector] private Graph savedCompanionMain;
        private long restoreCompanionBlockedLimit;
        internal bool HasSavedCompanionGround => savedCompanionMain != null;

        // Task 38: restore a bounded native cell per pump and preserve live registry products when they already exist.
        internal bool RestoreNextCompanionGround(GenerationRunId run, out string diagnostic)
        {
            diagnostic = null;
            var world = Owner;
            var main = savedCompanionMain;
#if UNITY_EDITOR
            if (HasAcceptedTerrainArchive)
                main = sceneTerrainArchive != null ? acceptedTerrainArchive.MainGraph : null;
#endif
            if (main == null || main != world.graph || !world.GenerationScheduler.IsCurrent(run)) return false;
            foreach (var chunk in pool)
            {
                if (!chunk.resident || !HasAcceptedTerrain(world, chunk) || chunk.restoredAcceptedData != chunk.data || chunk.appliedHeights == null ||
                    !IsLiveCell(world, chunk)) continue;
                string key = "chunk:" + chunk.cell.x + ":" + chunk.cell.z;
                // GWTS D46: a per-cell accepted ground snapshot published for this cell's own bounds
                // (world_rehydrate_rivers after reopen) is already the full owner; adopt it instead of
                // re-publishing a bare ground record over it, which shadowed the river channels for
                // the texture/lighting/vegetation inputs.
                if (chunk.publicationOwner == null)
                {
                    var cpos = chunk.terrain.transform.position; var csize = chunk.data.size;
                    if (RiverChannelRegistry.TryGetCommittedSnapshot(world, cpos.x + csize.x * 0.5f, cpos.z + csize.z * 0.5f, out var adopted) &&
                        adopted.OwnerId == key && adopted.Run.Equals(run) && RiverChannelRegistry.OwnsMainGraph(adopted, world.graph) &&
                        adopted.Bounds.xMin == cpos.x && adopted.Bounds.yMin == cpos.z &&
                        adopted.Bounds.width == csize.x && adopted.Bounds.height == csize.z)
                    {
                        chunk.publicationOwner = key;
                        chunk.publicationRun = run;
                        restoreCompanionBlockedLimit = 0;
                        return true;
                    }
                }
                // GWTS D49: an owner from an earlier revision cannot satisfy the current run's companion
                // ground; republish the same cell under the current run instead of skipping it forever.
                if (chunk.publicationOwner != null && chunk.publicationRun.Equals(run)) continue;
                long limit = world.ProductMemory.LimitBytes;
                if (limit <= restoreCompanionBlockedLimit)
                {
                    diagnostic = "Accepted ground restore is waiting for a higher Generated Payload Budget.";
                    break;
                }
                try
                {
                    // D49: pass the world's live graph wrapper (Unity-equal to main) so the registry
                    // identity check OwnsMainGraph(snapshot, Owner.graph) matches after a domain reload.
                    // D49 archive: restore the cell WITH the solved channels when the Editor archive matches
                    // this world, so river water and trench relief survive a domain reload without a re-solve.
                    ChannelGraphPublication[] archiveChannels = RiverChannelPublicationArchive.TryGet(Owner);
                    if (!GraphPublicationCommit.RestoreGround(world, run, world.graph, key, chunk.terrain, chunk.appliedHeights,
                        archiveChannels, world.maxHeightMeters)) return false;
                    chunk.publicationOwner = key;
                    chunk.publicationRun = run;
                    restoreCompanionBlockedLimit = 0;
                    return true;
                }
                catch (InvalidOperationException error) when (ProductMemoryBudget.IsCapacityFailure(error.Message))
                {
                    restoreCompanionBlockedLimit = limit;
                    diagnostic = "Accepted ground restore is waiting for a higher Generated Payload Budget. " + error.Message;
                    return false;
                }
            }
            return false;
        }

        internal bool HasCompanionGround(GenerationRunId run)
        {
            foreach (var chunk in pool)
                if (HasAcceptedTerrain(Owner, chunk) && TryGetCompanionGround(chunk, run, out _))
                    return true;
            return false;
        }

        internal string CompanionGroundPending(GenerationRunId run)
        {
            foreach (var chunk in pool)
            {
                if (!HasAcceptedTerrain(Owner, chunk)) continue;
                if (chunk.publicationRun.Equals(run) && chunk.publicationOwner != null)
                    return "Pending: this terrain belongs to a different Main Node Graph.";
                if (chunk.restoredAcceptedData == chunk.data)
                    return "Pending: the saved terrain has no matching Main Node Graph record.";
            }
            return "Pending: waiting for accepted terrain from this world's Main Node Graph.";
        }

        private bool TryGetCompanionGround(Chunk chunk, GenerationRunId run, out RiverChannelSnapshot ground)
        {
            ground = null;
            if (!chunk.publicationRun.Equals(run) || chunk.publicationOwner == null) return false;
            var centre = chunk.terrain.transform.position + chunk.data.size * 0.5f;
            return RiverChannelRegistry.TryGetCommittedSnapshot(Owner, centre.x, centre.z, out ground) &&
                ground.Run.Equals(run) && ground.OwnerId == chunk.publicationOwner && RiverChannelRegistry.OwnsMainGraph(ground, Owner.graph);
        }

        internal List<GraphVegetationRegion> CaptureGraphVegetationRegions(GenerationRunId run, Coord? onlyCell = null)
        {
            var result = new List<GraphVegetationRegion>();
            foreach (var chunk in pool)
            {
                if (chunk == null || chunk.data == null || chunk.terrain == null || !HasAcceptedTerrain(Owner, chunk) ||
                    (onlyCell.HasValue && !chunk.cell.Equals(onlyCell.Value)) || !TryGetCompanionGround(chunk, run, out var ground)) continue;
                Vector3 pos = chunk.terrain.transform.position, size = chunk.data.size;
                result.Add(new GraphVegetationRegion { Cell = chunk.cell, Native = chunk.data, Position = pos, Size = size, Ground = ground, PriorOutputs = chunk.retainedScatter });
            }
            return result;
        }

#if UNITY_EDITOR
        // Task 39.3: a pinned preview must also detect same-run sculpt and replacement of its ground.
        internal bool IsVegetationPreviewGroundCurrent(GenerationRunId run, Coord cell, Guid version)
            => Owner != null && Owner.GenerationScheduler.IsCurrent(run) && byCell.TryGetValue(cell, out var chunk) &&
                HasAcceptedTerrain(Owner, chunk) && TryGetCompanionGround(chunk, run, out var ground) && ground.GroundVersion == version;
#endif

        internal bool AreGraphVegetationRegionsCurrent(IReadOnlyList<GraphVegetationResult> results, GenerationRunId run)
        {
            if (Owner == null || results == null || !Owner.GenerationScheduler.IsCurrent(run)) return false;
            foreach (var result in results)
            {
                // UC-T06-03: never publish foreign/disposed output or a region moved/resized while its worker was admitted.
                if (result?.Region == null || result.Outputs == null || result.Region.Ground == null ||
                    !result.Outputs.RunId.Equals(run) || !result.Region.Ground.Run.Equals(run)) return false;
                var region = result.Region;
                if (result.TextureRevision.HasValue &&
                    (!Owner.TryGetComponent(out UCWorldGraphBindings binding) || binding.TextureRevision != result.TextureRevision.Value)) return false;
                if (!byCell.TryGetValue(region.Cell, out var chunk) || !ReferenceEquals(chunk.data, region.Native) ||
                    chunk.terrain == null || !chunk.terrain.transform.position.Equals(region.Position) || !chunk.data.size.Equals(region.Size) ||
                    (result.Patch.HasValue && !ReferenceEquals(chunk.retainedScatter, region.PriorOutputs)) ||
                    !HasAcceptedTerrain(Owner, chunk) || !TryGetCompanionGround(chunk, run, out var current) ||
                    current.GroundVersion != region.Ground.GroundVersion) return false;
            }
            return true;
        }

        internal void AcceptGraphVegetation(IReadOnlyList<GraphVegetationResult> results, GenerationRunId run)
        {
            // The caller validates every region before entering the same world publication gate used by terrain.
            rescatterRun = run;
            foreach (var result in results)
            {
                var chunk = byCell[result.Region.Cell];
                // UC-T06-12: queuing admits a candidate; it does not retire accepted native resources or their memory.
                chunk.pendingGraphScatter?.Dispose();
                chunk.pendingGraphScatter = new GraphVegetationResult
                {
                    Region = result.Region, Outputs = result.Outputs, Memory = result.Memory, Patch = result.Patch,
                    TextureRevision = result.TextureRevision // Task 39: revalidate the capture at the native scatter pump.
                };
                result.Memory = null; result.Outputs = null;
                if (!rescatterQueue.Contains(chunk)) rescatterQueue.Add(chunk);
            }
        }

        private void ClearPendingScatter()
        {
            rescatterQueue.Clear();
            foreach (var chunk in pool)
            { chunk.pendingGraphScatter?.Dispose(); chunk.pendingGraphScatter = null; }
        }

        private void RetireChunkScatter(Chunk chunk)
        {
            // UC-T06-12: shared prototypes are borrowed; only this owner's registrations, native instances and spawned objects retire.
            chunk.pendingScatterCommit?.Dispose(); chunk.pendingScatterCommit = null;
            chunk.pendingGraphScatter?.Dispose(); chunk.pendingGraphScatter = null;
            int owner = ScatterOwnerOf(chunk);
            if (instancing != null) { instancing.ClearOwner(owner); instancing.SetOwnerLive(owner, true); }
            ScatterApplier.Release(chunk.scatterObjects, EnsureVegetationManager(), owner);
            ScatterApplier.ClearTerrainScatter(chunk.data);
            chunk.retainedScatter = null; chunk.graphScatterMemory?.Dispose(); chunk.graphScatterMemory = null;
            chunk.appearanceUpdate = null; chunk.appearanceData = null;
            chunk.scatterParkedStates.Clear();
            chunk.scatterOwnership.Clear();
        }
    }
}
