using System;

namespace UniverseCreator.Nodes
{
    /// <summary>
    /// Fades a modifier's change to nothing on the chunk grid lines. Two chunks erode separately,
    /// but both return the same un-eroded ground on their shared border, so no step can form.
    /// </summary>
    internal static class ChunkBorderFade
    {
        /// <param name="changed">Modified square field; faded in place.</param>
        /// <param name="before">The same field before modification.</param>
        /// <param name="size">Samples per side, margins included.</param>
        /// <param name="margin">Extra samples on each side of the chunk.</param>
        /// <param name="fadeSamples">Distance from a border over which the change returns to full strength.</param>
        internal static void Apply(float[] changed, float[] before, int size, int margin, int fadeSamples)
        {
            int period = size - 1 - 2 * margin; // Sample steps from one chunk border to the next.
            if (period <= 1 || fadeSamples <= 0) return;

            var weight = new float[size];
            for (int i = 0; i < size; i++)
            {
                int inside = ((i - margin) % period + period) % period;
                int distance = Math.Min(inside, period - inside);
                float t = Math.Min(1f, distance / (float)fadeSamples);
                weight[i] = t * t * (3f - 2f * t);
            }

            for (int z = 0; z < size; z++)
                for (int x = 0; x < size; x++)
                {
                    int i = z * size + x;
                    float w = weight[x] * weight[z];
                    if (w < 1f) changed[i] = before[i] + (changed[i] - before[i]) * w;
                }
        }
    }
}
