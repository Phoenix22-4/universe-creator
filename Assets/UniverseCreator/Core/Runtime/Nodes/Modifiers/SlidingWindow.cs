using System;

namespace UniverseCreator.Nodes.Modifiers
{
    /// <summary>Window minimum, maximum and mean whose cost does not grow with the window size.</summary>
    internal static class SlidingWindow
    {
        /// <summary>
        /// Lowest (or highest) value within radius of every sample of one line. Lines are read and
        /// written with a stride, so the same code serves rows and columns. queue needs length entries.
        /// </summary>
        internal static void Extreme(float[] source, float[] target, int start, int stride, int length,
            int radius, bool highest, int[] queue)
        {
            int head = 0, tail = 0, next = 0;
            for (int i = 0; i < length; i++)
            {
                int last = Math.Min(length - 1, i + radius);
                for (; next <= last; next++)
                {
                    float value = source[start + next * stride];
                    while (tail > head && (highest
                               ? source[start + queue[tail - 1] * stride] <= value
                               : source[start + queue[tail - 1] * stride] >= value))
                        tail--;
                    queue[tail++] = next;
                }
                while (queue[head] < i - radius) head++;
                target[start + i * stride] = source[start + queue[head] * stride];
            }
        }

        /// <summary>Mean within radius of every sample of one line. source and target must differ.</summary>
        internal static void Mean(float[] source, float[] target, int start, int stride, int length, int radius)
        {
            double sum = 0;
            int low = 0, high = -1;
            for (int i = 0; i < length; i++)
            {
                for (int to = Math.Min(length - 1, i + radius); high < to;) sum += source[start + ++high * stride];
                for (int from = Math.Max(0, i - radius); low < from;) sum -= source[start + low++ * stride];
                target[start + i * stride] = (float)(sum / (high - low + 1));
            }
        }
    }
}
