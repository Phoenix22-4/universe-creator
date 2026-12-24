// UC-T03-09: accepted ground is frozen once per cell; profiles read it without a second terrain solve.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>Result of a world-scoped accepted-channel query; failure never supplies another world's profile.</summary>
    public enum RiverChannelValidity
    {
        /// <summary>A reconciled profile is available; SignedBankDistanceMetres determines containment.</summary>
        Valid,
        /// <summary>The query contains a null world, nonfinite coordinate or invalid radius.</summary>
        InvalidInput,
        /// <summary>This world has no accepted channel owners.</summary>
        NoCommittedWorld,
        /// <summary>No accepted cell covers the query point.</summary>
        OutsideCoverage,
        /// <summary>The covering cell has no channel within the bounded search.</summary>
        NoChannel,
        /// <summary>Accepted centre or bank ground is unavailable, including a terrain hole or uncommitted adjacent cell.</summary>
        MissingGround,
        /// <summary>The final terrain no longer contains the candidate excavation or positive bank relief.</summary>
        NoTrench,
        /// <summary>A captured lake source surface is below the final bed or above a sampled bank; no uphill fill is invented.</summary>
        OutletLevelMismatch
    }

    /// <summary>Immutable cross-section of accepted ground. All positions, heights, widths and distances use world metres;
    /// surface is a conservative 75%-full terrain-derived candidate, not a spawned water mesh or hydraulic certification.</summary>
    public readonly struct RiverChannelSample
    {
        /// <summary>World/run that committed the sampled terrain.</summary>
        public readonly GenerationRunId Run;
        /// <summary>Unique accepted ground commit; changes after seam or authored re-cut updates within the same generation run.</summary>
        public readonly Guid GroundVersion;
        /// <summary>Producer's stable directed reach identity.</summary>
        public readonly string ReachId;
        /// <summary>Accepted bed centre, and bank positions at the nominal candidate half-width.</summary>
        public readonly Vector3 Bed, LeftBank, RightBank;
        /// <summary>Unit downstream XZ tangent of the candidate station segment.</summary>
        public readonly Vector2 DirectionXZ;
        /// <summary>Nominal candidate channel half-width in metres; final bank relief is measured separately.</summary>
        public readonly float HalfWidthMetres;
        /// <summary>Terrain-derived water level, bounded below both sampled bank heights.</summary>
        public readonly float WaterSurfaceY;
        /// <summary>Signed distance to the nominal bank in metres; nonpositive means inside coverage.</summary>
        public readonly float SignedBankDistanceMetres;
        /// <summary>Available water depth above the accepted bed in metres.</summary>
        public float DepthMetres => Mathf.Max(0, WaterSurfaceY - Bed.y);
        internal RiverChannelSample(GenerationRunId run, Guid groundVersion, string reach, Vector3 bed, Vector3 left, Vector3 right,
            Vector2 direction, float width, float surface, float distance)
        { Run = run; GroundVersion = groundVersion; ReachId = reach; Bed = bed; LeftBank = left; RightBank = right; DirectionXZ = direction;
          HalfWidthMetres = width; WaterSurfaceY = surface; SignedBankDistanceMetres = distance; }
    }

    /// <summary>Versioned runtime-only river profiles over a frozen final chunk heightmap. Graph candidate arrays and topology
    /// remain borrowed immutable data; the commit owns this ground copy and its budget pin until replacement or unload.</summary>
    public sealed class RiverChannelSnapshot
    {
        /// <summary>Snapshot schema version.</summary>
        public const int SchemaVersion = 1;
        /// <summary>Accepted world/run identity; runtime-only and rebuilt after reload.</summary>
        public GenerationRunId Run { get; }
        /// <summary>Unique accepted native-ground commit, including edits within the same generation run.</summary>
        public Guid GroundVersion { get; } = Guid.NewGuid(); // UC-T03-10: a re-cut cannot masquerade as its earlier terrain.
        /// <summary>Accepted cell publication owner.</summary>
        public string OwnerId { get; }
        /// <summary>Exact final-ground XZ bounds in world metres, including edge samples.</summary>
        public Rect Bounds { get; }
        /// <summary>Candidate directed topologies captured by this cell; final sections come from committed ground.</summary>
        public IReadOnlyList<RiverOutletTopology> Topologies { get; }
        private readonly float[,] heights;
        private readonly float baseY, heightScale;
        private readonly bool[,] surface; // UC-T03-10: true = native surface, false = hole; the commit transfers ownership.
        private readonly float[,] trenchRelief; // UC-T03-10: normalized surviving cut; guards can raise both reference and bed.
        private readonly Matrix biomeClassification; // UC-T07-03: private accepted label copy; never interpolate its numeric enum encoding.
        internal readonly ChannelGraphPublication[] Channels;
#if UNITY_EDITOR
        private readonly bool archiveGround;
        private readonly PackedGrid packedHeights, packedRelief, packedBiomes;
        private readonly byte[] packedSurface;
        private readonly int surfaceRows, surfaceColumns;
        private readonly CoordRect biomeRect;
        private readonly Vector3 biomeOrigin;
        private readonly Vector2 biomeSpacing;
#endif

        internal RiverChannelSnapshot(GenerationRunId run, string owner, Rect bounds, ChannelGraphPublication[] channels,
            float[,] finalHeights, float originY, float scale, bool[,] finalSurface = null, float[,] survivingRelief = null, Matrix biomes = null)
        {
            if (!run.IsAssigned || string.IsNullOrEmpty(owner) || channels == null ||
                !Finite(bounds.x) || !Finite(bounds.y) || !Finite(bounds.width) || !Finite(bounds.height) || bounds.width <= 0 || bounds.height <= 0 ||
                !Finite(originY) || !Finite(scale) || scale <= 0 ||
                (finalHeights != null && (finalHeights.GetLength(0) < 2 || finalHeights.GetLength(1) < 2)))
                throw new ArgumentException("Invalid accepted river ground geometry.");
            if ((finalSurface != null && (finalSurface.GetLength(0) == 0 || finalSurface.GetLength(1) == 0)) ||
                (survivingRelief != null && (finalHeights == null || survivingRelief.GetLength(0) != finalHeights.GetLength(0) ||
                survivingRelief.GetLength(1) != finalHeights.GetLength(1)))) throw new ArgumentException("Invalid accepted relief/surface dimensions."); // UC-T03-10.
            Run = run; OwnerId = owner; Bounds = bounds; Channels = channels; baseY = originY; heightScale = scale;
            // UC-T03-09: clone only after final shaping and native upload; a cached graph must never alias native ground.
            heights = finalHeights == null ? null : (float[,])finalHeights.Clone();
            surface = finalSurface;
            trenchRelief = survivingRelief == null ? null : (float[,])survivingRelief.Clone();
            biomeClassification = biomes == null ? null : new Matrix(biomes); // UC-T07-03: final consumers cannot mutate or outlive the source tile's label storage.
            if (heights != null) foreach (float value in heights)
                if (!Finite(value)) throw new ArgumentException("Accepted river ground must be finite.");
            var topology = new List<RiverOutletTopology>();
            foreach (var channel in channels) if (channel.Outlets != null) topology.Add(channel.Outlets);
            Topologies = topology.AsReadOnly();
        }

        // UC repair 30: refreshing a cell copies its fields, while its immutable channels keep independent shared pins.
        internal ProductMemoryBudget.Lease ReserveGroundMemory(UniverseCreatorObject world, float[,] finalHeights)
        {
            return GraphPublicationCommit.PrepareGround(world, Channels, finalHeights.LongLength, trenchRelief, biomeClassification);
        }

        internal RiverChannelSnapshot WithGround(float[,] finalHeights, bool[,] finalSurface)
        {
#if UNITY_EDITOR
            if (archiveGround) return new RiverChannelSnapshot(this, finalHeights, finalSurface);
#endif
            return new RiverChannelSnapshot(Run, OwnerId, Bounds, Channels, finalHeights, baseY, heightScale, finalSurface, trenchRelief,
                biomeClassification); // UC-T07-03: native ground edits preserve the accepted categorical provenance.
        }

#if UNITY_EDITOR
        internal bool IsArchiveGround => archiveGround;

        // Three block tables may exist while the dense source is still pinned.
        internal long ArchivePackingHeadroom => 256 + ((heights?.LongLength ?? 0) + (trenchRelief?.LongLength ?? 0) +
            (biomeClassification?.arr.LongLength ?? 0) + 3 * 63) / 64 * 12;

        // Task 37: disk retirement releases dense query grids without quantizing valid ground
        // or adding disk I/O to synchronous river, biome, and ecology queries.
        internal RiverChannelSnapshot CompactArchiveGround() => new RiverChannelSnapshot(this, null);

        internal RiverChannelSnapshot WithArchivedHeights(float[,] finalHeights) => new RiverChannelSnapshot(this, finalHeights);

        internal long ArchiveGridBytes => (packedHeights?.Bytes ?? (heights?.LongLength ?? 0) * sizeof(float)) +
            (packedRelief?.Bytes ?? (trenchRelief?.LongLength ?? 0) * sizeof(float)) +
            (packedBiomes?.Bytes ?? ProductMemoryFootprint.Estimate(biomeClassification)) +
            (packedSurface?.LongLength ?? surface?.LongLength ?? 0);

        private RiverChannelSnapshot(RiverChannelSnapshot prior, float[,] replacement, bool[,] replacementSurface = null)
        {
            archiveGround = true;
            Run = prior.Run; OwnerId = prior.OwnerId; Bounds = prior.Bounds; Channels = prior.Channels; Topologies = prior.Topologies;
            GroundVersion = replacement == null ? prior.GroundVersion : Guid.NewGuid();
            baseY = prior.baseY; heightScale = prior.heightScale;
            float[,] heightSource = replacement ?? prior.heights;
            packedHeights = (replacement == null ? prior.packedHeights : null) ?? PackedGrid.TryPack(heightSource);
            if (packedHeights == null) heights = replacement == null ? heightSource : (float[,])replacement.Clone();
            packedRelief = prior.packedRelief ?? PackedGrid.TryPack(prior.trenchRelief);
            trenchRelief = packedRelief == null ? prior.trenchRelief : null;
            var labels = prior.biomeClassification;
            packedBiomes = prior.packedBiomes ?? PackedGrid.TryPack(labels?.arr);
            biomeClassification = packedBiomes == null ? labels : null;
            biomeRect = labels != null ? labels.rect : prior.biomeRect;
            biomeOrigin = labels != null ? labels.worldPos : prior.biomeOrigin;
            biomeSpacing = labels != null ? labels.PixelSize : prior.biomeSpacing;

            var source = replacementSurface ?? prior.surface;
            surfaceRows = source?.GetLength(0) ?? prior.surfaceRows;
            surfaceColumns = source?.GetLength(1) ?? prior.surfaceColumns;
            packedSurface = prior.packedSurface;
            if (source != null)
            {
                packedSurface = new byte[(source.Length + 7) / 8];
                for (int row = 0; row < surfaceRows; row++)
                for (int column = 0; column < surfaceColumns; column++)
                {
                    int index = row * surfaceColumns + column;
                    if (source[row, column]) packedSurface[index >> 3] |= (byte)(1 << (index & 7));
                }
            }
        }

        // Dense blocks store an IEEE-754 reference and the changing sample bits.
        // Sparse blocks skip positive zeros and preserve the exact bits of every other value.
        // Four-point interpolation reads individual values in constant time without scratch.
        private sealed class PackedGrid
        {
            private const int BlockSize = 64;
            private struct Block { internal uint Reference; internal int Offset; internal byte Bits, Shift; internal bool Sparse; }
            private readonly Block[] blocks;
            private readonly byte[] data;
            internal readonly int Rows, Columns;
            internal long Bytes => blocks.LongLength * 12 + data.LongLength + 128;

            private PackedGrid(Block[] blocks, byte[] data, int rows, int columns)
            { this.blocks = blocks; this.data = data; Rows = rows; Columns = columns; }

            internal static PackedGrid TryPack(float[,] source)
            {
                if (source == null) return null;
                int columns = source.GetLength(1);
                return TryPack(source.GetLength(0), columns, index => source[index / columns, index % columns]);
            }

            internal static PackedGrid TryPack(float[] source) => source == null ? null : TryPack(1, source.Length, index => source[index]);

            private static PackedGrid TryPack(int rows, int columns, Func<int, float> read)
            {
                int count = checked(rows * columns), offset = 0;
                var descriptors = new Block[(count + BlockSize - 1) / BlockSize];
                for (int block = 0, start = 0; start < count; block++, start += BlockSize)
                {
                    uint reference = BitsOf(read(start)), changed = 0;
                    int end = Math.Min(count, start + BlockSize);
                    int nonzero = 0;
                    for (int i = start; i < end; i++)
                    {
                        uint value = BitsOf(read(i));
                        changed |= reference ^ value;
                        if (value != 0) nonzero++;
                    }
                    byte shift = 0, bits = 0;
                    if (changed != 0)
                    {
                        while ((changed & 1) == 0) { shift++; changed >>= 1; }
                        for (; changed != 0; changed >>= 1) bits++;
                    }
                    int denseBits = (end - start) * bits;
                    int sparseStart = (offset + 7) & ~7;
                    int sparseBits = 64 + nonzero * 32;
                    if (sparseStart - offset + sparseBits < denseBits)
                    {
                        descriptors[block] = new Block { Offset = sparseStart, Sparse = true };
                        offset = checked(sparseStart + sparseBits);
                    }
                    else
                    {
                        descriptors[block] = new Block { Reference = reference, Offset = offset, Shift = shift, Bits = bits };
                        offset = checked(offset + denseBits);
                    }
                }
                int bytes = (offset + 7) / 8 + 4; // A final unaligned 32-bit read can span five bytes.
                if (bytes + descriptors.LongLength * 12 + 128 >= count * (long)sizeof(float)) return null;
                var packed = new byte[bytes];
                for (int block = 0, start = 0; start < count; block++, start += BlockSize)
                {
                    var rule = descriptors[block];
                    int end = Math.Min(count, start + BlockSize);
                    if (rule.Sparse)
                    {
                        int header = rule.Offset >> 3, destination = header + sizeof(ulong);
                        ulong mask = 0;
                        for (int i = start; i < end; i++)
                        {
                            uint value = BitsOf(read(i));
                            if (value == 0) continue;
                            mask |= 1UL << (i - start);
                            BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(destination), value);
                            destination += sizeof(uint);
                        }
                        BinaryPrimitives.WriteUInt64LittleEndian(packed.AsSpan(header), mask);
                        continue;
                    }
                    if (rule.Bits == 0) continue;
                    for (int i = start; i < end; i++)
                    {
                        int bit = rule.Offset + (i - start) * rule.Bits;
                        ulong value = (ulong)((rule.Reference ^ BitsOf(read(i))) >> rule.Shift) << (bit & 7);
                        for (int position = bit >> 3; value != 0; position++, value >>= 8) packed[position] |= (byte)value;
                    }
                }
                return new PackedGrid(descriptors, packed, rows, columns);
            }

            internal float At(int row, int column)
            {
                int index = row * Columns + column;
                var rule = blocks[index / BlockSize];
                if (rule.Sparse)
                {
                    int header = rule.Offset >> 3;
                    ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(header));
                    ulong sample = 1UL << (index % BlockSize);
                    if ((mask & sample) == 0) return 0f;
                    int position = header + sizeof(ulong) + sizeof(uint) * CountBits(mask & (sample - 1));
                    return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position)));
                }
                uint value = rule.Reference;
                if (rule.Bits != 0)
                {
                    int bit = rule.Offset + (index % BlockSize) * rule.Bits, position = bit >> 3;
                    ulong packed = data[position] | ((ulong)data[position + 1] << 8) | ((ulong)data[position + 2] << 16) |
                        ((ulong)data[position + 3] << 24) | ((ulong)data[position + 4] << 32);
                    value ^= (uint)((packed >> (bit & 7)) & ((1UL << rule.Bits) - 1)) << rule.Shift;
                }
                return BitConverter.Int32BitsToSingle(unchecked((int)value));
            }

            private static uint BitsOf(float value) => unchecked((uint)BitConverter.SingleToInt32Bits(value));

            // Sum the bit counts of eight bytes without looping over the preceding samples.
            private static int CountBits(ulong value)
            {
                value -= (value >> 1) & 0x5555555555555555UL;
                value = (value & 0x3333333333333333UL) + ((value >> 2) & 0x3333333333333333UL);
                value = (value + (value >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
                return (int)(unchecked(value * 0x0101010101010101UL) >> 56);
            }
        }
#endif

        internal bool TryBiomeMembership(float x, float z, int biome, out float weight)
        {
            weight = 0;
            if (!Covers(x, z)) return false;
#if UNITY_EDITOR
            if (packedBiomes != null)
            {
                float px = biomeSpacing.x > 1e-9f ? (x - biomeOrigin.x) / biomeSpacing.x : 0;
                float pz = biomeSpacing.y > 1e-9f ? (z - biomeOrigin.z) / biomeSpacing.y : 0;
                // Keep Matrix.WorldToPixel's offset and rounding order, including nonzero lattice origins.
                px = Mathf.Clamp(px + biomeRect.offset.x, biomeRect.offset.x, biomeRect.offset.x + biomeRect.size.x - 1);
                pz = Mathf.Clamp(pz + biomeRect.offset.z, biomeRect.offset.z, biomeRect.offset.z + biomeRect.size.z - 1);
                int ix = Mathf.FloorToInt(px), iz = Mathf.FloorToInt(pz);
                int column = ix - biomeRect.offset.x, row = iz - biomeRect.offset.z;
                if (biome < 0 || biome >= Ecology.WhittakerBiome.Count) throw new ArgumentOutOfRangeException("category");
                float At(int r, int c) => BiomeMembershipSampling.IsCategory(r < biomeRect.size.z && c < biomeRect.size.x
                    ? packedBiomes.At(0, r * biomeRect.size.x + c) : 0f, biome);
                weight = Mathf.Lerp(Mathf.Lerp(At(row, column), At(row, column + 1), px - ix),
                    Mathf.Lerp(At(row + 1, column), At(row + 1, column + 1), px - ix), pz - iz);
                return true;
            }
#endif
            if (biomeClassification == null) return false;
            weight = BiomeMembershipSampling.SampleWorld(biomeClassification, x, z, biome); return true;
        }

        internal bool Covers(float x, float z) => x >= Bounds.xMin && x <= Bounds.xMax && z >= Bounds.yMin && z <= Bounds.yMax;
        private int HeightRows =>
#if UNITY_EDITOR
            packedHeights?.Rows ??
#endif
            heights?.GetLength(0) ?? 0;
        private int HeightColumns =>
#if UNITY_EDITOR
            packedHeights?.Columns ??
#endif
            heights?.GetLength(1) ?? 0;

        internal bool TryGround(float x, float z, out float y)
        {
            y = 0;
            int rows = HeightRows, columns = HeightColumns;
            if (rows < 2 || !Covers(x, z)) return false;
            float u = (x - Bounds.xMin) / Bounds.width, v = (z - Bounds.yMin) / Bounds.height;
#if UNITY_EDITOR
            if (packedSurface != null)
            {
                int index = Mathf.Min(surfaceRows - 1, Mathf.FloorToInt(v * surfaceRows)) * surfaceColumns +
                    Mathf.Min(surfaceColumns - 1, Mathf.FloorToInt(u * surfaceColumns));
                if ((packedSurface[index >> 3] & (1 << (index & 7))) == 0) return false;
            }
#endif
            if (surface != null)
            {
                int sx = Mathf.Min(surface.GetLength(1) - 1, Mathf.FloorToInt(u * surface.GetLength(1)));
                int sz = Mathf.Min(surface.GetLength(0) - 1, Mathf.FloorToInt(v * surface.GetLength(0)));
                if (!surface[sz, sx]) return false; // UC-T03-10: a removed native quad cannot be sampled as valid ground.
            }
            y = baseY + Interpolate(heights, rows, columns, u, v
#if UNITY_EDITOR
                , packedHeights
#endif
                ) * heightScale;
            return Finite(y);
        }

        internal bool TryRelief(float x, float z, out float metres)
        {
            metres = 0;
            int rows =
#if UNITY_EDITOR
                packedRelief?.Rows ??
#endif
                trenchRelief?.GetLength(0) ?? 0;
            if (rows < 2 || !Covers(x, z)) return false;
            int columns =
#if UNITY_EDITOR
                packedRelief?.Columns ??
#endif
                trenchRelief.GetLength(1);
            metres = Interpolate(trenchRelief, rows, columns, (x - Bounds.xMin) / Bounds.width, (z - Bounds.yMin) / Bounds.height
#if UNITY_EDITOR
                , packedRelief
#endif
                ) * heightScale;
            return true;
        }

        private static float Interpolate(float[,] grid, int rows, int columns, float u, float v
#if UNITY_EDITOR
            , PackedGrid packed
#endif
            )
        {
            float fx = u * (columns - 1), fz = v * (rows - 1);
            int ix = Mathf.Min(Mathf.FloorToInt(fx), columns - 2), iz = Mathf.Min(Mathf.FloorToInt(fz), rows - 2);
            float At(int row, int column) =>
#if UNITY_EDITOR
                packed != null ? packed.At(row, column) :
#endif
                grid[row, column];
            return Mathf.Lerp(Mathf.Lerp(At(iz, ix), At(iz, ix + 1), fx - ix),
                Mathf.Lerp(At(iz + 1, ix), At(iz + 1, ix + 1), fx - ix), fz - iz);
        }

        // UC-T05-06: physical normals use accepted native spacing, with one-sided derivatives at borders and holes.
        internal Vector3 GroundNormal(float x, float z)
        {
            if (!TryGround(x, z, out float centre)) return Vector3.up;
            float dx = Bounds.width / (HeightColumns - 1), dz = Bounds.height / (HeightRows - 1);
            float leftX = Mathf.Max(Bounds.xMin, x - dx), rightX = Mathf.Min(Bounds.xMax, x + dx);
            float downZ = Mathf.Max(Bounds.yMin, z - dz), upZ = Mathf.Min(Bounds.yMax, z + dz);
            if (!TryGround(leftX, z, out float left)) { leftX = x; left = centre; }
            if (!TryGround(rightX, z, out float right)) { rightX = x; right = centre; }
            if (!TryGround(x, downZ, out float down)) { downZ = z; down = centre; }
            if (!TryGround(x, upZ, out float up)) { upZ = z; up = centre; }
            float slopeX = rightX > leftX ? (right - left) / (rightX - leftX) : 0;
            float slopeZ = upZ > downZ ? (up - down) / (upZ - downZ) : 0;
            return new Vector3(-slopeX, 1, -slopeZ).normalized;
        }

        // UC-T03-09: one bounded 13x13 station search per publication, with segment projection instead of a global nearest channel.
        internal bool FindProfile(float x, float z, float radius, out Candidate best)
        {
            best = default; double bestDistance = double.PositiveInfinity;
            foreach (var channel in Channels)
            {
                int cx = Mathf.RoundToInt((x - channel.OriginX) / channel.CellX), cz = Mathf.RoundToInt((z - channel.OriginZ) / channel.CellZ);
                for (int dz = -6; dz <= 6; dz++) for (int dx = -6; dx <= 6; dx++)
                {
                    int ix = cx + dx, iz = cz + dz;
                    if (ix < 0 || ix >= channel.ResolutionX || iz < 0 || iz >= channel.ResolutionZ) continue;
                    int c = iz * channel.ResolutionX + ix;
                    if (channel.HalfWidth[c] <= 0 || channel.Depth[c] <= 0 || channel.ReferenceGround == null) continue;
                    int next = channel.Downstream == null ? -1 : channel.Downstream[c];
                    if (next < 0 || next >= channel.HalfWidth.Length || channel.HalfWidth[next] <= 0) next = c;
                    Vector2 a = new Vector2(channel.OriginX + ix * channel.CellX, channel.OriginZ + iz * channel.CellZ);
                    Vector2 b = new Vector2(channel.OriginX + next % channel.ResolutionX * channel.CellX,
                        channel.OriginZ + next / channel.ResolutionX * channel.CellZ);
                    Vector2 delta = b - a, point = new Vector2(x, z);
                    float t = delta.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector2.Dot(point - a, delta) / delta.sqrMagnitude) : 0;
                    Vector2 centre = a + delta * t;
                    float distance = Vector2.Distance(point, centre), width = Mathf.Lerp(channel.HalfWidth[c], channel.HalfWidth[next], t);
                    double bankDistance = Math.Max(0, (double)distance - width);
                    if (bankDistance > radius || distance >= bestDistance) continue;
                    float reference = channel.ReferenceOriginY + Mathf.Lerp(channel.ReferenceGround[c], channel.ReferenceGround[next], t) * channel.ReferenceHeight;
                    if (!Finite(reference)) continue;
                    bestDistance = distance;
                    best = new Candidate { Centre = centre, Direction = delta.sqrMagnitude > 1e-6f ? delta.normalized : Vector2.up,
                        Width = width, Depth = Mathf.Lerp(channel.Depth[c], channel.Depth[next], t), ReferenceY = reference,
                        FixedSurface = channel.FixedSurface != null && t <= 1e-5f ? channel.FixedSurface[c] : float.NaN,
                        SignedDistance = distance - width, Reach = channel.ReachIds == null ? channel.Key + ":" + c : channel.ReachIds[c] };
                }
            }
            return bestDistance < double.PositiveInfinity;
        }

        internal struct Candidate
        {
            internal Vector2 Centre, Direction;
            internal float Width, Depth, ReferenceY, SignedDistance, FixedSurface;
            internal string Reach;
        }
        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
