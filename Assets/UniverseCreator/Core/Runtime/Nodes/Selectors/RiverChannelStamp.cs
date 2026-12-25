using System;

namespace UniverseCreator.Nodes.Selectors
{
    /// <summary>
    /// Draws the river network onto a chunk as continuous flat-bottomed (trapezoid) channels.
    /// Every value depends only on world position and the shared whole-world network, so two
    /// chunks get the same answer on their common border.
    /// </summary>
    internal static class RiverChannelStamp
    {
        /// <summary>Share of the top half-width that is flat bed. The rest is sloped bank.</summary>
        private const float BedShare = 0.65f;

        /// <param name="cut">Channel depth per solve cell (normalised height).</param>
        /// <param name="halfW">Half width per solve cell in metres; above 0 only on river cells.</param>
        /// <param name="downstream">Next solve cell, or -1.</param>
        /// <param name="ground">Solve-grid ground (normalised height).</param>
        /// <param name="chunk">Chunk ground before carving; not modified.</param>
        /// <param name="depthOut">Receives the depth to subtract at each chunk sample.</param>
        /// <param name="maskOut">Receives 1 on the bed, falling to 0 at the top of the bank.</param>
        internal static void Stamp(float[] cut, float[] halfW, int[] downstream, float[] ground,
            int resX, float originX, float originZ, float mppX, float mppZ,
            float[] chunk, int sizeX, int sizeZ, float chunkX, float chunkZ, float pxX, float pxZ,
            float minHalfWidth, float ruggedness, float seed, float[] depthOut, float[] maskOut,
            Func<bool> stopRequested)
        {
            int count = cut.Length;

            // The largest river flowing into each cell, used to round off the grid's zig-zag.
            var upstream = new int[count];
            for (int c = 0; c < count; c++) upstream[c] = -1;
            for (int c = 0; c < count; c++)
            {
                int n = downstream[c];
                if (n < 0 || n >= count || cut[c] <= 0f || halfW[c] <= 0f) continue;
                if (upstream[n] < 0 || halfW[c] > halfW[upstream[n]]) upstream[n] = c;
            }

            for (int c = 0; c < count; c++)
            {
                if ((c & 8191) == 0 && stopRequested != null && stopRequested()) return;
                if (cut[c] <= 0f || halfW[c] <= 0f) continue;

                int n = downstream[c];
                if (n < 0 || n >= count) n = c;
                bool nextIsRiver = cut[n] > 0f && halfW[n] > 0f;

                float ax, az, bx, bz;
                Station(c, upstream, downstream, resX, originX, originZ, mppX, mppZ, out ax, out az);
                Station(n, upstream, downstream, resX, originX, originZ, mppX, mppZ, out bx, out bz);

                float depthA = cut[c], depthB = nextIsRiver ? cut[n] : cut[c];
                float widthA = Math.Max(halfW[c], minHalfWidth);
                float widthB = nextIsRiver ? Math.Max(halfW[n], minHalfWidth) : widthA;
                float reach = Math.Max(widthA, widthB) * 1.2f;

                int x0 = Math.Max(0, (int)Math.Floor((Math.Min(ax, bx) - reach - chunkX) / pxX));
                int x1 = Math.Min(sizeX - 1, (int)Math.Ceiling((Math.Max(ax, bx) + reach - chunkX) / pxX));
                int z0 = Math.Max(0, (int)Math.Floor((Math.Min(az, bz) - reach - chunkZ) / pxZ));
                int z1 = Math.Min(sizeZ - 1, (int)Math.Ceiling((Math.Max(az, bz) + reach - chunkZ) / pxZ));

                float sx = bx - ax, sz = bz - az;
                float lengthSq = sx * sx + sz * sz;

                for (int z = z0; z <= z1; z++)
                {
                    float wz = chunkZ + z * pxZ;
                    for (int x = x0; x <= x1; x++)
                    {
                        float wx = chunkX + x * pxX;
                        float t = lengthSq > 1e-6f ? ((wx - ax) * sx + (wz - az) * sz) / lengthSq : 0f;
                        t = t < 0f ? 0f : t > 1f ? 1f : t;
                        float dx = wx - (ax + sx * t), dz = wz - (az + sz * t);
                        float distance = (float)Math.Sqrt(dx * dx + dz * dz);

                        // Rugged banks: the width wanders, but by world position only.
                        float top = (widthA + (widthB - widthA) * t) *
                                    (1f + ruggedness * 0.2f * Noise(wx * 0.06f + seed, wz * 0.06f - seed));
                        if (distance >= top) continue;

                        float bed = top * BedShare;
                        float profile = 1f;
                        if (distance > bed)
                        {
                            float s = (top - distance) / (top - bed);
                            profile = s * s * (3f - 2f * s);
                        }

                        // Aim for one bed level along the river instead of copying every bump.
                        float depth = depthA + (depthB - depthA) * t;
                        float groundNext = nextIsRiver ? ground[n] : ground[c];
                        float level = ground[c] + (groundNext - ground[c]) * t - depth;
                        int i = z * sizeX + x;
                        float wanted = chunk[i] - level;
                        wanted = Math.Max(depth * 0.6f, Math.Min(depth * 1.6f, wanted));
                        // Gentle pools and riffles, at most 8 percent of the depth.
                        wanted *= 1f + ruggedness * 0.08f * Noise(wx * 0.02f - seed, wz * 0.02f + seed);

                        float carved = wanted * profile;
                        if (carved > depthOut[i]) depthOut[i] = carved;
                        if (profile > maskOut[i]) maskOut[i] = profile;
                    }
                }
            }
        }

        private static void Station(int c, int[] upstream, int[] downstream, int resX,
            float originX, float originZ, float mppX, float mppZ, out float x, out float z)
        {
            float cx = c % resX, cz = c / resX;
            int u = upstream[c], d = downstream[c];
            if (u >= 0 && d >= 0 && d < upstream.Length)
            {
                cx = 0.25f * (u % resX) + 0.5f * cx + 0.25f * (d % resX);
                cz = 0.25f * (u / resX) + 0.5f * cz + 0.25f * (d / resX);
            }
            x = originX + cx * mppX;
            z = originZ + cz * mppZ;
        }

        // Smooth value noise in -1..1.
        private static float Noise(float x, float z)
        {
            int ix = (int)Math.Floor(x), iz = (int)Math.Floor(z);
            float tx = x - ix, tz = z - iz;
            tx = tx * tx * (3f - 2f * tx);
            tz = tz * tz * (3f - 2f * tz);
            float a = Hash(ix, iz), b = Hash(ix + 1, iz), c = Hash(ix, iz + 1), d = Hash(ix + 1, iz + 1);
            float low = a + (b - a) * tx, high = c + (d - c) * tx;
            return low + (high - low) * tz;
        }

        private static float Hash(int x, int z)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)z * 668265263u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xffffff) / 8388607.5f - 1f;
            }
        }
    }
}
