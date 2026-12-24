#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using UnityEngine;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private static void TestNativeThermal(string source, string copyDirectory, Action<string> record)
        {
            using var session = new ThermalErosionNative.Session();
            if (!session.Open(source, copyDirectory)) throw new InvalidOperationException(session.Failure);

            const float straight = 0.012f, diagonal = 0.017f, amount = 0.58f;
            int[] offX = { -1, 0, 1, -1, 1, -1, 0, 1 };
            int[] offZ = { -1, -1, -1, 0, 0, 1, 1, 1 };
            bool[] diagonals = { true, false, true, false, false, true, false, true };
            var excess = new float[8];
            foreach (var fixture in new[] { (17, 17, "flat"), (33, 19, "step"), (513, 513, "relief") })
            {
                var (width, height, name) = fixture;
                var input = new float[width * height];
                for (int z = 0; z < height; z++)
                for (int x = 0; x < width; x++)
                {
                    float n = ((x * 419 + z * 1361 + x * z * 13) & 1023) / 1023f;
                    input[z * width + x] = name == "flat" ? 0.4f : name == "step" ? (x < width / 2 ? 0.8f : 0.2f)
                        : 0.4f + 0.19f * Mathf.Sin(x * 0.029f) * Mathf.Cos(z * 0.031f) + n * 0.065f;
                }

                var managed = (float[])input.Clone();
                var native = (float[])input.Clone();
                var managedDelta = new float[input.Length];
                var nativeDelta = new float[input.Length];
                var deltaDifference = new ThermalDifferences();
                var heightDifference = new ThermalDifferences();
                var managedTimes = new double[8];
                var nativeTimes = new double[8];
                var timer = new Stopwatch();
                for (int pass = 0; pass <= managedTimes.Length; pass++)
                {
                    timer.Restart();
                    Erosion.ThermalDeltaManaged(managed, managedDelta, width, height, straight, diagonal,
                        amount, offX, offZ, diagonals, excess);
                    timer.Stop();
                    if (pass > 0) managedTimes[pass - 1] = timer.Elapsed.TotalMilliseconds;
                    timer.Restart();
                    bool success = session.TryComputeDelta(native, nativeDelta, width, height,
                        straight, diagonal, amount);
                    timer.Stop();
                    if (!success) throw new InvalidOperationException("The installed thermal DLL did not return a complete pass.");
                    if (pass > 0) nativeTimes[pass - 1] = timer.Elapsed.TotalMilliseconds;
                    deltaDifference.Compare(managedDelta, nativeDelta, pass + 1);
                    for (int i = 0; i < managed.Length; i++)
                    {
                        managed[i] += managedDelta[i];
                        native[i] += nativeDelta[i];
                    }
                    heightDifference.Compare(managed, native, pass + 1);
                }
                string comparison = $"MEASURED {name} {width} x {height}, deltas {deltaDifference}, heights {heightDifference}";
                record(comparison);
                Check(deltaDifference.Changed == 0 && heightDifference.Changed == 0, comparison);
                Array.Sort(managedTimes);
                Array.Sort(nativeTimes);
                double managedMedian = (managedTimes[3] + managedTimes[4]) * 0.5;
                double nativeMedian = (nativeTimes[3] + nativeTimes[4]) * 0.5;
                record($"MEASURED fixture={name} width={width} height={height} samplesPerMedian={managedTimes.Length} " +
                    $"managedMedianMs={managedMedian:F4} nativeMedianMs={nativeMedian:F4} speedup={managedMedian / nativeMedian:F2}");

                var managedChunk = new Matrix(width, height);
                var nativeChunk = new Matrix(width, height);
                Array.Copy(input, managedChunk.arr, input.Length);
                Array.Copy(input, nativeChunk.arr, input.Length);
                Erosion.Thermal(managedChunk, Erosion.ThermalSettings.Default);
                long start = session.AcceptedPasses;
                Erosion.Thermal(nativeChunk, Erosion.ThermalSettings.Default, null, null, session);
                Check(session.AcceptedPasses > start, "Task 37 full chunk uses the native solver.");
                RequireSameHeights(managedChunk, nativeChunk, name + " full thermal chunk", record);
            }

            var production = new Matrix(17, 17);
            production.arr[17 * 8 + 8] = 1f;
            var settings = Erosion.ThermalSettings.Default;
            settings.relax = 1f;
            int boundaries = 0;
            Erosion.Thermal(production, settings, _ => boundaries++, () => boundaries == 1, session);
            Check(boundaries == 1 && production.arr[17 * 8 + 8] > 0.7f &&
                  production.arr[17 * 8 + 8] < 1f,
                "Task 37 production thermal cancellation stops at one applied pass before post-blur.");
        }

        private sealed class ThermalDifferences
        {
            internal long Compared { get; private set; }
            internal long Changed { get; private set; }
            private string first;
            private double maximumDifference;

            internal void Compare(float[] expected, float[] actual, int pass)
            {
                if (expected.Length != actual.Length) throw new ArgumentException("Thermal grid lengths differ.");
                Compared += expected.Length;
                for (int i = 0; i < expected.Length; i++)
                {
                    int a = BitConverter.SingleToInt32Bits(expected[i]);
                    int b = BitConverter.SingleToInt32Bits(actual[i]);
                    if (a == b) continue;
                    Changed++;
                    maximumDifference = Math.Max(maximumDifference, Math.Abs((double)expected[i] - actual[i]));
                    if (first == null)
                        first = FormattableString.Invariant(
                            $"first pass={pass} index={i} managed={expected[i]:R} (0x{a:X8}) native={actual[i]:R} (0x{b:X8})");
                }
            }

            public override string ToString() => FormattableString.Invariant(
                $"{Changed}/{Compared} different bits per sample, max absolute normalized difference={maximumDifference:R} {first}");
        }

        private static void RequireSameHeights(Matrix expected, Matrix actual, string label, Action<string> record)
        {
            var differences = new ThermalDifferences();
            differences.Compare(expected.arr, actual.arr, 1);
            string result = $"MEASURED {label}: {differences}";
            record(result);
            Check(differences.Changed == 0, result);
        }
    }
}
#endif
