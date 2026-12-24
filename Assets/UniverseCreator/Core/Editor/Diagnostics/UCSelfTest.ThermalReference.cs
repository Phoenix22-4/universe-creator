#if UNITY_EDITOR_WIN
using System;
using UnityEngine;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        // Task 37: reference from the pre-integration backup with its native dispatch removed.
        private static void RunBackupManagedThermal(Matrix heights, Erosion.ThermalSettings settings,
                                   Action<float> onProgress = null,
                                   Func<bool> isCancelled = null)
        {
            if (heights == null) throw new ArgumentNullException("heights");

            int sizeX = heights.rect.size.x;
            int sizeZ = heights.rect.size.z;
            if (sizeX < 3 || sizeZ < 3) return;

            int iterations = settings.iterations < 1 ? 1 : settings.iterations;
            float amount = InterpolationMath.Clamp01(settings.amount);
            if (amount < 1e-4f) return;

            Vector2 pixelSize = heights.PixelSize;
            float worldHeight = heights.worldHeight > 1e-6f ? heights.worldHeight : 1f;

            // Convert the talus angle into the height delta, in normalised units,
            // that a single pixel step is allowed to sustain.
            const float DegToRad = 0.017453292519943295f;
            float talusRad = settings.talusAngle * DegToRad;
            float tanTalus = (float)System.Math.Tan(talusRad);

            float straightRun = pixelSize.x;
            float diagonalRun = (float)System.Math.Sqrt(pixelSize.x * pixelSize.x +
                                                        pixelSize.y * pixelSize.y);

            float maxDeltaStraight = tanTalus * straightRun / worldHeight;
            float maxDeltaDiagonal = tanTalus * diagonalRun / worldHeight;

            float[] delta = new float[heights.arr.Length];

            // Diagonal neighbours are further away, so they get a larger allowance
            // and a smaller share of the transported volume.
            int[] offX = { -1, 0, 1, -1, 1, -1, 0, 1 };
            int[] offZ = { -1, -1, -1, 0, 0, 1, 1, 1 };
            bool[] isDiagonal = { true, false, true, false, false, true, false, true };

            // Hoisted out of the pixel loop: allocating this per pixel would mean
            // one array per cell per pass, which dominates the solver's cost.
            float[] excess = new float[8];

            for (int iter = 0; iter < iterations; iter++)
            {
                if (isCancelled != null && isCancelled()) return;

                BackupThermalDelta(heights.arr, delta, sizeX, sizeZ, maxDeltaStraight,
                    maxDeltaDiagonal, amount, offX, offZ, isDiagonal, excess);

                for (int i = 0; i < heights.arr.Length; i++)
                    heights.arr[i] += delta[i];

                if (onProgress != null) onProgress((iter + 1) / (float)iterations);
            }

            // Take the edge off the talus facets. The passes above settle every steep
            // slope onto the exact repose angle, which at high iteration counts reads as
            // flat plates with hard creases between them - the faceted mountainside. One
            // light blur rounds those creases the same way the hydraulic solver relaxes
            // its cut faces, reusing the ONE shared GaussianBlur - no second smoother.
            // 0 keeps the original hard-faceted output.
            if (settings.relax > 0.01f)
            {
                Matrix relaxed = MatrixOperations.GaussianBlur(heights, settings.relax);
                Array.Copy(relaxed.arr, heights.arr, heights.arr.Length);
            }
        }

        // Task 37: preserve the managed pass as the reference and portable fallback.
        private static void BackupThermalDelta(float[] heights, float[] delta, int sizeX, int sizeZ,
            float maxDeltaStraight, float maxDeltaDiagonal, float amount, int[] offX, int[] offZ,
            bool[] isDiagonal, float[] excess)
        {
            Array.Clear(delta, 0, delta.Length);

            for (int z = 1; z < sizeZ - 1; z++)
            {
                for (int x = 1; x < sizeX - 1; x++)
                {
                    int pos = z * sizeX + x;
                    float centre = heights[pos];

                    float totalExcess = 0f;
                    float maxExcess = 0f;

                    for (int n = 0; n < 8; n++)
                    {
                        excess[n] = 0f;

                        int npos = (z + offZ[n]) * sizeX + (x + offX[n]);
                        float drop = centre - heights[npos];
                        if (drop <= 0f) continue;

                        float allowance = isDiagonal[n] ? maxDeltaDiagonal : maxDeltaStraight;
                        float over = drop - allowance;
                        if (over <= 0f) continue;

                        // Half the excess: the neighbour rises as this pixel
                        // falls, so half each lands them exactly at the angle.
                        excess[n] = over * 0.5f;
                        totalExcess += excess[n];
                        if (excess[n] > maxExcess) maxExcess = excess[n];
                    }

                    if (totalExcess <= 1e-7f) continue;

                    // The steepest neighbour caps the total volume. Using the sum
                    // instead can invert the profile when several neighbours are lower.
                    float move = maxExcess * amount;
                    float scale = move / totalExcess;

                    for (int n = 0; n < 8; n++)
                    {
                        if (excess[n] <= 0f) continue;

                        float amountMoved = excess[n] * scale;
                        int npos = (z + offZ[n]) * sizeX + (x + offX[n]);

                        delta[pos] -= amountMoved;
                        delta[npos] += amountMoved;
                    }
                }
            }
        }
    }
}
#endif
