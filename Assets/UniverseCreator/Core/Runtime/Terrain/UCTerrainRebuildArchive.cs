#if UNITY_EDITOR
using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;
using UniverseCreator.Nodes;
using CompressionLevel = System.IO.Compression.CompressionLevel;

namespace UniverseCreator.TerrainSystem
{
    // UC repair 37: an Editor rebuild writes one cell at a time into its own candidate.
    // A durable manifest publishes the revision. Scenes can keep referring to the last accepted revision.
    internal sealed class UCTerrainRebuildArchive
    {
        private const int SquareFormat = 1;
        private const int RectangularFormat = 2;
        private const string Manifest = "revision";
        private const string CandidateManifest = "revision.tmp";
        private readonly object sync = new object();
        private readonly long[] cellBytes;
        private readonly string directory;
        private bool writing, published, discarded;
        private long preparedBytes;

        internal CoordRect GridCells { get; }

        private UCTerrainRebuildArchive(string directory, CoordRect cells, bool published)
        {
            this.directory = directory;
            GridCells = cells;
            this.published = published;
            if (!published) cellBytes = new long[cells.Count];
        }

        internal static UCTerrainRebuildArchive Begin(string root, Guid world, Guid revision, CoordRect cells)
        {
            ValidateBounds(cells);
            string directory = RevisionPath(root, world, revision);
            if (Directory.Exists(directory))
                throw new IOException("The terrain archive revision already exists.");
            Directory.CreateDirectory(directory);
            string candidate = Path.Combine(directory, CandidateManifest);
            using (new FileStream(candidate, FileMode.CreateNew, FileAccess.Write)) { }
            if (File.Exists(Path.Combine(directory, Manifest)))
            {
                File.Delete(candidate);
                throw new IOException("The terrain archive revision is already published.");
            }
            return new UCTerrainRebuildArchive(directory, cells, published: false);
        }

        internal static UCTerrainRebuildArchive OpenPublished(string root, Guid world, Guid revision)
        {
            string path = RevisionPath(root, world, revision);
            using var stream = File.OpenRead(Path.Combine(path, Manifest));
            using var reader = new BinaryReader(stream);
            CoordRect cells;
            switch (reader.ReadInt32())
            {
                case SquareFormat:
                    int side = reader.ReadInt32();
                    cells = new CoordRect(0, 0, side, side);
                    break;
                case RectangularFormat:
                    cells = new CoordRect(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                    break;
                default:
                    throw new InvalidDataException("The terrain archive manifest version is unsupported.");
            }
            ValidateBounds(cells);
            if (stream.Position != stream.Length)
                throw new InvalidDataException("The terrain archive manifest has unexpected trailing data.");
            return new UCTerrainRebuildArchive(path, cells, published: true);
        }

        // Called by a worker with its capture and budget lease pinned until completion. A failed
        // replacement leaves the last full candidate cell intact and eligible for a retry.
        internal long WriteCell(int x, int z, Action<Stream> writeGrids)
        {
            if (writeGrids == null) throw new ArgumentNullException(nameof(writeGrids));
            int index = CellIndex(x, z);
            string path = BeginWrite(x, z);
            try { return WriteReservedCell(index, path, writeGrids); }
            finally { EndWrite(); }
        }

        // UC-T09-04: run on the archive worker. Protected cells keep their exact
        // saved grids in the next revision without decoding or allocating terrain.
        internal long CarryForwardCell(UCTerrainRebuildArchive source, int x, int z)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            lock (source.sync)
            {
                if (!source.published || source.discarded)
                    throw new InvalidOperationException("Protected terrain requires a published source revision.");
                source.CellIndex(x, z);
            }

            int index = CellIndex(x, z);
            string path = BeginWrite(x, z);
            string temporary = path + ".tmp";
            try
            {
                if (cellBytes[index] != 0)
                    throw new InvalidOperationException("The destination archive already contains this terrain cell.");

                long bytes;
                using (var input = File.OpenRead(CellPath(source.directory, x, z)))
                using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (input.Length == 0) throw new InvalidDataException("The protected terrain archive cell is empty.");
                    input.CopyTo(output, 4096);
                    output.Flush(flushToDisk: true);
                    bytes = output.Length;
                }

                File.Move(temporary, path);
                cellBytes[index] = bytes;
                return bytes;
            }
            finally
            {
                try { File.Delete(temporary); }
                finally { EndWrite(); }
            }
        }

        // Call and resume on Unity's main thread. The candidate holder owns only the metadata
        // after a durable write. Its caller receives the metadata reservation with the holder.
        internal Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> CaptureCellAsync(
            int x, int z, TerrainData source, GameObject candidateHolder, float[,] applied, float[,] pristine,
            ProductMemoryBudget budget, bool preserveLiveEdges = false)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return CaptureCellAsync(x, z, candidateHolder, applied, pristine, budget, source.heightmapResolution,
                UCTerrainDormantState.EstimateCaptureBytes(source), () => UCTerrainDormantState.Capture(source, candidateHolder),
                preserveLiveEdges);
        }

        // UC-T09-04: write the current dormant payload without restoring a native TerrainData.
        internal Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> CaptureDormantCellAsync(
            int x, int z, UCTerrainDormantState source, GameObject parent, float[,] applied, float[,] pristine,
            ProductMemoryBudget budget)
        {
            var holder = new GameObject($"UC Archive Cell ({x}, {z})") { hideFlags = HideFlags.DontSave };
            holder.transform.SetParent(parent.transform, false);
            return CaptureCellAsync(x, z, holder, applied, pristine, budget, source.SavedHeightResolution,
                source.PayloadBytes, () =>
                {
                    var copy = holder.AddComponent<UCTerrainDormantState>();
                    try { UnityEditor.EditorUtility.CopySerialized(source, copy); return copy; }
                    catch { UCTerrainDormantState.DestroyState(copy); throw; }
                }, preserveLiveEdges: true);
        }

        private async Task<(UCTerrainDormantState State, ProductMemoryBudget.Lease Memory, long Bytes)> CaptureCellAsync(
            int x, int z, GameObject candidateHolder, float[,] applied, float[,] pristine, ProductMemoryBudget budget,
            int resolution, long captureBytes, Func<UCTerrainDormantState> captureState, bool preserveLiveEdges)
        {
            // Task 37: validate the capture's Unity metadata owner before reserving the archive writer.
            if (candidateHolder == null) throw new ArgumentNullException(nameof(candidateHolder));
            int index = CellIndex(x, z);
            string path = BeginWrite(x, z); // Claim the only writer before allocating any capture grids.
            UCTerrainDormantState state = null;
            ProductMemoryBudget.Lease metadata = null;
            try
            {
                if (candidateHolder.GetComponent<UCTerrainDormantState>() != null)
                    throw new InvalidOperationException("The candidate holder already owns terrain recovery metadata.");
                if (!UCTerrainDormantState.IsHeightGrid(applied, resolution) || !UCTerrainDormantState.IsHeightGrid(pristine, resolution))
                    throw new InvalidDataException("Terrain rebuild baselines must use the native height lattice.");

                // Baselines may be edited by later stages. The worker reads only these owned
                // copies, with enough headroom for capture, codec buffers and compression.
                using var scratch = budget.Reserve(checked(captureBytes +
                    2L * resolution * resolution * sizeof(float) + UCTerrainDormantState.RebuildEdgeBytes(resolution) + 256 * 1024));
                state = captureState();
                state.CaptureRebuildLayerRecipes();
                var appliedSnapshot = (float[,])applied.Clone();
                var write = state.CaptureRebuildGridWriter(appliedSnapshot, (float[,])pristine.Clone());
                var edges = new EdgeSet();
                if (preserveLiveEdges) state.CaptureSavedHeightEdges(edges);
                else SeamWelder.Capture(appliedSnapshot, edges);
                metadata = budget.Reserve(state.RebuildMetadataBytes);
                long bytes = await Task.Run(() => WriteReservedCell(index, path, write));
                if (state == null) throw new InvalidOperationException("The candidate terrain holder was removed during its write.");
                state.SetRebuildEdges(edges);
                state.ReleaseRebuildGrids();
                var result = (state, metadata, bytes);
                state = null;
                metadata = null;
                return result;
            }
            finally
            {
                try
                {
                    if (state != null) UCTerrainDormantState.DestroyState(state);
                    metadata?.Dispose();
                }
                finally { EndWrite(); }
            }
        }

        private string BeginWrite(int x, int z)
        {
            lock (sync)
            {
                RequireIdleCandidate();
                string path = CellPath(directory, x, z);
                preparedBytes = 0; // A later cell write invalidates the prepared manifest size.
                writing = true;
                return path;
            }
        }

        private void EndWrite() { lock (sync) writing = false; }

        private long WriteReservedCell(int index, string path, Action<Stream> writeGrids)
        {
            string temporary = path + ".tmp";
            try
            {
                long bytes;
                using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    using (var compressed = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                        writeGrids(compressed);
                    file.Flush(flushToDisk: true);
                    bytes = file.Length;
                }
                if (cellBytes[index] == 0) File.Move(temporary, path);
                else ReplaceCellFile(temporary, path);
                cellBytes[index] = bytes;
                return bytes;
            }
            finally { File.Delete(temporary); }
        }

        // UC repair 37: a cell rewrite needs a same-directory rename. Windows File.Replace
        // also merges destination metadata and failed in the Unity Editor's seam pass.
        private static void ReplaceCellFile(string source, string destination)
        {
            if (Path.DirectorySeparatorChar != '\\')
            {
                File.Replace(source, destination, null);
                return;
            }

            const int replaceExisting = 0x1;
            if (!MoveFileEx(source, destination, replaceExisting))
                throw new IOException("Could not replace terrain archive cell '" + Path.GetFileName(destination) + "'.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existingFile, string newFile, int flags);

        // Readers share deletion so a staged seam or water pass can atomically replace the old cell.
        internal Stream OpenCell(int x, int z)
        {
            CellIndex(x, z);
            lock (sync)
            {
                if (discarded) throw new InvalidOperationException("The terrain archive was discarded.");
                var file = new FileStream(CellPath(directory, x, z), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return new GZipStream(file, CompressionMode.Decompress);
            }
        }

        // UC repair 37: hold one height lattice for settlement without admitting a native restore.
        // The caller owns the returned reservation until it is done sampling the grid.
        internal async Task<(float[,] Heights, ProductMemoryBudget.Lease Memory)> ReadHeightCellAsync(
            int x, int z, UCTerrainDormantState state, ProductMemoryBudget budget, bool pristine)
        {
            CellIndex(x, z);
            if (state == null) throw new ArgumentNullException(nameof(state));
            var decode = state.CreateRebuildHeightReader(pristine);
            ProductMemoryBudget.Lease memory = budget.Reserve(state.RebuildHeightBytes);
            try
            {
                using var scratch = budget.Reserve(256 * 1024);
                var heights = await Task.Run(() =>
                {
                    using Stream stream = OpenCell(x, z);
                    return decode(stream);
                });
                var result = (heights, memory);
                memory = null;
                return result;
            }
            finally { memory?.Dispose(); }
        }

        // UC repair 37: reserve memory before scheduling a read. The commit pump can
        // release the grids after upload while keeping the two accepted baselines pinned.
        // The result stays detached so a superseded restore cannot publish to a live holder.
        internal async Task<(UCTerrainDormantState.RebuildGrids Grids, ProductMemoryBudget.Lease GridMemory,
            ProductMemoryBudget.Lease BaselineMemory)> ReadCellAsync(int x, int z, UCTerrainDormantState state,
            ProductMemoryBudget budget)
        {
            CellIndex(x, z);
            if (state == null) throw new ArgumentNullException(nameof(state));
            var decode = state.CreateRebuildGridReader();
            ProductMemoryBudget.Lease grids = null, baselines = null;
            try
            {
                grids = budget.Reserve(state.RebuildGridReadBytes);
                baselines = budget.Reserve(state.RebuildBaselineBytes);
                var decoded = await Task.Run(() =>
                {
                    using Stream stream = OpenCell(x, z);
                    return decode(stream);
                });
                var result = (decoded, grids, baselines);
                grids = null;
                baselines = null;
                return result;
            }
            finally
            {
                grids?.Dispose();
                baselines?.Dispose();
            }
        }

        // Claim the candidate writer before decode. The callback runs on the worker
        // and may edit array values only, with false skipping the disk replacement.
        // Decode, mutation or write failures leave the last complete cell recoverable.
        internal async Task<bool> RewriteCellAsync(int x, int z, UCTerrainDormantState state,
            ProductMemoryBudget budget, Func<UCTerrainDormantState.RebuildGrids, bool> revise)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (revise == null) throw new ArgumentNullException(nameof(revise));
            int index = CellIndex(x, z);
            string path = BeginWrite(x, z);
            try
            {
                if (cellBytes[index] == 0)
                    throw new InvalidOperationException("Capture the terrain cell before revising it.");
                EdgeSet currentEdges = state.RebuildEdges;
                if (currentEdges == null || !currentEdges.Matches(currentEdges.resolution))
                    throw new InvalidOperationException("The terrain archive holder is missing its saved seam samples.");
                var decode = state.CreateRebuildGridReader();
                var encode = state.CreateRebuildGridWriter();
                using var scratch = budget.Reserve(checked(state.RebuildGridReadBytes + state.RebuildBaselineBytes +
                    UCTerrainDormantState.RebuildEdgeBytes(currentEdges.resolution) + 256 * 1024));
                var edges = await Task.Run(() =>
                {
                    UCTerrainDormantState.RebuildGrids grids;
                    using (Stream stream = OpenCell(x, z)) grids = decode(stream);
                    if (!revise(grids)) return null;
                    var replacementEdges = new EdgeSet();
                    SeamWelder.Capture(grids.Applied, replacementEdges);
                    WriteReservedCell(index, path, output => encode(output, grids));
                    return replacementEdges;
                });
                if (edges == null) return false;
                if (state == null) throw new InvalidOperationException("The candidate terrain holder was removed during its write.");
                state.SetRebuildEdges(edges);
                return true;
            }
            finally { EndWrite(); }
        }

        // Prepare on a worker. Only the main thread that still owns the rebuild may
        // make the prepared revision visible by calling CompletePublication.
        internal void PreparePublication()
        {
            lock (sync)
            {
                long total = CountCompleteCellBytes();
                string candidate = Path.Combine(directory, CandidateManifest);
                using var stream = new FileStream(candidate, FileMode.Truncate, FileAccess.Write);
                using var writer = new BinaryWriter(stream);
                // UC-T09-04: keep ordinary square revisions readable by existing releases.
                var cells = GridCells;
                if (cells.offset == Coord.Zero && cells.size.x == cells.size.z)
                {
                    writer.Write(SquareFormat);
                    writer.Write(cells.size.x);
                }
                else
                {
                    writer.Write(RectangularFormat);
                    writer.Write(cells.offset.x);
                    writer.Write(cells.offset.z);
                    writer.Write(cells.size.x);
                    writer.Write(cells.size.z);
                }
                writer.Flush();
                stream.Flush(flushToDisk: true);
                preparedBytes = checked(total + stream.Length);
            }
        }

        private long CountCompleteCellBytes()
        {
            RequireIdleCandidate();
            long total = 0;
            foreach (long bytes in cellBytes)
            {
                if (bytes == 0) throw new InvalidOperationException("The terrain archive still has unbuilt cells.");
                total = checked(total + bytes);
            }
            return total;
        }

        internal long Publish()
        {
            lock (sync)
            {
                PreparePublication();
                return CompletePublication();
            }
        }

        internal long CompletePublication()
        {
            lock (sync)
            {
                RequireIdleCandidate();
                if (preparedBytes == 0) throw new InvalidOperationException("The terrain archive manifest is not ready to publish.");
                // Move one closed file within the directory. Readers holding cell files never block this transition.
                File.Move(Path.Combine(directory, CandidateManifest), Path.Combine(directory, Manifest));
                published = true;
                return preparedBytes;
            }
        }

        internal void Discard()
        {
            lock (sync)
            {
                if (discarded) return;
                RequireIdleCandidate();
                // Only remove files owned by this revision. Published revisions can still be referenced by saved scenes.
                Coord max = GridCells.Max;
                for (int z = GridCells.offset.z; z < max.z; z++)
                    for (int x = GridCells.offset.x; x < max.x; x++)
                    {
                        string path = CellPath(directory, x, z);
                        File.Delete(path);
                        File.Delete(path + ".tmp");
                    }
                File.Delete(Path.Combine(directory, CandidateManifest));
                Directory.Delete(directory);
                discarded = true;
            }
        }

        private void RequireIdleCandidate()
        {
            if (writing || published || discarded)
                throw new InvalidOperationException("Terrain archive changes require an idle candidate revision.");
        }

        internal int CellIndex(int x, int z)
        {
            var cells = GridCells;
            Coord max = cells.Max;
            if (x < cells.offset.x || x >= max.x) throw new ArgumentOutOfRangeException(nameof(x));
            if (z < cells.offset.z || z >= max.z) throw new ArgumentOutOfRangeException(nameof(z));
            return (z - cells.offset.z) * cells.size.x + (x - cells.offset.x);
        }

        internal Coord CellAtIndex(int index)
        {
            var cells = GridCells;
            if ((uint)index >= (uint)cells.Count) throw new ArgumentOutOfRangeException(nameof(index));
            return new Coord(cells.offset.x + index % cells.size.x, cells.offset.z + index / cells.size.x);
        }

        private static string CellPath(string path, int x, int z) => Path.Combine(path,
            x.ToString(CultureInfo.InvariantCulture) + "_" + z.ToString(CultureInfo.InvariantCulture) + ".ucg");

        private static string RevisionPath(string root, Guid world, Guid revision)
        {
            if (world == Guid.Empty) throw new ArgumentException("A terrain archive requires a world identity.", nameof(world));
            if (revision == Guid.Empty) throw new ArgumentException("A terrain archive requires a revision identity.", nameof(revision));
            return Path.Combine(Path.GetFullPath(root), world.ToString("N"), revision.ToString("N"));
        }

        private static void ValidateBounds(CoordRect cells)
        {
            const int limit = UniverseCreatorObject.MaxChunkCountPerSide;
            if (cells.size.x < 1 || cells.size.x > limit || cells.size.z < 1 || cells.size.z > limit ||
                cells.offset.x > int.MaxValue - cells.size.x || cells.offset.z > int.MaxValue - cells.size.z)
                throw new ArgumentOutOfRangeException(nameof(cells), "The terrain archive grid bounds are invalid.");
        }
    }
}
#endif
