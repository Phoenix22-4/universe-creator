// UC-T09-04: the existing commit pump owns bounded native retirement and exact dormant restoration.
using System;
using System.Collections.Generic;
#if UNITY_EDITOR
using System.IO;
using System.Threading.Tasks;
#endif
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    public partial class ChunkManager
    {
        private long dormantTerrainBytes;
        private int dormantTerrainCount, dormantEpoch = 1, lastDormantBudget;
        private Chunk residencyChunk;
#if UNITY_EDITOR
        private Task<(UCTerrainDormantState.RebuildGrids Grids, ProductMemoryBudget.Lease GridMemory,
            ProductMemoryBudget.Lease BaselineMemory)> archiveRestoreRead;
        private Task archiveRestoreRetirement;
        private UCTerrainRebuildArchive sceneTerrainArchive;
        private UCTerrainDormantState[] sceneTerrainCells;
        private bool sceneArchiveRestorePending;
#endif

        private bool HasTerrainResidencyWork => residencyChunk != null
#if UNITY_EDITOR
            || sceneArchiveRestorePending
#endif
            ;

        private void RequestMissingTerrain(UniverseCreatorObject world, Chunk chunk)
        {
#if UNITY_EDITOR
            if (HasAcceptedTerrainArchive)
            {
                if (sceneTerrainArchive != null && chunk.data == null && chunk.residencyFailure == null)
                    sceneArchiveRestorePending = true;
                return;
            }
#endif
            if (world.graph != null) QueueGenerate(world, chunk);
        }

        /// <summary>Bytes reserved for this world's recoverable dormant native payloads, including capture scratch. Excludes engine/driver overhead; main-thread observation.</summary>
        public long DormantTerrainBytes => dormantTerrainBytes;
        /// <summary>Number of terrain holders currently carrying this manager's recoverable payload; bounded to 64.</summary>
        public int DormantTerrainCount => dormantTerrainCount;
        /// <summary>Latest retirement/restoration refusal. Empty until a failure; accepted native content or its serialized recovery payload remains intact.</summary>
        public string TerrainResidencyDiagnostic { get; private set; } = string.Empty;

        /// <summary>Retries refused dormant terrain work through the existing bounded commit pump on the main thread; does not allocate, bake or activate terrain synchronously.</summary>
        /// <returns>Number of restoration failures cleared. Zero also permits a new retirement attempt after a cache refusal; a missing owner leaves work unchanged.</returns>
        /// <remarks>Use after correcting a saved payload or freeing memory. Failed retry keeps its payload and reports the new cause; normal budget-release retries require increased headroom.</remarks>
        public int RetryTerrainResidency()
        {
            if (Owner == null) return 0;
            int retried = 0;
            foreach (var chunk in pool)
                if (chunk.residencyFailure != null) { chunk.residencyFailure = null; retried++; }
            dormantEpoch++;
            TerrainResidencyDiagnostic = string.Empty;
#if UNITY_EDITOR
            if (HasAcceptedTerrainArchive) LoadSceneTerrainArchive(Owner);
#endif
            FarTerrainDiagnostic = string.Empty; // UC-T09-04: the incremented epoch retries distant display through the same authority.
            readinessRefreshPending = true; regionDemandChanged = true;
            return retried;
        }

        private bool HasDormantTerrain(Chunk chunk)
        {
            if (chunk.dormantChecked) return chunk.dormantTerrain != null;
            chunk.dormantChecked = true;
            if (chunk.go != null) chunk.dormantTerrain = chunk.go.GetComponent<UCTerrainDormantState>();
            return chunk.dormantTerrain != null;
        }

        private bool TryRetireDormantTerrain(UniverseCreatorObject world, Chunk chunk)
        {
            if (!world.retireDormantTerrain || !chunk.ownsCommittedData || chunk.data == null ||
                chunk.terrain == null || chunk.terrain.terrainData != chunk.data || chunk.resident || chunk.inFlight ||
                chunk.commit != null || chunk.publicationInProgress || HasDormantTerrain(chunk) ||
                chunk.residencyAttemptEpoch == dormantEpoch) return false;
            chunk.residencyAttemptEpoch = dormantEpoch;
            ProductMemoryBudget.Lease memory = null;
            UCTerrainDormantState state = null;
            try
            {
                long bytes = UCTerrainDormantState.EstimateCaptureBytes(chunk.data);
                if (dormantTerrainCount >= 64 || bytes > (long)world.dormantTerrainBudgetMiB * 1024 * 1024 - dormantTerrainBytes)
                {
                    TerrainResidencyDiagnostic = "Dormant cache is full (64 holders or authored MiB cap); cell " + chunk.cell + " retains its native content.";
                    return false;
                }
                memory = world.ProductMemory.Reserve(bytes);
                state = UCTerrainDormantState.Capture(chunk.terrain);
                // Snapshot completion precedes detachment. Do not withdraw accepted immutable ground/channel publication.
                TerrainData previous = chunk.data;
                chunk.terrain.terrainData = null;
                if (chunk.readinessCollider == null && chunk.go != null) chunk.readinessCollider = chunk.go.GetComponent<TerrainCollider>();
                if (chunk.readinessCollider != null) { chunk.readinessCollider.enabled = false; chunk.readinessCollider.terrainData = null; }
                chunk.dormantTerrain = state; chunk.dormantChecked = true;
                chunk.dormantMemory = memory; chunk.dormantBytes = bytes;
                dormantTerrainBytes += bytes; dormantTerrainCount++;
                chunk.data = null; chunk.ownsCommittedData = false;
                DestroyCommitData(previous, chunk.committedNativeMemory); chunk.committedNativeMemory = null;
                memory = null; state = null;
                return true;
            }
            catch (Exception error)
            {
                TerrainResidencyDiagnostic = "Cell " + chunk.cell + " retirement refused: " + error.Message;
                return false;
            }
            finally { memory?.Dispose(); if (state != null) UCTerrainDormantState.DestroyState(state); }
        }

        private void AdmitDormantMemory(UniverseCreatorObject world, Chunk chunk)
        {
            if (chunk.dormantMemory == null)
            {
                // Recovery after domain reload re-admits serialized bytes before allocating a replacement.
                long bytes = chunk.dormantTerrain.PayloadBytes + 256 * 1024;
                if (dormantTerrainCount >= 64 || bytes > (long)world.dormantTerrainBudgetMiB * 1024 * 1024 - dormantTerrainBytes)
                    throw new InvalidOperationException("Serialized dormant terrain exceeds the authored recovery cache cap.");
                chunk.dormantMemory = world.ProductMemory.Reserve(bytes); chunk.dormantBytes = bytes;
                dormantTerrainBytes += bytes; dormantTerrainCount++;
            }
        }

        private IEnumerable<ChunkCommitStep> RestoreDormantTerrain(UniverseCreatorObject world, Chunk chunk)
        {
            if (!HasDormantTerrain(chunk)) yield break;
            UCTerrainDormantState state = chunk.dormantTerrain;
            state.ValidatePayload(); AdmitDormantMemory(world, chunk);
            ReleaseFarTerrain(chunk); // UC-T09-04: near admission cannot be starved by its own distant native copy.
            TerrainData restored = null;
            ProductMemoryBudget.Lease native = null, baselineMemory = null;
            try
            {
                native = world.ProductMemory.Reserve(0, checked(state.PayloadBytes * 2));
                // UC-T09-04: release upload scratch before yielding the publication step.
                using (world.ProductMemory.Reserve(state.UploadScratchBytes))
                {
                    restored = new TerrainData { name = "UC Terrain " + chunk.cell };
                    foreach (var step in state.RestoreStages(restored)) yield return step;
                }
                if (chunk.go == null || chunk.terrain == null || chunk.dormantTerrain != state) yield break;
                float[,] recoveredBaseline = null;
                if (chunk.appliedHeights == null)
                {
                    // Scene/domain recovery has no managed baseline, matching the existing native adoption contract.
                    baselineMemory = world.ProductMemory.Reserve(64L + (long)restored.heightmapResolution * restored.heightmapResolution * 4);
                    recoveredBaseline = restored.GetHeights(0, 0, restored.heightmapResolution, restored.heightmapResolution);
                }
                // Keep restoration detached until every height, hole, alpha, tree and detail upload succeeds.
                chunk.terrain.terrainData = restored;
                if (chunk.readinessCollider == null) chunk.readinessCollider = chunk.go.GetComponent<TerrainCollider>();
                if (chunk.readinessCollider != null) chunk.readinessCollider.terrainData = restored;
                chunk.data = restored; chunk.resolution = restored.heightmapResolution; chunk.ownsCommittedData = true;
                chunk.committedNativeMemory = native; native = null; restored = null;
                // UC Scene/Play repair: the fully recovered native identity is accepted; its river beds are not a new pristine bake.
                chunk.restoredAcceptedData = chunk.data;
                // Accepted baseline arrays stay unchanged: later Save Manual Edits must still see sculpt deltas.
                if (recoveredBaseline != null)
                {
                    chunk.flatHeightsMemory?.Dispose(); chunk.flatHeightsMemory = baselineMemory; baselineMemory = null;
                    chunk.appliedHeights = recoveredBaseline;
                    chunk.applied = true;
                }
                ReleaseDormantPayload(chunk); chunk.residencyFailure = null;
                readinessRefreshPending = true; streamWindowChanged = true; regionDemandChanged = true;
                yield return new ChunkCommitStep(ChunkCommitStage.PublishContent);
            }
            finally
            {
                if (restored != null) { DestroyCommitData(restored, native); native = null; }
                native?.Dispose(); baselineMemory?.Dispose();
            }
        }

#if UNITY_EDITOR
        [Serializable]
        private sealed class TerrainArchiveRevision
        {
            [SerializeField] internal string ProjectDirectory, World, Revision;
            [SerializeField] internal Graph MainGraph;
            [SerializeField] internal GameObject Holders;
            [SerializeField] internal UCTerrainDormantState[] Cells;
            [SerializeField] internal bool BoundedNative;
            [SerializeField] internal int NativeCentreX, NativeCentreZ, NativeRadius;

            internal bool RetainsNative(Coord cell) => !BoundedNative ||
                DualLODSystem.RingDistance(cell.x, cell.z, NativeCentreX, NativeCentreZ) <= NativeRadius;
        }

        [SerializeField, HideInInspector] private TerrainArchiveRevision acceptedTerrainArchive;
        private TerrainArchiveCapture acceptedArchiveMemory;

        internal bool HasAcceptedTerrainArchive => !string.IsNullOrEmpty(acceptedTerrainArchive?.Revision);

        private void LoadSceneTerrainArchive(UniverseCreatorObject world)
        {
            sceneTerrainArchive = null;
            sceneTerrainCells = null;
            sceneArchiveRestorePending = false;
            if (!HasAcceptedTerrainArchive) return;

            try
            {
                var archive = OpenAcceptedTerrainArchive(out var cells);
                float cellSize = world.GetChunkSize();
                var size = new Vector3(cellSize, world.maxHeightMeters, cellSize);
                var cellsInWorld = world.TerrainCells;
                if (archive.GridCells.offset != cellsInWorld.offset || archive.GridCells.size != cellsInWorld.size)
                    throw new InvalidDataException("The saved terrain archive does not match the world's grid bounds.");
                int resolution = world.GetChunkResolution();
                foreach (var state in cells)
                    if (!state.MatchesRebuildLayout(size, resolution))
                        throw new InvalidDataException("The saved terrain archive does not match the world's cell size or height resolution.");

                sceneTerrainCells = cells;
                sceneTerrainArchive = archive;
                sceneArchiveRestorePending = true;
                TerrainResidencyDiagnostic = string.Empty;
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException ||
                error is UnauthorizedAccessException || error is ArgumentException)
            {
                TerrainResidencyDiagnostic = "The saved terrain archive could not be opened: " + error.Message;
                Debug.LogWarning("Universe Creator: " + TerrainResidencyDiagnostic, this);
            }
        }

        // UC repair 37: evaluate a terrain raster in cell order so a contour or
        // coast scan only decodes each intersected cell once and holds one lattice.
        internal async Task FillArchivedGroundRasterAsync(float[] heights, int width, int depth,
            Vector2 first, Vector2 pitch)
        {
            if (width < 1 || depth < 1 || heights == null || heights.Length != checked(width * depth) ||
                !float.IsFinite(first.x) || !float.IsFinite(first.y) ||
                !(pitch.x > 0f) || !(pitch.y > 0f) || !float.IsFinite(pitch.x) || !float.IsFinite(pitch.y))
                throw new ArgumentException("A terrain raster requires an exact sample buffer, a finite origin and positive finite spacing.");

            var world = Owner;
            var capture = archiveCapture;
            bool candidate = capture != null && capture.SettledBytes == 0;
            var archive = candidate ? capture.Archive : sceneTerrainArchive;
            if (world == null || archive == null || (candidate && capture.NextSeamCell != archive.GridCells.Count))
                throw new InvalidOperationException("A settled terrain archive is required to sample ground.");

            var grid = GetArchiveGrid(world, archive);
            var cells = grid.Cells;
            Vector3 origin = grid.MinCorner;
            float cellSize = grid.CellSize, span = world.maxHeightMeters;
            bool Current() => this != null && world != null && (candidate
                ? archiveCapture == capture && world.GenerationScheduler.IsCurrent(capture.Run)
                : sceneTerrainArchive == archive);

            // Outside the world is a closed edge for the lake contour solver.
            int LocalCellAt(float offset, int count)
            {
                if (offset < 0f) return -1;
                if (offset > cellSize * count) return count;
                return Mathf.Min(Mathf.FloorToInt(offset / cellSize), count - 1);
            }
            Array.Fill(heights, float.PositiveInfinity);
            for (int z = 0; z < depth;)
            {
                int cz = LocalCellAt(first.y + z * pitch.y - origin.z, cells.size.z);
                int nextZ = z + 1;
                while (nextZ < depth && LocalCellAt(first.y + nextZ * pitch.y - origin.z, cells.size.z) == cz) nextZ++;
                if (cz >= 0 && cz < cells.size.z)
                {
                    for (int x = 0; x < width;)
                    {
                        int cx = LocalCellAt(first.x + x * pitch.x - origin.x, cells.size.x);
                        int nextX = x + 1;
                        while (nextX < width && LocalCellAt(first.x + nextX * pitch.x - origin.x, cells.size.x) == cx) nextX++;
                        if (cx >= 0 && cx < cells.size.x)
                        {
                            if (!Current()) throw new OperationCanceledException("The terrain raster revision was superseded.");
                            var cell = cells.offset + new Coord(cx, cz);
                            var state = candidate ? capture.Cells[cell].State : sceneTerrainCells[archive.CellIndex(cell.x, cell.z)];
                            var sample = await archive.ReadHeightCellAsync(cell.x, cell.z, state, world.ProductMemory, pristine: false);
                            using (sample.Memory)
                            {
                                if (!Current()) throw new OperationCanceledException("The terrain raster revision was superseded.");
                                Vector3 corner = grid.CellCorner(cell);
                                for (int row = z; row < nextZ; row++)
                                {
                                    float v = Mathf.Clamp01((first.y + row * pitch.y - corner.z) / cellSize);
                                    for (int col = x; col < nextX; col++)
                                    {
                                        float u = Mathf.Clamp01((first.x + col * pitch.x - corner.x) / cellSize);
                                        heights[row * width + col] = origin.y + SampleHeightLattice(sample.Heights, u, v) * span;
                                    }
                                }
                            }
                        }
                        x = nextX;
                    }
                }
                z = nextZ;
            }
        }

        // UC-T09-04: the archive identifies cells on the world's fixed sampling lattice.
        private static TerrainGridLayout GetArchiveGrid(UniverseCreatorObject world, UCTerrainRebuildArchive archive)
        {
            var layout = world.GetTerrainGrid();
            return new TerrainGridLayout(archive.GridCells, layout.Anchor, layout.CellSize);
        }

        internal bool TryGetArchiveSettlementBounds(out Bounds bounds)
        {
            bounds = default;
            var world = Owner;
            var capture = archiveCapture;
            if (world == null || capture == null || capture.SettledBytes != 0 ||
                capture.NextNativeLink != capture.Archive.GridCells.Count ||
                !world.GenerationScheduler.IsCurrent(capture.Run)) return false;
            var grid = GetArchiveGrid(world, capture.Archive);
            var size = new Vector3(grid.Cells.size.x * grid.CellSize, world.maxHeightMeters, grid.Cells.size.z * grid.CellSize);
            bounds = new Bounds(grid.MinCorner + size * 0.5f, size);
            return true;
        }

        // UC repair 37: a water mesh can be rotated. Group its exact world-space
        // samples by cell so only one archived height lattice is leased at a time.
        internal async Task FillArchivedWaterGroundAsync(float[] heights, int width, int depth,
            Vector2 first, Vector2 column, Vector2 row, bool pristine)
        {
            var world = Owner;
            var capture = archiveCapture;
            bool candidate = capture != null && capture.SettledBytes == 0;
            var archive = candidate ? capture.Archive : sceneTerrainArchive;
            if (world == null || archive == null ||
                (candidate && capture.NextSeamCell != archive.GridCells.Count))
                throw new InvalidOperationException("A settled terrain archive is required to sample water ground.");

            void RequireCurrent()
            {
                if (this == null || world == null || (candidate
                    ? archiveCapture != capture || !world.GenerationScheduler.IsCurrent(capture.Run)
                    : sceneTerrainArchive != archive || (archiveCapture != null && archiveCapture.SettledBytes == 0)))
                    throw new OperationCanceledException("The water ground revision was superseded.");
            }

            var grid = GetArchiveGrid(world, archive);
            var cells = grid.Cells;
            Vector3 origin = grid.MinCorner;
            float cellSize = grid.CellSize, span = world.maxHeightMeters;
            float extentX = cellSize * cells.size.x, extentZ = cellSize * cells.size.z;
            using var indexMemory = world.ProductMemory.Reserve(128L + (long)heights.Length * sizeof(int) +
                80L * Math.Min(heights.Length, cells.Count));
            var next = new int[heights.Length];
            var heads = new Dictionary<Coord, int>();
            Vector2 Offset(int i) => first + (i % width) * column + (i / width) * row - new Vector2(origin.x, origin.z);
            Array.Fill(heights, float.PositiveInfinity);
            for (int i = 0; i < width * depth; i++)
            {
                Vector2 offset = Offset(i);
                if (!(offset.x >= 0f && offset.y >= 0f && offset.x <= extentX && offset.y <= extentZ)) continue;
                var cell = cells.offset + new Coord(Mathf.Min((int)(offset.x / cellSize), cells.size.x - 1),
                    Mathf.Min((int)(offset.y / cellSize), cells.size.z - 1));
                next[i] = heads.TryGetValue(cell, out int previous) ? previous : -1;
                heads[cell] = i;
            }

            RequireCurrent();
            foreach (var entry in heads)
            {
                var cell = entry.Key;
                var state = candidate ? capture.Cells[cell].State : sceneTerrainCells[archive.CellIndex(cell.x, cell.z)];
                // Native heights can contain a later carve or sculpt than the cell
                // file during settlement. Use that same revision when it is resident.
                if (!pristine && byCell.TryGetValue(cell, out var chunk) && chunk.data != null &&
                    chunk.terrain != null && chunk.terrain.terrainData == chunk.data &&
                    (!candidate || capture.Run.Equals(chunk.publicationRun)))
                {
                    SampleCell(entry.Value, chunk.data, null, cell);
                    continue;
                }

                var sample = await archive.ReadHeightCellAsync(cell.x, cell.z, state, world.ProductMemory, pristine);
                using (sample.Memory)
                {
                    RequireCurrent();
                    SampleCell(entry.Value, null, sample.Heights, cell);
                }
            }

            void SampleCell(int head, TerrainData native, float[,] lattice, Coord cell)
            {
                for (int i = head; i >= 0; i = next[i])
                {
                    Vector2 offset = Offset(i);
                    float u = Mathf.Clamp01(offset.x / cellSize - (cell.x - cells.offset.x));
                    float v = Mathf.Clamp01(offset.y / cellSize - (cell.z - cells.offset.z));
                    heights[i] = origin.y + (native != null
                        ? native.GetInterpolatedHeight(u, v)
                        : SampleHeightLattice(lattice, u, v) * span);
                }
            }
        }

        private void QueueSceneTerrainRestore()
        {
            if (!sceneArchiveRestorePending || IsRebuildingAll ||
                (archiveCapture != null && archiveCapture.SettledBytes == 0) ||
                (archiveRestoreRetirement != null && !archiveRestoreRetirement.IsCompleted)) return;

            foreach (var chunk in pool)
            {
                if (!chunk.resident || !IsLiveCell(Owner, chunk) || chunk.residencyFailure != null || chunk.data != null || chunk.inFlight ||
                    chunk.terrain == null || chunk.terrain.terrainData != null || HasDormantTerrain(chunk) ||
                    !acceptedTerrainArchive.RetainsNative(chunk.cell)) continue;
                var cell = chunk.cell;
                int index = sceneTerrainArchive.CellIndex(cell.x, cell.z);
                if (TryQueueArchivedTerrainRestore(cell, sceneTerrainCells[index], sceneTerrainArchive)) return;
            }

            sceneArchiveRestorePending = false;
        }

        // UC-T09-04: keep the accepted holder order and membership until the candidate publishes.
        private sealed class TerrainGrowthRecovery
        {
            internal readonly UniverseCreatorObject World;
            internal readonly Chunk[] Pool;
            internal readonly Dictionary<Coord, Chunk> Cells;
            internal readonly (bool Resident, bool Active)[] Visibility;
            internal TerrainOverrideLayer Overrides;
            internal int CapturedEdits;

            internal TerrainGrowthRecovery(UniverseCreatorObject world, List<Chunk> pool, Dictionary<Coord, Chunk> cells)
            {
                World = world;
                Pool = pool.ToArray();
                Cells = new Dictionary<Coord, Chunk>(cells);
                Visibility = new (bool, bool)[Pool.Length];
                for (int i = 0; i < Pool.Length; i++)
                    Visibility[i] = (Pool[i].resident, Pool[i].go != null && Pool[i].go.activeSelf);
            }
        }

        private TerrainGrowthRecovery terrainGrowthRecovery;
        private HashSet<Chunk> growthOriginalHolders;

        // UC-T09-04: preflight before a new run can replace an accepted revision.
        internal bool TryValidateTerrainGrowth(UniverseCreatorObject world, TerrainGrowthPlan growth, out string reason)
        {
            if (Application.isPlaying || world.graph == null || IsGenerating || residencyChunk != null)
            {
                reason = "Expansion needs a terrain graph and an idle terrain manager in Edit mode.";
                return false;
            }

            TerrainGridLayout saved = world.GetTerrainGrid();
            if (saved.Cells.offset != growth.Original.offset || saved.Cells.size != growth.Original.size ||
                !saved.Anchor.Equals(growth.Target.Anchor) || !saved.CellSize.Equals(growth.Target.CellSize))
            {
                reason = "The accepted terrain layout changed after expansion was planned.";
                return false;
            }

            int resolution = world.GetChunkResolution();
            var size = new Vector3(saved.CellSize, world.maxHeightMeters, saved.CellSize);
            for (int i = 0; i < saved.Cells.Count; i++)
            {
                Coord cell = saved.CellAtIndex(i);
                if (byCell.TryGetValue(cell, out Chunk chunk))
                {
                    if (HasAttachedTerrain(chunk))
                    {
                        if (HasAcceptedTerrain(world, chunk) && chunk.data.heightmapResolution == resolution && chunk.data.size == size)
                            continue;
                    }
                    else
                    {
                        var source = HasDormantTerrain(chunk) ? chunk.dormantTerrain : GrowthSourceArchiveCell(cell);
                        if (source != null && source.MatchesRebuildLayout(size, resolution)) continue;
                    }
                }
                reason = "Expansion needs accepted terrain at " + cell + " with the current chunk size, height and resolution.";
                return false;
            }
            reason = null;
            return true;
        }

        private void BeginTerrainGrowth(UniverseCreatorObject world, TerrainGrowthPlan growth)
        {
            TerrainGridLayout saved = world.GetTerrainGrid();
            if (Application.isPlaying || saved.Cells.offset != growth.Original.offset || saved.Cells.size != growth.Original.size ||
                !saved.Anchor.Equals(growth.Target.Anchor) || !saved.CellSize.Equals(growth.Target.CellSize))
                throw new InvalidOperationException("The accepted terrain layout changed after expansion was planned.");
            if (byCell.Count == 0) EnsurePool(world);
            terrainGrowthRecovery = new TerrainGrowthRecovery(world, pool, byCell);
            growthOriginalHolders = new HashSet<Chunk>(pool);
            world.SetPendingTerrainGrowth(growth);
            UnityEditor.SceneManagement.EditorSceneManager.sceneSaving += CancelTerrainGrowthBeforeSave;
        }

        private void CancelTerrainGrowthBeforeSave(UnityEngine.SceneManagement.Scene scene, string path)
        {
            var world = terrainGrowthRecovery?.World;
            if (world != null && world.gameObject.scene == scene) CancelPendingTerrainGrowth();
        }

        internal void CancelPendingTerrainGrowth()
        {
            if (terrainGrowthRecovery == null) return;
            CancelAll();
            pendingAfterSettle.Clear();
            settleStitchPending = false;
            settleWaterOrder = null;
            settleWaterIndex = 0;
            IsRebuildingAll = false;
        }

        private void EndTerrainGrowth()
        {
            UnityEditor.SceneManagement.EditorSceneManager.sceneSaving -= CancelTerrainGrowthBeforeSave;
            var world = terrainGrowthRecovery.World;
            if (world != null) world.SetPendingTerrainGrowth(null);
            terrainGrowthRecovery = null;
            growthOriginalHolders = null;
        }

        private void RestoreTerrainGrowthLayout()
        {
            var recovery = terrainGrowthRecovery;
            if (recovery == null) return;

            // Candidate cells are the only holders the expansion can retire on rollback.
            foreach (var chunk in pool)
            {
                if (growthOriginalHolders.Contains(chunk)) continue;
                ReleaseAcceptedMemory(chunk);
                if (chunk.go != null) UnityEngine.Object.DestroyImmediate(chunk.go);
            }
            pool.Clear();
            pool.AddRange(recovery.Pool);
            byCell.Clear();
            foreach (var entry in recovery.Cells) byCell.Add(entry.Key, entry.Value);
            EndTerrainGrowth();

            for (int i = 0; i < pool.Count; i++)
            {
                var chunk = pool[i];
                chunk.resident = recovery.Visibility[i].Resident;
                SetChunkLive(chunk, recovery.Visibility[i].Active);
            }
            foreach (var cell in byCell.Keys) LinkChunkNeighbours(cell);
            sceneArchiveRestorePending = sceneTerrainArchive != null;
            readinessRefreshPending = true;
            RefreshSliceMap();
        }

        private async Task PrepareTerrainGrowthAsync(UniverseCreatorObject world, TerrainGrowthPlan growth, TerrainArchiveCapture capture)
        {
            var recovery = terrainGrowthRecovery;
            var sourceArchive = sceneTerrainArchive;
            var sourceCells = sceneTerrainCells;
            int expectedResolution = world.GetChunkResolution();
            var expectedSize = new Vector3(growth.Target.CellSize, world.maxHeightMeters, growth.Target.CellSize);

            void RequireCurrent()
            {
                if (this == null || world == null || Owner != world || terrainGrowthRecovery != recovery ||
                    archiveCapture != capture || !world.GenerationScheduler.IsCurrent(capture.Run))
                    throw new OperationCanceledException("The terrain expansion was superseded.");
            }

            var interior = new TerrainGridLayout(growth.Protected, growth.Target.Anchor, growth.Target.CellSize);
            for (int index = 0; index < interior.Cells.Count; index++)
            {
                RequireCurrent();
                Coord cell = interior.CellAtIndex(index);
                if (!recovery.Cells.TryGetValue(cell, out Chunk chunk))
                    throw new InvalidDataException("Expansion has no accepted interior holder at " + cell + ".");
                var source = sourceArchive != null && sourceArchive.GridCells.Contains(cell)
                    ? sourceCells[sourceArchive.CellIndex(cell.x, cell.z)] : null;
                (UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes) saved;
                bool attached = HasAttachedTerrain(chunk);
                var dormant = !attached && HasDormantTerrain(chunk) ? chunk.dormantTerrain : null;
                if (attached || dormant != null)
                {
                    if (attached ? chunk.data.heightmapResolution != expectedResolution || chunk.data.size != expectedSize :
                        !dormant.MatchesRebuildLayout(expectedSize, expectedResolution))
                        throw new InvalidDataException("Expansion needs matching protected terrain samples at " + cell + ".");

                    Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> SaveGround(
                        float[,] applied, float[,] pristine)
                    {
                        if (dormant != null)
                            return capture.Archive.CaptureDormantCellAsync(cell.x, cell.z, dormant,
                                capture.SceneRevision.Holders, applied, pristine, world.ProductMemory);
                        var holder = new GameObject("UC Archive Cell " + cell) { hideFlags = HideFlags.DontSave };
                        holder.transform.SetParent(capture.SceneRevision.Holders.transform, false);
                        return capture.Archive.CaptureCellAsync(cell.x, cell.z, chunk.data, holder, applied,
                            pristine, world.ProductMemory, preserveLiveEdges: true);
                    }

                    if (source != null && (chunk.appliedHeights == null ||
                        (attached && chunk.data == chunk.restoredAcceptedData && chunk.graphHeights == null)))
                    {
                        var previous = await sourceArchive.ReadCellAsync(cell.x, cell.z, source, world.ProductMemory);
                        using (previous.GridMemory)
                        using (previous.BaselineMemory)
                        {
                            RequireCurrent();
                            saved = await SaveGround(previous.Grids.Applied, previous.Grids.Pristine);
                        }
                    }
                    else
                        saved = await SaveGround(chunk.appliedHeights, chunk.graphHeights ?? chunk.appliedHeights);
                }
                else
                {
                    if (source == null || !source.MatchesRebuildLayout(expectedSize, expectedResolution))
                        throw new InvalidDataException("Expansion cannot recover matching interior terrain at " + cell + ".");
                    var memory = world.ProductMemory.Reserve(source.RebuildMetadataBytes);
                    try
                    {
                        var archive = capture.Archive;
                        long bytes = await Task.Run(() => archive.CarryForwardCell(sourceArchive, cell.x, cell.z));
                        RequireCurrent();
                        var state = UnityEngine.Object.Instantiate(source, capture.SceneRevision.Holders.transform);
                        state.gameObject.name = "UC Archive Cell " + cell;
                        state.gameObject.hideFlags = HideFlags.DontSave;
                        saved = (state, memory, bytes);
                        memory = null;
                    }
                    finally { memory?.Dispose(); }
                }

                try
                {
                    RequireCurrent();
                    capture.Cells.Add(cell, saved);
                    capture.SceneRevision.Cells[capture.Archive.CellIndex(cell.x, cell.z)] = saved.State;
                }
                catch { saved.Memory.Dispose(); throw; }
                await Task.Yield(); // An adopted world can have many already-loaded protected cells.
            }

            recovery.Overrides = world.overrideLayer?.CopyForExpansion() ?? new TerrainOverrideLayer();
            var capturedEdges = new HashSet<TerrainOverrideLayer.SampleKey>();
            var original = new TerrainGridLayout(growth.Original, growth.Target.Anchor, growth.Target.CellSize);
            for (int index = 0; index < original.Cells.Count; index++)
            {
                Coord cell = original.CellAtIndex(index);
                if (!growth.NeedsGeneration(cell)) continue;
                RequireCurrent();
                if (!recovery.Cells.TryGetValue(cell, out Chunk chunk))
                    throw new InvalidDataException("Expansion has no accepted border holder at " + cell + ".");

                var source = sourceArchive != null && sourceArchive.GridCells.Contains(cell)
                    ? sourceCells[sourceArchive.CellIndex(cell.x, cell.z)] : null;
                bool attached = HasAttachedTerrain(chunk);
                var dormant = HasDormantTerrain(chunk) ? chunk.dormantTerrain : null;
                int resolution = attached ? chunk.data.heightmapResolution :
                    dormant?.SavedHeightResolution ?? source?.SavedHeightResolution ?? 0;
                if (resolution != expectedResolution || (attached ? chunk.data.size != expectedSize :
                    !(dormant ?? source).MatchesRebuildLayout(expectedSize, resolution)))
                    throw new InvalidDataException("Expansion needs matching saved terrain samples at " + cell + ".");

                Bounds bounds = ChunkWorldBounds(chunk);
                float spacing = original.CellSize / (resolution - 1);
                using var readbackMemory = attached ? world.ProductMemory.Reserve(64L + (long)resolution * resolution * sizeof(float)) : null;
                var live = attached ? chunk.data.GetHeights(0, 0, resolution, resolution) : null;
                var baseline = chunk.appliedHeights;
                // Native scene adoption seeds a readback baseline. Prefer the archived baseline when adoption
                // could have hidden an edit made since the last successful rebuild.
                if (source != null && (baseline == null || (attached && chunk.data == chunk.restoredAcceptedData && chunk.graphHeights == null)))
                {
                    var previous = await sourceArchive.ReadCellAsync(cell.x, cell.z, source, world.ProductMemory);
                    using (previous.GridMemory)
                    using (previous.BaselineMemory)
                    {
                        RequireCurrent();
                        recovery.CapturedEdits += recovery.Overrides.CaptureExpansionDifference(live,
                            dormant?.SavedHeightSamples ?? previous.Grids.Heights, previous.Grids.Applied, bounds, spacing, capturedEdges);
                    }
                }
                else
                {
                    if (!UCTerrainDormantState.IsHeightGrid(baseline, resolution))
                        throw new InvalidDataException("Expansion has no matching sculpt baseline at " + cell + ".");
                    recovery.CapturedEdits += recovery.Overrides.CaptureExpansionDifference(live,
                        dormant?.SavedHeightSamples, baseline, bounds, spacing, capturedEdges);
                }
                await Task.Yield();
            }
        }

        // UC repair 37: a generation owns its detached archive and temporary recovery holders.
        // The scene's accepted revision is separate from these candidates.
        private sealed class TerrainArchiveCapture
        {
            internal readonly GenerationRunId Run;
            internal readonly UCTerrainRebuildArchive Archive;
            internal readonly TerrainArchiveRevision SceneRevision;
            internal readonly CoordRect ProtectedCells;
            internal readonly Dictionary<Coord, (UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> Cells = new();
            internal readonly Dictionary<Chunk, ArchiveGroundRecovery> ReplacedGround = new();
            internal readonly HashSet<Coord> SeamReadbackPending = new();
            internal readonly Queue<Coord> SurfaceRefreshQueue = new();
            internal readonly HashSet<Coord> SurfaceRefreshPending = new();
            internal int NextSeamCell, NextNativeLink;
            internal Task<bool> SeamWrite, SurfaceWrite;
            internal Task WaterStep, PreparePublication, GrowthPreparation;
            internal long SettledBytes;

            internal TerrainArchiveCapture(GenerationRunId run, UCTerrainRebuildArchive archive,
                TerrainArchiveRevision sceneRevision, CoordRect protectedCells)
            {
                Run = run; Archive = archive; SceneRevision = sceneRevision;
                ProtectedCells = protectedCells;
            }
        }

        // UC repair 37: the previous attached terrain remains the recovery source
        // until the manifest accepts the candidate. Keep its existing reservations.
        private sealed class ArchiveGroundRecovery
        {
            internal readonly TerrainData Data, RestoredData;
            internal readonly float[,] Applied, Pristine;
            internal readonly ProductMemoryBudget.Lease Native, Heights, PristineMemory, Flat;
            internal readonly GenerationRunId Run;
            internal readonly string PublicationOwner;
            internal readonly bool OwnsData, Baked, HasCarves, ArchiveCarveOrShape, PresentationPending;

            internal ArchiveGroundRecovery(Chunk chunk)
            {
                Data = chunk.data; RestoredData = chunk.restoredAcceptedData;
                Applied = chunk.appliedHeights; Pristine = chunk.graphHeights;
                Native = chunk.committedNativeMemory; Heights = chunk.committedHeightsMemory;
                PristineMemory = chunk.committedPristineMemory; Flat = chunk.flatHeightsMemory;
                Run = chunk.publicationRun; PublicationOwner = chunk.publicationOwner;
                OwnsData = chunk.ownsCommittedData; Baked = chunk.bakedThisSession;
                HasCarves = chunk.hasCarves; ArchiveCarveOrShape = chunk.archiveCarveOrShape;
                PresentationPending = chunk.presentationPending;
            }
        }

        private TerrainArchiveCapture archiveCapture;
        private Chunk archiveCaptureChunk;
        private Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> archiveCaptureWrite;
        internal Task ArchiveCaptureRetirement { get; private set; } = Task.CompletedTask;
        internal int CapturedArchiveCellCount => archiveCapture?.Cells.Count ?? 0;
        internal long SettledArchiveBytes => archiveCapture?.SettledBytes ?? 0;

        // Task 37: scatter retained on a detached chunk may still own graph outputs.
        internal (long ScatterBytes, long DetachedScatterBytes) MeasureArchiveScatterMemory()
        {
            long scatter = 0, detached = 0;
            foreach (Chunk chunk in pool)
            {
                long bytes = (chunk.committedOutputMemory?.Entry.Managed ?? 0) + (chunk.graphScatterMemory?.Entry.Managed ?? 0);
                scatter += bytes;
                if (!HasAttachedTerrain(chunk)) detached += bytes;
            }
            return (scatter, detached);
        }

        // UC repair 37: while the bounded candidate is being built, neither the old
        // surface nor its edge samples belong to the candidate's seam weld.
        private bool UsesCurrentArchiveSeam(Chunk chunk) => archiveCapture == null ||
            archiveCapture.SettledBytes != 0 || archiveCapture.Run.Equals(chunk.publicationRun) ||
            IsProtectedArchiveCell(chunk.cell) || (!archiveCapture.SceneRevision.BoundedNative && terrainGrowthRecovery == null);

        // UC-T09-04: read the candidate's copied metadata so the same boundary
        // survives native retirement and remains fixed throughout settlement.
        private bool IsProtectedArchiveCell(Coord cell) => archiveCapture != null &&
            archiveCapture.SettledBytes == 0 && archiveCapture.ProtectedCells.Contains(cell);

        // UC-T09-04: resolve the accepted revision even while the candidate has a larger grid.
        private UCTerrainDormantState GrowthSourceArchiveCell(Coord cell) =>
            sceneTerrainArchive != null && sceneTerrainArchive.GridCells.Contains(cell)
                ? sceneTerrainCells[sceneTerrainArchive.CellIndex(cell.x, cell.z)] : null;

        private static async Task RetireGrowthBorderReadAsync(Task previous, Task<(UCTerrainDormantState.RebuildGrids Grids,
            ProductMemoryBudget.Lease GridMemory, ProductMemoryBudget.Lease BaselineMemory)> read)
        {
            try
            {
                var decoded = await read;
                decoded.GridMemory.Dispose();
                decoded.BaselineMemory.Dispose();
            }
            catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain expansion border read failed: " + error.Message); }
            await previous;
        }

        private EdgeSet ProtectedArchiveEdges(Coord cell, int resolution)
        {
            if (!IsProtectedArchiveCell(cell)) return null;
            if (!archiveCapture.Cells.TryGetValue(cell, out var saved) ||
                saved.State.RebuildEdges is not EdgeSet edges || !edges.Matches(resolution))
                throw new InvalidDataException("The protected terrain cell has no matching seam samples: " + cell);
            return edges;
        }

        private void BeginArchiveCapture(string root, CoordRect grid, GenerationRunId run, bool boundNative, Coord centre, int radius,
            CoordRect protectedCells = default)
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string relativeRoot = Path.GetRelativePath(projectRoot, Path.GetFullPath(root));
            root = ResolveArchiveDirectory(relativeRoot);
            if (!Guid.TryParseExact(acceptedTerrainArchive?.World, "N", out Guid world) || world == Guid.Empty)
                world = Guid.NewGuid();
            Guid revision = Guid.NewGuid();
            var archive = UCTerrainRebuildArchive.Begin(root, world, revision, grid);
            var cells = new UCTerrainDormantState[grid.Count];
            var holders = new GameObject("UC Terrain Archive Candidate") { hideFlags = HideFlags.DontSave };
            holders.SetActive(false);
            holders.transform.SetParent(transform, false);
            archiveCapture = new TerrainArchiveCapture(run, archive, new TerrainArchiveRevision
            {
                ProjectDirectory = relativeRoot, World = world.ToString("N"), Revision = revision.ToString("N"),
                Holders = holders, Cells = cells,
                BoundedNative = boundNative, NativeCentreX = centre.x, NativeCentreZ = centre.z, NativeRadius = radius
            }, protectedCells);
        }

        private static string ResolveArchiveDirectory(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath))
                throw new InvalidDataException("A terrain archive requires a project-relative directory.");
            string projectPrefix = Path.GetDirectoryName(Application.dataPath) + Path.DirectorySeparatorChar;
            string root = Path.GetFullPath(Path.Combine(projectPrefix, relativePath));
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!root.StartsWith(projectPrefix, comparison))
                throw new InvalidDataException("A terrain archive directory must be inside the Unity project.");
            return root;
        }

        // UC repair 37: reopen from scene references after a reload, without recapturing live terrain.
        internal UCTerrainRebuildArchive OpenAcceptedTerrainArchive(out UCTerrainDormantState[] cells)
        {
            cells = null;
            var saved = acceptedTerrainArchive;
            if (string.IsNullOrEmpty(saved?.Revision)) return null;
            if (!Guid.TryParseExact(saved.World, "N", out Guid world) || !Guid.TryParseExact(saved.Revision, "N", out Guid revision) ||
                saved.Holders == null || saved.Holders.transform.parent != transform || saved.Cells == null)
                throw new InvalidDataException("The saved terrain archive is missing its owned scene metadata.");
            var archive = UCTerrainRebuildArchive.OpenPublished(ResolveArchiveDirectory(saved.ProjectDirectory), world, revision);
            if (saved.Cells.Length != archive.GridCells.Count)
                throw new InvalidDataException("The saved terrain archive metadata does not match its grid size.");
            foreach (var cell in saved.Cells)
                if (cell == null || cell.transform.parent != saved.Holders.transform)
                    throw new InvalidDataException("The saved terrain archive is missing cell metadata.");
            cells = saved.Cells;
            return archive;
        }

        private void AcceptArchiveRevision(TerrainArchiveCapture capture)
        {
            var previous = acceptedTerrainArchive?.Holders;
            ReleaseAcceptedArchiveMemory();
            acceptedArchiveMemory = capture;
            acceptedTerrainArchive = capture.SceneRevision;
            acceptedTerrainArchive.MainGraph = bakeSnapshot?.AuthoringGraph; // Task 38: persist provenance with the accepted archive.
            var holders = acceptedTerrainArchive.Holders;
            holders.name = "UC Terrain Archive";
            holders.hideFlags = HideFlags.HideInHierarchy;
            foreach (var cell in acceptedTerrainArchive.Cells)
                cell.gameObject.hideFlags = HideFlags.None;
            if (terrainGrowthRecovery != null)
            {
                Owner.SetTerrainGridBounds(capture.Archive.GridCells);
                if (terrainGrowthRecovery.CapturedEdits != 0) Owner.overrideLayer = terrainGrowthRecovery.Overrides;
                // Keep dormant originals for rollback until the replacement revision is published.
                foreach (Chunk chunk in capture.ReplacedGround.Keys)
                    if (HasDormantTerrain(chunk)) ReleaseDormantPayload(chunk);
                UnityEditor.EditorUtility.SetDirty(Owner);
                EndTerrainGrowth();
            }
            LoadSceneTerrainArchive(Owner);
            foreach (var ground in capture.ReplacedGround.Values)
            {
                if (ground.PublicationOwner != null)
                    RiverChannelRegistry.Withdraw(ground.Run.WorldId, ground.PublicationOwner);
                if (ground.OwnsData) DestroyCommitData(ground.Data, ground.Native);
                ground.Heights?.Dispose();
                ground.PristineMemory?.Dispose();
                ground.Flat?.Dispose();
            }
            capture.ReplacedGround.Clear();
            if (previous != null && previous.transform.parent == transform && previous != holders)
                UnityEngine.Object.DestroyImmediate(previous);
            UnityEditor.EditorUtility.SetDirty(this);
            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded && (gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0)
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
        }

        private void ReleaseAcceptedArchiveMemory()
        {
            if (acceptedArchiveMemory == null) return;
            foreach (var cell in acceptedArchiveMemory.Cells.Values) cell.Memory.Dispose();
            acceptedArchiveMemory = null;
        }

        private bool TryStartArchiveCapture(UniverseCreatorObject world, Chunk chunk)
        {
            var capture = archiveCapture;
            if (capture == null || !capture.Run.Equals(chunk.publicationRun) ||
                !world.GenerationScheduler.IsCurrent(capture.Run) || capture.Cells.ContainsKey(chunk.cell)) return false;

            var holder = new GameObject("UC Archive Cell " + chunk.cell) { hideFlags = HideFlags.DontSave };
            holder.transform.SetParent(capture.SceneRevision.Holders.transform, false);
            // UC repair 37: keep track of cells that may need to fill a withdrawn cut later.
            Bounds bounds = ChunkWorldBounds(chunk);
            float spacing = bounds.size.x / (chunk.data.heightmapResolution - 1);
            chunk.archiveCarveOrShape = WaterCarveRegistry.CountAffecting(world, bounds) > 0 ||
                TerrainShapeApplier.Affects(ShapeRequests, bounds, chunk.graphHeights, world.maxHeightMeters, spacing);
            archiveCaptureChunk = chunk;
            archiveCaptureWrite = capture.Archive.CaptureCellAsync(chunk.cell.x, chunk.cell.z, chunk.data,
                holder, chunk.appliedHeights, chunk.graphHeights, world.ProductMemory);
            return true;
        }

        private bool FinishArchiveCapture(UniverseCreatorObject world)
        {
            if (archiveCaptureWrite == null) return true;
            if (!world.GenerationScheduler.IsCurrent(archiveCapture.Run))
            {
                RetireArchiveCapture();
                return true;
            }
            if (!archiveCaptureWrite.IsCompleted) return false;

            Chunk chunk = archiveCaptureChunk;
            var write = archiveCaptureWrite;
            archiveCaptureChunk = null;
            archiveCaptureWrite = null;
            try
            {
                var saved = write.GetAwaiter().GetResult();
                var capture = archiveCapture;
                capture.Cells.Add(chunk.cell, saved);
                capture.SceneRevision.Cells[capture.Archive.CellIndex(chunk.cell.x, chunk.cell.z)] = saved.State;
                // UC repair 37: disk owns accepted outer cells before releasing their native allocation.
                if (!capture.SceneRevision.RetainsNative(chunk.cell) && !TryRetireCapturedTerrain(chunk.cell))
                    throw new InvalidOperationException("The captured terrain could not release its native allocation while preserving its ground queries.");
            }
            catch (Exception error)
            {
                world.GenerationScheduler.Cancel(archiveCapture.Run);
                RetireArchiveCapture();
                FailBakeInputCapture(world, "Terrain archive capture failed at " + chunk.cell + ": " + error.Message, error);
            }
            return true;
        }

        // UC repair 37: only the current candidate's durable cell can replace its native
        // allocation. Keep publication metadata and edge witnesses for settlement.
        internal bool TryRetireCapturedTerrain(Coord cell)
        {
            var capture = archiveCapture;
            var world = Owner;
            if (Application.isPlaying || world == null || capture == null || capture.SettledBytes != 0 ||
                !world.GenerationScheduler.IsCurrent(capture.Run) || !capture.Cells.ContainsKey(cell) ||
                !byCell.TryGetValue(cell, out var chunk) || !capture.Run.Equals(chunk.publicationRun) ||
                !chunk.ownsCommittedData || !HasAttachedTerrain(chunk) || chunk.inFlight || chunk.commit != null ||
                chunk.publicationInProgress || capture.SeamReadbackPending.Contains(cell) ||
                capture.SurfaceRefreshPending.Contains(cell)) return false;

            if (!RiverChannelRegistry.UpdateArchiveGround(world, chunk.publicationRun, chunk.publicationOwner)) return false;
            var data = chunk.data;
            var memory = chunk.committedNativeMemory;
            chunk.terrain.SetNeighbors(null, null, null, null);
            chunk.terrain.terrainData = null;
            if (chunk.readinessCollider == null) chunk.readinessCollider = chunk.go.GetComponent<TerrainCollider>();
            if (chunk.readinessCollider != null)
            {
                chunk.readinessCollider.enabled = false;
                chunk.readinessCollider.terrainData = null;
            }
            chunk.data = null;
            chunk.restoredAcceptedData = null;
            chunk.ownsCommittedData = false;
            chunk.committedNativeMemory = null;
            chunk.appliedHeights = null;
            chunk.graphHeights = null;
            chunk.committedHeightsMemory?.Dispose(); chunk.committedHeightsMemory = null;
            chunk.committedPristineMemory?.Dispose(); chunk.committedPristineMemory = null;
            chunk.flatHeightsMemory?.Dispose(); chunk.flatHeightsMemory = null;
            DestroyCommitData(data, memory);
            StitchAround(chunk);
            readinessRefreshPending = true;
            return true;
        }

        private void RetireArchiveCapture()
        {
            var capture = archiveCapture;
            if (capture == null) return;
            var write = archiveCaptureWrite;
            archiveCapture = null;
            archiveCaptureChunk = null;
            archiveCaptureWrite = null;
            if (capture.SettledBytes == 0)
            {
                RestoreReplacedArchiveGround(capture);
                RestoreTerrainGrowthLayout();
            }
            ArchiveCaptureRetirement = RetireArchiveCaptureAsync(ArchiveCaptureRetirement, capture, write);
        }

        private void RestoreReplacedArchiveGround(TerrainArchiveCapture capture)
        {
            foreach (var pair in capture.ReplacedGround)
            {
                var chunk = pair.Key;
                var old = pair.Value;
                var candidate = chunk.data;
                var candidateMemory = chunk.committedNativeMemory;
                chunk.committedHeightsMemory?.Dispose();
                chunk.committedPristineMemory?.Dispose();
                chunk.flatHeightsMemory?.Dispose();
                chunk.data = old.Data; chunk.ownsCommittedData = old.OwnsData;
                chunk.committedNativeMemory = old.Native; chunk.committedHeightsMemory = old.Heights;
                chunk.committedPristineMemory = old.PristineMemory; chunk.flatHeightsMemory = old.Flat;
                chunk.appliedHeights = old.Applied; chunk.graphHeights = old.Pristine;
                chunk.bakedThisSession = old.Baked; chunk.restoredAcceptedData = old.RestoredData;
                chunk.hasCarves = old.HasCarves; chunk.archiveCarveOrShape = old.ArchiveCarveOrShape;
                chunk.presentationPending = old.PresentationPending;
                if (capture.Run.Equals(chunk.publicationRun) && chunk.publicationOwner != null)
                    RiverChannelRegistry.Withdraw(chunk.publicationRun.WorldId, chunk.publicationOwner);
                chunk.publicationRun = old.Run; chunk.publicationOwner = old.PublicationOwner;
                chunk.terrain.terrainData = old.Data;
                if (chunk.readinessCollider == null) chunk.readinessCollider = chunk.go.GetComponent<TerrainCollider>();
                if (chunk.readinessCollider != null) chunk.readinessCollider.terrainData = old.Data;
                if (old.Data != null) chunk.resolution = old.Data.heightmapResolution;
                if (old.Applied != null) SeamWelder.Capture(old.Applied, chunk.edges);
                else if (chunk.edges != null) chunk.edges.ready = false;
                DestroyCommitData(candidate, candidateMemory);
                SetChunkLive(chunk, chunk.resident && HasAcceptedTerrain(Owner, chunk));
            }
            if (terrainGrowthRecovery == null)
                foreach (var chunk in capture.ReplacedGround.Keys) StitchAround(chunk);
            capture.ReplacedGround.Clear();
            if (sceneTerrainArchive != null) sceneArchiveRestorePending = true;
            readinessRefreshPending = true;
        }

        // UC repair 37: settle lower coordinates first, then link native neighbours
        // after both live and saved height corrections are complete.
        private bool PumpArchiveSeams(UniverseCreatorObject world)
        {
            var capture = archiveCapture;
            Coord cell = default;
            try
            {
                if (capture.SeamWrite != null)
                {
                    if (!capture.SeamWrite.IsCompleted) return false;
                    cell = capture.Archive.CellAtIndex(capture.NextSeamCell);
                    var completed = capture.SeamWrite;
                    capture.SeamWrite = null;
                    completed.GetAwaiter().GetResult();
                    capture.NextSeamCell++;
                }

                int count = capture.Archive.GridCells.Count;
                while (capture.NextSeamCell < count && !CommitBudgetSpent(world))
                {
                    double started = Time.realtimeSinceStartupAsDouble;
                    cell = capture.Archive.CellAtIndex(capture.NextSeamCell);
                    var write = SettleArchivedSeamAsync(world, capture, cell);
                    RecordCommitStep(world, new ChunkCommitStep(ChunkCommitStage.Stitch), started);
                    if (!write.IsCompleted)
                    {
                        capture.SeamWrite = write;
                        return false;
                    }
                    write.GetAwaiter().GetResult();
                    capture.NextSeamCell++;
                }

                if (capture.NextSeamCell != count) return false;
                while (capture.NextNativeLink < count && !CommitBudgetSpent(world))
                {
                    double started = Time.realtimeSinceStartupAsDouble;
                    cell = capture.Archive.CellAtIndex(capture.NextNativeLink);
                    if (IsProtectedArchiveCell(cell)) LinkChunkNeighbours(cell);
                    else StitchOne(cell);
                    RecordCommitStep(world, new ChunkCommitStep(ChunkCommitStage.Stitch), started);
                    capture.NextNativeLink++;
                }
                return capture.NextNativeLink == count;
            }
            catch (Exception error)
            {
                world.GenerationScheduler.Cancel(capture.Run);
                RetireArchiveCapture();
                FailBakeInputCapture(world, "Terrain archive seam settlement failed at " + cell + ": " + error.Message, error);
                return false;
            }
        }

        private Task<bool> SettleArchivedSeamAsync(UniverseCreatorObject world, TerrainArchiveCapture capture, Coord cell)
        {
            if (IsProtectedArchiveCell(cell)) return Task.FromResult(false);
            Chunk chunk = byCell[cell];
            if (!HasAttachedTerrain(chunk))
                return WeldArchivedCellAsync(cell, capture.Cells[cell].State, capture.Archive, world.ProductMemory);

            // UC-T09-04: a loaded cell's archive must reflect the actual native upload
            // before hydrology reads it, including seams rewelded after the initial capture.
            bool welded = WeldAcceptedChunk(chunk, includeHidden: true);
            bool changedSinceCapture = capture.SeamReadbackPending.Remove(cell);
            return welded || changedSinceCapture
                ? RefreshArchivedSurfaceAsync(world, chunk, capture)
                : Task.FromResult(false);
        }

        // UC repair 37: an after-settle action can start one raster-backed water step.
        // The normal commit pump waits for it before dequeuing the next action.
        internal void StartArchiveWaterStep(Func<Task> step)
        {
            var capture = archiveCapture;
            if (capture == null || capture.SettledBytes != 0 || capture.WaterStep != null)
                throw new InvalidOperationException("Archive water settlement requires an idle candidate revision.");
            capture.WaterStep = step();
        }

        // UC repair 37: revise the candidate from pristine heights, with at most one
        // unloaded cell's working grids admitted at a time. Only the file I/O runs off-thread.
        private async Task ReapplyArchivedCarvesAsync()
        {
            var world = Owner;
            var capture = archiveCapture;
            var requests = ShapeRequests;
            bool changed = ReapplyCarves(stitch: false) > 0;
            int count = capture.Archive.GridCells.Count;

            void RequireCurrent()
            {
                if (this == null || world == null || capture != archiveCapture ||
                    !world.GenerationScheduler.IsCurrent(capture.Run))
                    throw new OperationCanceledException("The terrain re-cut revision was superseded.");
            }

            for (int i = 0; i < count; i++)
            {
                Coord cell = capture.Archive.CellAtIndex(i);
                Chunk chunk = byCell[cell];
                if (IsProtectedArchiveCell(cell) || HasAttachedTerrain(chunk)) continue;

                var state = capture.Cells[cell].State;
                Bounds bounds = ChunkWorldBounds(chunk);
                float spacing = bounds.size.x / (state.RebuildEdges.resolution - 1);
                bool affected = WaterCarveRegistry.CountAffecting(world, bounds) > 0 ||
                    TerrainShapeApplier.Affects(requests, bounds, null, world.maxHeightMeters, spacing);
                if (!affected && !chunk.archiveCarveOrShape) continue;

                var sample = await capture.Archive.ReadHeightCellAsync(cell.x, cell.z, state, world.ProductMemory, pristine: true);
                using (sample.Memory)
                {
                    RequireCurrent();
                    ApplyCarvesToHeights(world, cell, sample.Heights, bounds, spacing, requests);
                    // Match TerrainData's height encoding for the settled surface and
                    // sculpt baseline. The archived pristine graph remains at float precision.
                    int resolution = sample.Heights.GetLength(0);
                    for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++)
                        sample.Heights[z, x] = SeamWelder.EncodeNativeHeight(sample.Heights[z, x]);
                    await capture.Archive.RewriteCellAsync(cell.x, cell.z, state, world.ProductMemory, grids =>
                    {
                        int bytes = Buffer.ByteLength(sample.Heights);
                        Buffer.BlockCopy(sample.Heights, 0, grids.Heights, 0, bytes);
                        Buffer.BlockCopy(sample.Heights, 0, grids.Applied, 0, bytes);
                        return true;
                    });
                    RequireCurrent();
                    if (!RiverChannelRegistry.UpdateArchiveGround(world, capture.Run, chunk.publicationOwner, sample.Heights))
                        throw new InvalidOperationException("The re-cut terrain no longer owns its archived ground queries.");
                }
                chunk.archiveCarveOrShape = affected;
                changed = true;
            }

            if (!changed) return;
            // Each shared sample has one coordinate owner even when either side is unloaded.
            for (int i = 0; i < count; i++)
            {
                Coord cell = capture.Archive.CellAtIndex(i);
                WeldAcceptedChunk(byCell[cell], includeHidden: true);
                await WeldArchivedCellAsync(cell, capture.Cells[cell].State, capture.Archive, world.ProductMemory);
                RequireCurrent();
            }
            for (int i = 0; i < count; i++) StitchOne(capture.Archive.CellAtIndex(i));
        }

        private bool PumpArchiveWaterStep(UniverseCreatorObject world)
        {
            var capture = archiveCapture;
            if (capture?.WaterStep == null) return true;
            if (!capture.WaterStep.IsCompleted) return false;

            var completed = capture.WaterStep;
            capture.WaterStep = null;
            try
            {
                completed.GetAwaiter().GetResult();
                return true;
            }
            catch (Exception error)
            {
                world.GenerationScheduler.Cancel(capture.Run);
                RetireArchiveCapture();
                FailBakeInputCapture(world, "Terrain archive water settlement failed: " + error.Message, error);
                return false;
            }
        }

        // UC repair 37: initial capture predates water placement. Save the changed
        // native surface after the water and bake callbacks have run. The pristine
        // graph and the unchanged layers, trees and details remain in the same cell.
        private void MarkArchiveSurfaceChanged(Chunk chunk)
        {
            var capture = archiveCapture;
            if (capture == null || capture.SettledBytes != 0 || !capture.Run.Equals(chunk.publicationRun) ||
                !capture.Cells.ContainsKey(chunk.cell)) return;
            if (capture.NextSeamCell < capture.Archive.GridCells.Count)
            {
                capture.SeamReadbackPending.Add(chunk.cell);
                return;
            }
            if (!capture.SurfaceRefreshPending.Add(chunk.cell)) return;
            capture.SurfaceRefreshQueue.Enqueue(chunk.cell);
        }

        private bool PumpArchiveSurfaceRefresh(UniverseCreatorObject world)
        {
            var capture = archiveCapture;
            if (capture.SettledBytes != 0) return true;
            try
            {
                if (readinessFailure != null)
                {
                    world.GenerationScheduler.Cancel(capture.Run);
                    RetireArchiveCapture();
                    FailBakeInputCapture(world, readinessFailure);
                    return false;
                }
                if (capture.SurfaceWrite != null)
                {
                    if (!capture.SurfaceWrite.IsCompleted) return false;
                    var completed = capture.SurfaceWrite;
                    capture.SurfaceWrite = null;
                    completed.GetAwaiter().GetResult();
                }
                bool publicationPrepared = capture.PreparePublication != null;
                if (publicationPrepared)
                {
                    if (!capture.PreparePublication.IsCompleted) return false;
                    var completed = capture.PreparePublication;
                    capture.PreparePublication = null;
                    completed.GetAwaiter().GetResult();
                }
                if (capture.SurfaceRefreshQueue.Count == 0)
                {
                    if (!publicationPrepared)
                    {
                        capture.PreparePublication = Task.Run(capture.Archive.PreparePublication);
                        return false;
                    }
                    // UC repair 37: callbacks can supersede a rebuild. Publish only the
                    // current revision, and only after draining every late surface change.
                    if (!world.GenerationScheduler.TryPublish(capture.Run,
                        () => capture.SettledBytes = capture.Archive.CompletePublication())) return false;
                    AcceptArchiveRevision(capture);
                    return true;
                }

                Coord cell = capture.SurfaceRefreshQueue.Dequeue();
                capture.SurfaceRefreshPending.Remove(cell);
                if (!byCell.TryGetValue(cell, out var chunk) || chunk.data == null || chunk.appliedHeights == null ||
                    !capture.Run.Equals(chunk.publicationRun))
                    throw new InvalidOperationException("The settled native surface is missing at " + cell + ".");

                capture.SurfaceWrite = RefreshArchivedSurfaceAsync(world, chunk, capture);
                return false;
            }
            catch (Exception error)
            {
                world.GenerationScheduler.Cancel(capture.Run);
                RetireArchiveCapture();
                FailBakeInputCapture(world, "Terrain archive surface refresh failed: " + error.Message, error);
                return false;
            }
        }

        private static async Task<bool> RefreshArchivedSurfaceAsync(UniverseCreatorObject world, Chunk chunk,
            TerrainArchiveCapture capture)
        {
            TerrainData data = chunk.data;
            int height = data.heightmapResolution, holes = data.holesResolution;
            using var snapshot = world.ProductMemory.Reserve(128L + 2L * height * height * sizeof(float) + (long)holes * holes);
            float[,] native = data.GetHeights(0, 0, height, height);
            bool[,] openings = data.GetHoles(0, 0, holes, holes);
            float[,] applied = (float[,])chunk.appliedHeights.Clone();
            Coord cell = chunk.cell;
            return await capture.Archive.RewriteCellAsync(cell.x, cell.z, capture.Cells[cell].State,
                world.ProductMemory, grids =>
                {
                    Buffer.BlockCopy(native, 0, grids.Heights, 0, Buffer.ByteLength(grids.Heights));
                    Buffer.BlockCopy(openings, 0, grids.Holes, 0, Buffer.ByteLength(grids.Holes));
                    grids.Applied = applied;
                    return true;
                });
        }

        private static async Task RetireArchiveCaptureAsync(Task previous, TerrainArchiveCapture capture,
            Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> write)
        {
            if (capture.GrowthPreparation != null)
            {
                try { await capture.GrowthPreparation; }
                catch (OperationCanceledException) { /* The preparation observed revision retirement. */ }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain expansion preparation failed: " + error.Message); }
            }
            if (write != null)
            {
                try { (await write).Memory.Dispose(); }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain archive write failed: " + error.Message); }
            }
            if (capture.SeamWrite != null)
            {
                try { await capture.SeamWrite; }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain archive seam write failed: " + error.Message); }
            }
            if (capture.SurfaceWrite != null)
            {
                try { await capture.SurfaceWrite; }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain archive surface refresh failed: " + error.Message); }
            }
            if (capture.WaterStep != null)
            {
                try { await capture.WaterStep; }
                catch (OperationCanceledException) { /* The archive reader observed revision retirement. */ }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain archive water settlement failed: " + error.Message); }
            }
            if (capture.PreparePublication != null)
            {
                try { await capture.PreparePublication; }
                catch (Exception error) { Debug.LogWarning("Universe Creator: retiring terrain archive manifest failed: " + error.Message); }
            }
            if (capture.SettledBytes == 0)
            {
                foreach (var cell in capture.Cells.Values) cell.Memory.Dispose();
                if (capture.SceneRevision.Holders != null) UnityEngine.Object.DestroyImmediate(capture.SceneRevision.Holders);
            }
            await previous;
            if (capture.SettledBytes != 0) return; // The scene owns the published metadata and files.
            // Limit deletion to the abandoned revision and leave published revisions intact.
            try { await Task.Run(capture.Archive.Discard); }
            catch (Exception error) { Debug.LogError("Universe Creator: retiring terrain archive files failed: " + error.Message); }
        }

        // UC repair 37: queue one detached restore through the normal commit budget. The
        // archive coordinator retains the source and can retry a refusal on a later pump.
        internal bool TryQueueArchivedTerrainRestore(Coord cell, UCTerrainDormantState state, UCTerrainRebuildArchive archive)
        {
            var world = Owner;
            if (terrainGrowthRecovery != null || world == null || state == null || archive == null ||
                residencyChunk != null || archiveRestoreRead != null ||
                (archiveRestoreRetirement != null && !archiveRestoreRetirement.IsCompleted) ||
                !byCell.TryGetValue(cell, out var chunk) || !IsLiveCell(world, chunk) || chunk.terrain == null ||
                chunk.terrain.terrainData != null || chunk.data != null || chunk.commit != null ||
                chunk.inFlight || chunk.publicationInProgress) return false;

            archiveRestoreRetirement = null;
            archiveRestoreRead = archive.ReadCellAsync(cell.x, cell.z, state, world.ProductMemory);
            residencyChunk = chunk;
            chunk.residencyCommit = RestoreArchivedTerrain(world, chunk, cell, chunk.runId, state, archiveRestoreRead).GetEnumerator();
            return true;
        }

        private IEnumerable<ChunkCommitStep> RestoreArchivedTerrain(UniverseCreatorObject world, Chunk chunk,
            Coord cell, int runId, UCTerrainDormantState state, Task<(UCTerrainDormantState.RebuildGrids Grids,
                ProductMemoryBudget.Lease GridMemory, ProductMemoryBudget.Lease BaselineMemory)> read)
        {
            // The pump only enters this iterator once the background read completes.
            archiveRestoreRead = null;
            var decoded = read.GetAwaiter().GetResult();
            TerrainData restored = null;
            ProductMemoryBudget.Lease native = null, upload = null, baselines = decoded.BaselineMemory;
            bool CanPublish() => Owner == world && state != null && chunk.go != null && chunk.terrain != null &&
                chunk.terrain.terrainData == null && chunk.data == null && chunk.cell == cell && chunk.runId == runId &&
                chunk.commit == null && !chunk.inFlight && !chunk.publicationInProgress && IsLiveCell(world, chunk);
            try
            {
                if (!CanPublish()) yield break;
                ReleaseFarTerrain(chunk);
                native = world.ProductMemory.Reserve(0, checked(state.RebuildGridReadBytes * 2));
                upload = world.ProductMemory.Reserve(state.UploadScratchBytes);
                restored = new TerrainData { name = "UC Terrain " + cell };
                foreach (var step in state.RestoreRebuildStages(restored, decoded.Grids))
                {
                    yield return step;
                    if (!CanPublish()) yield break;
                }

                chunk.terrain.terrainData = restored;
                if (chunk.readinessCollider == null) chunk.readinessCollider = chunk.go.GetComponent<TerrainCollider>();
                if (chunk.readinessCollider != null) chunk.readinessCollider.terrainData = restored;
                chunk.data = restored; chunk.resolution = restored.heightmapResolution; chunk.ownsCommittedData = true;
                chunk.committedNativeMemory = native; native = null; restored = null;
                chunk.restoredAcceptedData = chunk.data;
                chunk.appliedHeights = decoded.Grids.Applied;
                chunk.graphHeights = decoded.Grids.Pristine;
                chunk.flatHeightsMemory?.Dispose();
                chunk.committedPristineMemory?.Dispose(); chunk.committedPristineMemory = null;
                chunk.flatHeightsMemory = baselines; baselines = null;
                SeamWelder.Capture(chunk.appliedHeights, chunk.edges);
                chunk.applied = true; chunk.residencyFailure = null;
                if (chunk.resident && IsCellInLoadedWindow(world, chunk))
                {
                    TerrainBuilder.EnsureRenderable(chunk.terrain, world);
                    RevealAcceptedChunk(world, chunk); // Link the restored surface and its neighbours without welding archived heights again.
                    ApplyDensity(world, chunk);
                    world.GetComponent<UCWorldGraphBindings>()?.QueueRestoredCompanionGround();
                }
                readinessRefreshPending = true; regionDemandChanged = true;
                yield return new ChunkCommitStep(ChunkCommitStage.PublishContent);
            }
            finally
            {
                if (restored != null) { DestroyCommitData(restored, native); native = null; }
                native?.Dispose(); upload?.Dispose(); baselines?.Dispose(); decoded.GridMemory.Dispose();
            }
        }
#endif

        // UC-T09-04: only an existing cell in the active transaction owns a border payload.
        private bool IsGrowthBorder(Coord cell)
        {
#if UNITY_EDITOR
            return terrainGrowthRecovery != null && archiveCapture != null && archiveCapture.SettledBytes == 0 &&
                terrainGrowthRecovery.Cells.ContainsKey(cell) && !IsProtectedArchiveCell(cell);
#else
            return false;
#endif
        }

        private bool PumpTerrainResidency(UniverseCreatorObject world)
        {
            if (world == null || !built || CommitBudgetSpent(world)) return false;
#if UNITY_EDITOR
            // UC-T09-04: the original attached, dormant and archived sources belong to rollback until publication.
            if (terrainGrowthRecovery != null) return false;
#endif
            if (lastDormantBudget != world.dormantTerrainBudgetMiB)
            { lastDormantBudget = world.dormantTerrainBudgetMiB; dormantEpoch++; }
#if UNITY_EDITOR
            if (residencyChunk == null) QueueSceneTerrainRestore();
#endif
            if (residencyChunk == null)
            {
                long headroom = world.ProductMemory.LimitBytes - world.ProductMemory.ManagedBytes - world.ProductMemory.NativeBytes;
                // Resident restoration has precedence over background retirement, even while dependent work waits.
                foreach (var chunk in pool)
                {
                    if (chunk.residencyFailure != null && headroom > chunk.residencyFailureHeadroom)
                        chunk.residencyFailure = null; // UC-T09-04: release by any shared-budget owner permits one fresh admission.
                    if (HasDormantTerrain(chunk) && (IsCellInLoadedWindow(world, chunk) || !Application.isPlaying || !world.retireDormantTerrain) &&
                        chunk.residencyFailure == null && chunk.go != null && chunk.terrain != null)
                    { residencyChunk = chunk; chunk.residencyCommit = RestoreDormantTerrain(world, chunk).GetEnumerator(); break; }
                }
            }
            if (residencyChunk != null)
            {
#if UNITY_EDITOR
                if (archiveRestoreRead != null && !archiveRestoreRead.IsCompleted) return false;
#endif
                Chunk chunk = residencyChunk; bool changed = false;
                try
                {
                    while (!CommitBudgetSpent(world))
                    {
                        double started = Time.realtimeSinceStartupAsDouble;
                        if (!chunk.residencyCommit.MoveNext()) { DisposeResidencyCommit(); break; }
                        RecordCommitStep(world, chunk.residencyCommit.Current, started); changed = true;
                    }
                    return changed;
                }
                catch (Exception error)
                {
                    chunk.residencyFailure = error.Message;
                    TerrainResidencyDiagnostic = "Cell " + chunk.cell + " restoration is pending: " + error.Message;
                    DisposeResidencyCommit();
                    chunk.residencyFailureHeadroom = world.ProductMemory.LimitBytes - world.ProductMemory.ManagedBytes - world.ProductMemory.NativeBytes;
                    return changed; // Payload survives; the refusal is observable, never treated as ready ground.
                }
            }
            if (!Application.isPlaying || !world.retireDormantTerrain || !DependenciesSettled(world)) return false;
            foreach (var chunk in pool)
            {
                if (chunk.resident || chunk.residencyAttemptEpoch == dormantEpoch || !chunk.ownsCommittedData || chunk.data == null ||
                    chunk.terrain == null || chunk.terrain.terrainData != chunk.data || chunk.inFlight || chunk.commit != null ||
                    chunk.publicationInProgress || HasDormantTerrain(chunk)) continue; // UC-T09-04: an ineligible first holder cannot starve later retirement.
                double started = Time.realtimeSinceStartupAsDouble;
                bool retired = TryRetireDormantTerrain(world, chunk);
                // One native capture per pump; its indivisible getters are reported without pretending the soft budget preempts them.
                RecordCommitStep(world, new ChunkCommitStep(ChunkCommitStage.PrepareHeights), started);
                return retired;
            }
            return false;
        }

        private void DisposeResidencyCommit()
        {
#if UNITY_EDITOR
            var read = archiveRestoreRead;
            archiveRestoreRead = null;
            if (read != null)
            {
                // A cancelled upload must still return reservations owned by an in-flight read.
                // Keep the single read slot occupied until a cancelled decode returns its leases.
                archiveRestoreRetirement = read.ContinueWith(completed =>
                {
                    if (completed.Status == TaskStatus.RanToCompletion)
                    {
                        completed.Result.GridMemory.Dispose();
                        completed.Result.BaselineMemory.Dispose();
                    }
                    else _ = completed.Exception;
                }, System.Threading.CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
#endif
            if (residencyChunk == null) return;
            var commit = residencyChunk.residencyCommit; residencyChunk.residencyCommit = null; residencyChunk = null;
            commit?.Dispose();
        }

        private void ReleaseDormantPayload(Chunk chunk)
        {
            ReleaseFarTerrain(chunk); // UC-T09-04: pending/visible displays release before the serialized source is cleared.
            if (chunk.dormantMemory != null) { dormantTerrainBytes -= chunk.dormantBytes; dormantTerrainCount--; }
            chunk.dormantMemory?.Dispose(); chunk.dormantMemory = null; chunk.dormantBytes = 0;
            UCTerrainDormantState.DestroyState(chunk.dormantTerrain); chunk.dormantTerrain = null;
            dormantEpoch++; // Budget released: previously refused cells can attempt one new admission.
        }

        private void RestoreDormantBeforeDisable()
        {
            DisposeResidencyCommit();
            var world = Owner;
            if (world == null) return;
            foreach (var chunk in pool)
            {
                if (!HasDormantTerrain(chunk)) continue;
                try { foreach (var step in RestoreDormantTerrain(world, chunk)) { } }
                catch (Exception error)
                {
                    // The component's serialized flat arrays remain the recovery authority if native allocation cannot fit.
                    TerrainResidencyDiagnostic = "Dormant cell " + chunk.cell + " remains serialized for recovery: " + error.Message;
                }
            }
        }
    }
}
