// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 1: Terrain Core
//
//  File:    TileWindows.cs
//  Purpose: Builds the alternative views of a chunk that a neighbourhood-aware
//           node needs: the same chunk with ghost margins around it, and the
//           whole world at a coarse resolution.
//
//  WHY THIS EXISTS
//  ---------------
//  A node that only reads one pixel at a time is correct on any rect. A node that
//  reads a NEIGHBOURHOOD is not: at a chunk seam the neighbours are missing, so
//  the answer changes depending on which chunk asked. That is what a user sees as
//  a vein, a step or a see-saw along the tile grid.
//
//  There are two different fixes, and the distinction matters:
//
//   - A blur, a curvature, a distance transform or a window extreme reads a
//     BOUNDED neighbourhood. Re-pulling the input over a slightly larger rect and
//     cropping the ghost ring off afterwards makes the result identical to what a
//     single world-sized evaluation would have produced. Expand + Crop.
//
//   - Flow accumulation reads an UNBOUNDED one: the land draining through a cell
//     can start anywhere upstream, tens of chunks away. No finite margin fixes
//     that, and a bigger one only moves the seam. The drainage has to be solved
//     once for the whole world and then read per chunk. WholeWorld.
//
//  Both work by re-pulling the upstream graph at a different rect, which is only
//  possible because every Creator is a function of world position rather than of
//  pixel index. That property is what makes this file legal.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using UnityEngine;
using UniverseCreator.Nodes.Combiners;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Modifiers;
using UniverseCreator.Nodes.Selectors;

namespace UniverseCreator.Nodes
{
    /// <summary>
    /// Alternative rects a node can re-pull its input through when one chunk on its
    /// own is not enough information to answer correctly.
    /// </summary>
    public static class TileWindows
    {
        /// <summary>Largest admitted whole-world drainage lattice supported by the bounded solver and accounting paths, in cells per side.</summary>
        public const int MaximumDrainageResolution = 2048;

        /// <summary>UC repair 30: preserves requested drainage detail within the supported bound instead of silently capping large worlds at 512.</summary>
        /// <param name="requested">Requested cells per side; values below 16 retain the legacy minimum of 16.</param>
        /// <returns>The requested resolution, or 16 for a smaller request; storage still requires separate budget admission.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException">The request exceeds 2048 cells per side.</exception>
        public static int DrainageResolution(int requested)
        {
            if (requested > MaximumDrainageResolution)
                throw new System.ArgumentOutOfRangeException(nameof(requested),
                    "Whole-world drainage supports at most 2048 cells per side; larger requests require a separately verified solver and memory budget.");
            return Mathf.Max(16, requested);
        }

        /// <summary>UC-T02-08: converts a finite world-space neighbourhood to conservative sample margins on an anisotropic grid.</summary>
        /// <param name="tile">Non-null tile with at least two samples and positive finite world size on both horizontal axes.</param>
        /// <param name="radiusMetres">Finite nonnegative reach in metres.</param>
        /// <returns>Samples on each side, including one interpolation sample; zero for zero reach.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException">The radius or grid is invalid, or the sample count overflows.</exception>
        public static int MarginForMetres(TileData tile, float radiusMetres)
        {
            if (tile == null || tile.rect.size.x < 2 || tile.rect.size.z < 2 ||
                float.IsNaN(radiusMetres) || float.IsInfinity(radiusMetres) || radiusMetres < 0 ||
                float.IsNaN(tile.worldSize.x) || float.IsInfinity(tile.worldSize.x) || tile.worldSize.x <= 0 ||
                float.IsNaN(tile.worldSize.z) || float.IsInfinity(tile.worldSize.z) || tile.worldSize.z <= 0)
                throw new System.ArgumentOutOfRangeException(nameof(radiusMetres), "A finite radius and positive sample spacing are required.");
            if (radiusMetres == 0) return 0;
            double spacing = System.Math.Min((double)tile.worldSize.x / (tile.rect.size.x - 1), (double)tile.worldSize.z / (tile.rect.size.z - 1));
            double samples = System.Math.Ceiling(radiusMetres / spacing) + 1;
            if (samples > int.MaxValue) throw new System.ArgumentOutOfRangeException(nameof(radiusMetres));
            return (int)samples;
        }

        /// <summary>
        /// The same chunk with <paramref name="margin"/> ghost pixels added on every
        /// side, bound to its own evaluator so an input can be pulled at the wider
        /// rect. Returns null when there is no graph to pull through.
        /// </summary>
        /// <remarks>
        /// The world placement is stretched by exactly the margin's worth of metres,
        /// so a Creator sampling absolute coordinates produces the true continuation
        /// of the terrain outside the chunk rather than a repeat of its edge.
        /// </remarks>
        public static TileData Expand(TileData tile, int margin)
        {
            if (tile == null || margin <= 0 || tile.Graph == null) return null;

            // UC-T02-08: refuse overflow rather than wrap an oversized halo into an unrelated coordinate window.
            if ((long)tile.rect.size.x + 2L * margin > int.MaxValue || (long)tile.rect.size.z + 2L * margin > int.MaxValue ||
                (long)tile.rect.offset.x - margin < int.MinValue || (long)tile.rect.offset.z - margin < int.MinValue)
                throw new System.ArgumentOutOfRangeException(nameof(margin));

            float scaleX = tile.rect.size.x > 1
                ? tile.worldSize.x / (tile.rect.size.x - 1) : tile.worldSize.x;
            float scaleZ = tile.rect.size.z > 1
                ? tile.worldSize.z / (tile.rect.size.z - 1) : tile.worldSize.z;

            CoordRect rect = new CoordRect(
                new Coord(tile.rect.offset.x - margin, tile.rect.offset.z - margin),
                new Coord(tile.rect.size.x + margin * 2, tile.rect.size.z + margin * 2));

            Vector3 pos = new Vector3(tile.worldPos.x - scaleX * margin,
                                      tile.worldPos.y,
                                      tile.worldPos.z - scaleZ * margin);

            Vector3 size = new Vector3(tile.worldSize.x + scaleX * margin * 2,
                                       tile.worldSize.y,
                                       tile.worldSize.z + scaleZ * margin * 2);

            return Bind(tile, rect, pos, size);
        }

        /// <summary>
        /// A tile covering the ENTIRE world at <paramref name="resPerSide"/> pixels
        /// per side, bound to its own evaluator. Returns null when there is no graph
        /// to pull through.
        /// </summary>
        /// <param name="tile">Captured tile with a bound graph; null or an absent graph returns null.</param>
        /// <param name="resPerSide">Requested cells per side; minimum 16, maximum 2048. Storage requires budget admission.</param>
        /// <returns>A separately evaluated whole-world view, or null without a graph; retire through the parent after use.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException">A bound graph requests more than 2048 cells per side.</exception>
        /// <remarks>
        /// Coarse on purpose. This exists for quantities that are global but
        /// smooth - which way water leaves a cell, and how much land is behind it -
        /// and those are decided by the shape of the landscape, not by its last
        /// metre of detail. Solving them at chunk resolution over the whole world
        /// would cost hundreds of times more and change the answer very little.
        /// </remarks>
        public static TileData WholeWorld(TileData tile, int resPerSide)
        {
            if (tile == null || tile.Graph == null) return null;

            int res = DrainageResolution(resPerSide); // UC repair 30: every view and solver uses the same explicit bound.

            Vector3 size = new Vector3(Mathf.Max(1f, tile.fullWorldSize.x),
                                       tile.worldSize.y,
                                       Mathf.Max(1f, tile.fullWorldSize.z));

            Vector3 pos = new Vector3(tile.fullWorldPos.x,
                                      tile.worldPos.y,
                                      tile.fullWorldPos.z);

            // Offset 0: this rect is its own coordinate space covering the world, not
            // a window into the chunk grid, so an inherited offset would shift every
            // world-space sample by one chunk's worth of pixels.
            CoordRect rect = new CoordRect(new Coord(0, 0), new Coord(res, res));

            return Bind(tile, rect, pos, size);
        }

        // One construction path for both views: a fresh TileData carrying the parent's
        // world bounds and height range, bound to a fresh evaluator over the same
        // graph. Each evaluator keeps its own visiting set and local products.
        private static TileData Bind(TileData tile, CoordRect rect, Vector3 pos, Vector3 size)
        {
            TileData view = new TileData(tile.chunkCoord, rect, pos, size, tile.worldHeight);
            tile.CopyViewContext(view); // UC-T07-08: halo functions retain arguments on the requested lattice and the shared input/lifetime owners.
            view.Bind(tile.CreateWindowEvaluator());
            return view;
        }

        // UC repair 37 / D27: one worker retains completed pure fields for its captured graph evaluation.
        // D27 (2026-12-19): a request is answered either by the exact same sample rect, or - when the
        // cached field was computed on the SAME sample lattice over a LARGER rect that contains it - by
        // cropping the requested window out of the cached field. The padding-only halos (biome splat,
        // lake basin, bank seats) each add a different ring, so before D27 the terrain chain was
        // recomputed from the creators for every distinct padded rect (18 tectonic evaluations per
        // chunk in the measured profile). Cropped answers are bit-identical because a pure node is a
        // function of world position, and the tile, position and extent of the sub-rect are exact.
        internal sealed class ProductCache : IDisposable
        {
            private const int MaximumEntries = 128;

            private struct CachedWindow
            {
                internal (string Node, Coord Offset, Coord Size, Vector3 Position, Vector3 Extent) Key;
                internal string Node;
                internal Coord Offset;
                internal Coord Size;
                internal float PosX, PosZ, ScaleX, ScaleZ;
                internal float WorldY, WorldHeight;
                internal ProductMemoryBudget.Entry Entry;
            }

            private readonly ProductMemoryBudget budget;
            private readonly Dictionary<(string Node, Coord Offset, Coord Size, Vector3 Position, Vector3 Extent), ProductMemoryBudget.Entry>
                entries = new();
            private readonly List<CachedWindow> windows = new();
            private readonly Dictionary<string, bool> shareable = new();
            private int lastSearch;

            // Diagnostic only: set the environment variable UC_TRACE_WINDOWS=1 before starting Unity.
            private static readonly bool Trace = Environment.GetEnvironmentVariable("UC_TRACE_WINDOWS") == "1";

            internal ProductCache(ProductMemoryBudget budget) => this.budget = budget;

            // LARGEST WINDOW FIRST (experiment, off unless UC_LARGEST_FIRST=1 is set before Unity starts).
            // A chunk asks for one node at several halo widths, smallest first. Finished chunks tell
            // later ones the widest halo, which is then computed once and cropped for the others.
            private static readonly bool LargestFirst = Environment.GetEnvironmentVariable("UC_LARGEST_FIRST") == "1";
            private static readonly object MarginGate = new object();
            private static readonly Dictionary<(string Node, int Spacing), int> knownMargins = new();
            private static TerrainSystem.GenerationRunId knownRun;
            private readonly Dictionary<(string Node, int Spacing), int> seenMargins = new();
            private TerrainSystem.GenerationRunId seenRun;

            // Chunk-grid views only: offset 0 or negative and equal on both axes, smaller than the world.
            private static bool IsChunkWindow(TileData tile)
                => tile.RunId.IsAssigned && tile.rect.size.x > 1 && tile.rect.offset.x <= 0 &&
                   tile.rect.offset.x == tile.rect.offset.z &&
                   (tile.worldSize.x < tile.fullWorldSize.x ||
                    WorldFirstContext.IsBuildWindow(tile.worldSize.x / (tile.rect.size.x - 1)));

            private static int SpacingKey(TileData tile)
                => Mathf.RoundToInt(tile.worldSize.x / (tile.rect.size.x - 1) * 1000f);

            /// <summary>Samples to add on each side so this request computes the widest window needed; 0 for none.</summary>
            internal int ExtraMargin(Graph graph, TileData tile, Generator node)
            {
                if (!(LargestFirst || WorldFirstContext.Spacing > 0f) || node.disabled || !IsChunkWindow(tile) || !IsPureTerrainBranch(graph, node)) return 0;
                lock (MarginGate)
                {
                    if (!knownRun.Equals(tile.RunId) || !knownMargins.TryGetValue((node.id, SpacingKey(tile)), out int widest))
                        return 0;
                    int extra = Math.Max(0, widest + tile.rect.offset.x);
                    if (Trace && extra > 0)
                        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", FormattableString.Invariant(
                            $"UC_EXTRA node={node.id} offset={tile.rect.offset.x} size={tile.rect.size.x} widest={widest} extra={extra}"));
                    return extra;
                }
            }

            private void NoteMargin(TileData tile, Generator node)
            {
                if (!(LargestFirst || WorldFirstContext.Spacing > 0f) || !IsChunkWindow(tile)) return;
                var key = (node.id, SpacingKey(tile));
                seenRun = tile.RunId;
                if (!seenMargins.TryGetValue(key, out int widest) || -tile.rect.offset.x > widest)
                    seenMargins[key] = -tile.rect.offset.x;
            }

            private void PublishMargins()
            {
                if (seenMargins.Count == 0) return;
                lock (MarginGate)
                {
                    if (!knownRun.Equals(seenRun)) { knownMargins.Clear(); knownRun = seenRun; }
                    foreach (var pair in seenMargins)
                        if (!knownMargins.TryGetValue(pair.Key, out int widest) || pair.Value > widest)
                            knownMargins[pair.Key] = pair.Value;
                }
                seenMargins.Clear();
            }

            /// <summary>UC-T03-10 (Phase 4.2): seeds margins measured by an earlier build so the probe can be skipped.</summary>
            internal static void SeedKnownMargins(TerrainSystem.GenerationRunId run, int spacingKey, Dictionary<string, int> margins)
            {
                lock (MarginGate)
                {
                    knownMargins.Clear();
                    knownRun = run;
                    if (margins != null)
                        foreach (var pair in margins) knownMargins[(pair.Key, spacingKey)] = pair.Value;
                }
            }

            /// <summary>UC-T03-10 (Phase 4.2): copies the margins learned in this run for one spacing, for saving to EditorPrefs.</summary>
            internal static void ExportKnownMargins(TerrainSystem.GenerationRunId run, int spacingKey, Dictionary<string, int> into)
            {
                if (into == null) return;
                lock (MarginGate)
                {
                    if (!knownRun.Equals(run)) return;
                    foreach (var pair in knownMargins)
                        if (pair.Key.Spacing == spacingKey) into[pair.Key.Node] = pair.Value;
                }
            }

            internal bool TryGet(TileData tile, Generator node, out object product)
            {
                product = null;
                var key = (node.id, tile.rect.offset, tile.rect.size, tile.worldPos, tile.worldSize);
                if (entries.TryGetValue(key, out var entry))
                {
                    if (tile.TryRetainedProduct(new RetainedProduct { memoryOwner = budget, memoryEntry = entry }, out product))
                        return true;
                    entries.Remove(key);
                    RemoveWindow(entry);
                }

                // D27: containment reuse on the same sample lattice. Matrices keep the lattice
                // index (rect.offset) as their position index, so a tile is covered by a cached
                // window only when both its rect and its world position lie inside that window.
                if (node.disabled || windows.Count == 0) return false;
                float scaleX = LatticeScale(tile.worldSize.x, tile.rect.size.x);
                float scaleZ = LatticeScale(tile.worldSize.z, tile.rect.size.z);
                if (!(scaleX > 0f) || !(scaleZ > 0f)) return false;
                // GWTS fix (2026-12-21): sample spacing is worldSize/(size-1), the same rule Matrix.PixelSize uses.
                double tileSpacingX = tile.rect.size.x > 1 ? tile.worldSize.x / (tile.rect.size.x - 1f) : tile.worldSize.x;
                double tileSpacingZ = tile.rect.size.z > 1 ? tile.worldSize.z / (tile.rect.size.z - 1f) : tile.worldSize.z;

                int reqX0 = tile.rect.offset.x, reqX1 = reqX0 + tile.rect.size.x;
                int reqZ0 = tile.rect.offset.z, reqZ1 = reqZ0 + tile.rect.size.z;
                double reqWorldX0 = tile.worldPos.x, reqWorldX1 = tile.worldPos.x + tile.worldSize.x;
                double reqWorldZ0 = tile.worldPos.z, reqWorldZ1 = tile.worldPos.z + tile.worldSize.z;

                // Walk the active ring backwards so the most recently stored (largest) field wins.
                int count = windows.Count;
                for (int k = 1; k <= count; k++)
                {
                    int w = lastSearch - k;
                    if (w < 0) w += count;
                    CachedWindow candidate = windows[w];
                    if (!ReferenceEquals(candidate.Node, node.id)) continue;

                    long cx0 = candidate.Offset.x, cx1 = cx0 + candidate.Size.x;
                    long cz0 = candidate.Offset.z, cz1 = cz0 + candidate.Size.z;
                    if (cx0 > reqX0 || cx1 < reqX1 || cz0 > reqZ0 || cz1 < reqZ1) continue;
                    if (candidate.Offset.x == reqX0 && candidate.Offset.z == reqZ0 &&
                        candidate.Size.x == tile.rect.size.x && candidate.Size.z == tile.rect.size.z)
                        continue; // Exact rect was handled above; a stale entry there was evicted.

                    // Same sample lattice: every requested world sample must land on a cached sample.
                    double wx0 = candidate.PosX + (reqX0 - cx0) * (double)candidate.ScaleX;
                    double wz0 = candidate.PosZ + (reqZ0 - cz0) * (double)candidate.ScaleZ;
                    if (Math.Abs(wx0 - reqWorldX0) > 1e-2 + 1e-5 * Math.Abs(reqWorldX0)) continue;
                    if (Math.Abs(wz0 - reqWorldZ0) > 1e-2 + 1e-5 * Math.Abs(reqWorldZ0)) continue;
                    // GWTS fix (2026-12-21): the origin test alone is not a lattice test. A chunk tile
                    // at the world corner and the WholeWorld view share the same corner position, so a
                    // 513-sample chunk window (1 km span, ~1.95 m spacing) passed as covering a 512-sample
                    // world view (16 km span, ~31.3 m spacing). The river/drainage solve then ran on a
                    // 1 km patch, found every cell under the sea and traced no channel. Spacing must match.
                    double candSpacingX = candidate.ScaleX;
                    double candSpacingZ = candidate.ScaleZ;
                    if (Math.Abs(candSpacingX - tileSpacingX) > 1e-3 * Math.Max(Math.Abs(tileSpacingX), 1e-6)) continue;
                    if (Math.Abs(candSpacingZ - tileSpacingZ) > 1e-3 * Math.Max(Math.Abs(tileSpacingZ), 1e-6)) continue;
                    if (candidate.WorldY != tile.worldPos.y) continue;
                    if (!tile.TryRetainedProduct(new RetainedProduct { memoryOwner = budget, memoryEntry = candidate.Entry }, out object cached))
                        continue;
                    if (!(cached is Matrix source)) continue;

                    int srcW = candidate.Size.x;
                    int reqW = tile.rect.size.x, reqH = tile.rect.size.z;
                    int dx = (int)(reqX0 - cx0), dz = (int)(reqZ0 - cz0);
                    Matrix cropped = new Matrix(new CoordRect(reqX0, reqZ0, reqW, reqH));
                    cropped.worldPos = new Vector3((float)wx0, tile.worldPos.y, (float)wz0);
                    cropped.worldSize = new Vector3(reqW > 1 ? (float)((reqW - 1) * candidate.ScaleX) : tile.worldSize.x,
                                                    tile.worldSize.y,
                                                    reqH > 1 ? (float)((reqH - 1) * candidate.ScaleZ) : tile.worldSize.z);
                    cropped.worldHeight = candidate.WorldHeight;

                    float[] srcArr = source.arr;
                    float[] dstArr = cropped.arr;
                    for (int z = 0; z < reqH; z++)
                        Array.Copy(srcArr, (z + dz) * srcW + dx, dstArr, z * reqW, reqW);

                    if (source.trenchReference != null)
                    {
                        Matrix refSrc = source.trenchReference;
                        Matrix refDst = cropped.Blank();
                        for (int z = 0; z < reqH; z++)
                            Array.Copy(refSrc.arr, (z + dz) * srcW + dx, refDst.arr, z * reqW, reqW);
                        cropped.trenchReference = refDst;
                    }

                    product = cropped;
                    if (Trace)
                        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", FormattableString.Invariant(
                            $"UC_CROP node={node.id} req={reqX0},{tile.rect.size.x} from={candidate.Offset.x},{candidate.Size.x}"));
                    return true;
                }
                return false;
            }

            internal void Remember(Graph graph, TileData tile, Generator node, Matrix matrix)
            {
                bool pure = IsPureTerrainBranch(graph, node);
                // One line per computed Matrix (output 0). Debug.Log is safe to call from worker threads.
                if (Trace)
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", FormattableString.Invariant(
                        $"UC_WINDOW chunk={tile.chunkCoord.x},{tile.chunkCoord.z} node={node.GetType().Name} id={node.id} offset={tile.rect.offset.x},{tile.rect.offset.z} size={tile.rect.size.x}x{tile.rect.size.z} origin={tile.worldPos.x:F2},{tile.worldPos.z:F2} spacing={LatticeScale(tile.worldSize.x, tile.rect.size.x):F4} shared={pure}"));
                if (!pure) return;
                NoteMargin(tile, node);
                var key = (node.id, tile.rect.offset, tile.rect.size, tile.worldPos, tile.worldSize);
                if (entries.TryGetValue(key, out var previous))
                {
                    budget.ForgetTransient(previous);
                    entries.Remove(key);
                    RemoveWindow(previous);
                }
                else if (windows.Count >= MaximumEntries) return;

                // D27: a new window whose lattice covers existing cached windows supersedes them.
                // Symmetric containment of world extent and index extent proves both samples are on
                // the same lattice and that the new field answers every request the old one could.
                float scaleX = LatticeScale(tile.worldSize.x, tile.rect.size.x);
                float scaleZ = LatticeScale(tile.worldSize.z, tile.rect.size.z);
                if (scaleX > 0f && scaleZ > 0f)
                {
                    int nx0 = tile.rect.offset.x, nx1 = nx0 + tile.rect.size.x;
                    int nz0 = tile.rect.offset.z, nz1 = nz0 + tile.rect.size.z;
                    float npw = tile.worldPos.x + tile.worldSize.x, nph = tile.worldPos.z + tile.worldSize.z;
                    for (int i = windows.Count - 1; i >= 0; i--)
                    {
                        CachedWindow old = windows[i];
                        if (old.Size.x >= tile.rect.size.x && old.Size.z >= tile.rect.size.z) continue;
                        if (Math.Abs(old.ScaleX - scaleX) > 1e-4f * Math.Max(1f, scaleX) || Math.Abs(old.ScaleZ - scaleZ) > 1e-4f * Math.Max(1f, scaleZ)) continue;
                        if (old.WorldY != tile.worldPos.y) continue;
                        if (old.Offset.x < nx0 || old.Offset.z < nz0) continue;
                        if (old.Offset.x + old.Size.x > nx1 || old.Offset.z + old.Size.z > nz1) continue;
                        if (old.PosX < tile.worldPos.x - 1e-2f || old.PosZ < tile.worldPos.z - 1e-2f) continue;
                        if (old.PosX + old.ScaleX * (old.Size.x - 1) > npw + 1e-2f || old.PosZ + old.ScaleZ * (old.Size.z - 1) > nph + 1e-2f) continue;
                        if (entries.Remove(old.Key, out var evicted)) budget.ForgetTransient(evicted);
                        windows.RemoveAt(i);
                    }
                }

                entries[key] = tile.RetainWindowProduct(matrix);
                if (windows.Count >= MaximumEntries) windows.RemoveAt(0);
                windows.Add(new CachedWindow
                {
                    Key = key,
                    Node = node.id, Offset = key.offset, Size = key.size,
                    PosX = tile.worldPos.x, PosZ = tile.worldPos.z,
                    ScaleX = scaleX, ScaleZ = scaleZ,
                    WorldY = tile.worldPos.y, WorldHeight = tile.worldHeight,
                    Entry = entries[key]
                });
                lastSearch = windows.Count - 1;
            }

            private void RemoveWindow(ProductMemoryBudget.Entry entry)
            {
                for (int i = 0; i < windows.Count; i++)
                {
                    if (!ReferenceEquals(windows[i].Entry, entry)) continue;
                    windows.RemoveAt(i);
                    if (lastSearch >= windows.Count) lastSearch = windows.Count - 1;
                    return;
                }
            }

            private static float LatticeScale(float worldExtent, int size)
                => size > 1 ? worldExtent / (size - 1) : worldExtent;

            // Only these audited types and their complete input chains can bypass evaluation.
            // Unknown nodes may depend on local state or emit publications even when returning a Matrix.
            // D27: added the remaining pure creators of the V6.5 terrain chain and the pointwise/window
            // modifiers proven to read only their input matrix and world space (TectonicPlateSeed,
            // RidgedMultifractal, GlacialCarve, CoastalErosion, CoastalShelfShaper, SlopeSelector,
            // Invert, Blur). GlacialCarve and SlopeSelector are neighbourhood nodes: their answer on a
            // rect depends only on the field over that rect's padded input, so cropping is exact.
            private bool IsPureTerrainBranch(Graph graph, Generator node)
            {
                if (shareable.TryGetValue(node.id, out bool pure)) return pure;
                Type type = node.GetType();
                if (node.disabled) return false;
                // D33 (GWTS perf): the D30 relief chain added T45 Levels and T43/T44 Simplex between the
                // creators and the modifiers. Without them here the whole downstream branch lost sharing,
                // so every padded window (splat, lake basin, bank seats) re-ran Tectonic + Glacial + Droplet
                // from scratch per chunk (measured 138 s/chunk, run 3+). Levels is pointwise; noise creators
                // are pure functions of world position, exactly like the already-admitted creators above.
                if (type == typeof(ContinentalShapeMaskNode) || type == typeof(HybridMultifractalNode) ||
                    type == typeof(TectonicPlateSeedNode) || type == typeof(RidgedMultifractalNode) ||
                    type == typeof(VoronoiNode) || type == typeof(SimplexNoiseNode) || type == typeof(PerlinNoiseNode) || type == typeof(RidgedNoiseNode))
                    return shareable[node.id] = true;

                int inputs;
                if (type == typeof(BlendNode)) inputs = 3;
                else if (type == typeof(DropletErosionNode) || type == typeof(ThermalErosionNode) ||
                         type == typeof(GlacialCarveNode) || type == typeof(CoastalErosionNode) ||
                         type == typeof(CoastalShelfShaperNode) || type == typeof(InvertNode) || type == typeof(BlurNode) ||
                         type == typeof(LevelsNode) || type == typeof(ClampNode) ||
                         type == typeof(WorldEdgeFalloffNode)) inputs = 1;
                else if (type == typeof(SlopeSelectorNode)) inputs = 1;
                else return shareable[node.id] = false;

                shareable[node.id] = false; // Guard against invalid cycles while checking the branch.
                for (int i = 0; i < inputs; i++)
                {
                    Connection edge = graph.GetInputConnection(node.id, i);
                    if (string.IsNullOrEmpty(edge.sourceNodeId)) continue;
                    Generator upstream = graph.GetNodeById(edge.sourceNodeId);
                    if (upstream == null || edge.sourcePortIndex != 0 || !IsPureTerrainBranch(graph, upstream))
                        return false;
                }
                return shareable[node.id] = true;
            }

            public void Dispose()
            {
                PublishMargins(); // Only a finished chunk informs the next ones.
                foreach (var entry in entries.Values) budget.ForgetTransient(entry);
                entries.Clear();
                windows.Clear();
            }
        }

        /// <summary>
        /// Copies the centre of a field produced on an <see cref="Expand"/>ed tile
        /// back out at the original chunk's rect, discarding the ghost ring.
        /// </summary>
        public static Matrix Crop(Matrix padded, TileData tile, int margin)
        {
            Matrix result = tile.CreateMatrix();
            if (padded == null) return result;

            int outX = result.rect.size.x;
            int outZ = result.rect.size.z;
            int padX = padded.rect.size.x;

            for (int z = 0; z < outZ; z++)
            {
                int outRow = z * outX;
                int padRow = (z + margin) * padX + margin;

                for (int x = 0; x < outX; x++)
                    result.arr[outRow + x] = padded.arr[padRow + x];
            }

            // UC-T03-02: the reference must use the same halo crop, not the parent lattice.
            if (padded.trenchReference != null)
                result.trenchReference = Crop(padded.trenchReference, tile, margin);
            return result;
        }
    }
}
