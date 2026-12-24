// Owner D45 (read mode): a river that follows the procedural trench never digs, but it must not copy the
// drainage solve's per-cell depth as a staircase of cones either. The accepted per-station depth, level and
// half-width are averaged along the course with an arc-length kernel whose reach adapts to the local relief
// (gorge and hill keep a short reach and stay rugged; valley and plain take a longer reach and flatten the
// steps), pools fill back upstream so the waterline connects instead of stepping, and the result stays below
// the accepted banks. No excavation request is produced and native terrain is never touched.
using System.Collections.Generic;
using UnityEngine;

namespace UniverseCreator.TerrainSystem
{
    public partial class UCWaterBody
    {
        [System.NonSerialized] private Vector3[] trenchProfileCourse;
        [System.NonSerialized] private float[] trenchProfileBed;
        [System.NonSerialized] private float[] trenchProfileDepth;
        [System.NonSerialized] private float[] trenchProfileHalf;
        [System.NonSerialized] private Dictionary<long, int> trenchProfileCells;

        private void ClearTrenchProfile()
        {
            trenchProfileCourse = null; trenchProfileBed = null; trenchProfileDepth = null; trenchProfileHalf = null;
            trenchProfileCells = null;
        }

        private void AverageAcceptedTrenchProfile(int m, RiverChannelSample[] accepted, List<Vector3> courseWorld,
            ref float[] bedArr, ref float[] depth, ref float[] halfW)
        {
            ClearTrenchProfile();
            if (m < 3 || accepted == null || accepted.Length != m || courseWorld == null || courseWorld.Count != m) return;

            var arc = new float[m];
            for (int i = 1; i < m; i++)
            {
                float dx = courseWorld[i].x - courseWorld[i - 1].x, dz = courseWorld[i].z - courseWorld[i - 1].z;
                arc[i] = arc[i - 1] + Mathf.Sqrt(dx * dx + dz * dz);
            }
            float totalArc = arc[m - 1];
            if (totalArc < 1e-3f) return;

            var rawBed = new float[m]; var rawDepth = new float[m]; var rawHalf = new float[m];
            var rawLevel = new float[m]; var bankCap = new float[m]; var centreGround = new float[m];
            for (int i = 0; i < m; i++)
            {
                RiverChannelSample s = accepted[i];
                rawBed[i] = s.Bed.y;
                rawDepth[i] = Mathf.Max(0.01f, s.DepthMetres);
                rawHalf[i] = Mathf.Max(0.05f, s.HalfWidthMetres);
                rawLevel[i] = rawBed[i] + rawDepth[i];
                float banks = Mathf.Min(s.LeftBank.y, s.RightBank.y);
                float margin = Mathf.Max(0.05f, 0.05f * rawDepth[i]);
                bankCap[i] = banks - margin;
                if (!(bankCap[i] > rawBed[i] + 0.02f)) bankCap[i] = rawLevel[i]; // degenerate sample: keep the accepted level
                float ground;
                centreGround[i] = RiverChannelRegistry.TrySampleGround(riverFitRun.WorldId, courseWorld[i].x, courseWorld[i].z,
                    riverFitRun.Revision, out ground, out var run) && run.Equals(riverFitRun) ? ground : rawBed[i];
            }

            // Relief reach: short in gorges/hills (keep the rugged profile), long in valley/plain (flatten steps).
            const float ReliefProbeMetres = 55f;
            var radius = new float[m];
            for (int i = 0; i < m; i++)
            {
                float lo = rawBed[i], hi = rawBed[i];
                for (int a = i - 1; a >= 0 && arc[i] - arc[a] <= ReliefProbeMetres; a--) { lo = Mathf.Min(lo, rawBed[a]); hi = Mathf.Max(hi, rawBed[a]); }
                for (int b = i + 1; b < m && arc[b] - arc[i] <= ReliefProbeMetres; b++) { lo = Mathf.Min(lo, rawBed[b]); hi = Mathf.Max(hi, rawBed[b]); }
                float ratio = (hi - lo) / Mathf.Max(0.5f, rawDepth[i]);
                radius[i] = Mathf.Lerp(42f, 12f, Mathf.Clamp01((ratio - 0.5f) / 1.5f));
            }

            var smoothLevel = new float[m]; var smoothDepth = new float[m]; var smoothHalf = new float[m];
            GaussianAlongArc(m, arc, rawLevel, radius, smoothLevel);
            GaussianAlongArc(m, arc, rawDepth, radius, smoothDepth);
            GaussianAlongArc(m, arc, rawHalf, radius, smoothHalf);

            var level = new float[m]; var resultBed = new float[m]; var resultDepth = new float[m]; var resultHalf = new float[m];
            for (int i = 0; i < m; i++)
            {
                float floorDepth = Mathf.Max(0.05f, 0.35f * rawDepth[i]);
                float floor = Mathf.Max(rawBed[i], centreGround[i]) + floorDepth;
                if (floor > bankCap[i]) floor = rawLevel[i];
                float high = Mathf.Max(bankCap[i], floor);
                level[i] = Mathf.Clamp(smoothLevel[i], floor, high);
                resultDepth[i] = Mathf.Clamp(smoothDepth[i], 0.05f, Mathf.Max(0.05f, high - rawBed[i]));
                resultHalf[i] = Mathf.Max(0.05f, smoothHalf[i]);
            }
            // Pools fill back upstream: a higher downstream waterline backs water up instead of stepping down to it.
            for (int i = m - 2; i >= 0; i--)
                if (level[i] < level[i + 1]) level[i] = Mathf.Min(level[i + 1], bankCap[i]);
            // Keep the accepted mouth/source contact at the ends and blend into the averaged profile over a short run.
            float endBlend = Mathf.Min(24f, totalArc * 0.2f);
            if (endBlend > 1e-3f)
                for (int i = 0; i < m; i++)
                {
                    float w = 0f;
                    if (arc[i] < endBlend) w = 1f - arc[i] / endBlend;
                    else if (totalArc - arc[i] < endBlend) w = 1f - (totalArc - arc[i]) / endBlend;
                    if (w <= 0f) continue;
                    w = Mathf.SmoothStep(0f, 1f, w);
                    level[i] = Mathf.Lerp(level[i], rawLevel[i], w);
                    resultDepth[i] = Mathf.Lerp(resultDepth[i], rawDepth[i], w);
                    resultHalf[i] = Mathf.Lerp(resultHalf[i], rawHalf[i], w);
                }
            for (int i = 0; i < m; i++)
            {
                bedArr[i] = Mathf.Min(rawBed[i], level[i] - resultDepth[i]);
                depth[i] = level[i] - bedArr[i];
                halfW[i] = resultHalf[i];
                Vector3 p = courseWorld[i]; p.y = bedArr[i]; courseWorld[i] = p;
            }

            // Smoothed profile for the shoreline fit's between-station subdivisions, indexed by a coarse XZ grid.
            trenchProfileCourse = new Vector3[m]; trenchProfileBed = new float[m]; trenchProfileDepth = new float[m];
            trenchProfileHalf = new float[m]; trenchProfileCells = new Dictionary<long, int>(m);
            for (int i = 0; i < m; i++)
            {
                trenchProfileCourse[i] = courseWorld[i];
                trenchProfileBed[i] = bedArr[i];
                trenchProfileDepth[i] = depth[i];
                trenchProfileHalf[i] = halfW[i];
                trenchProfileCells[TrenchCellKey(courseWorld[i].x, courseWorld[i].z)] = i;
            }
        }

        private const float TrenchProfileCellMetres = 16f;

        private static long TrenchCellKey(float x, float z)
        {
            long cx = (long)Mathf.Floor(x / TrenchProfileCellMetres), cz = (long)Mathf.Floor(z / TrenchProfileCellMetres);
            return (cx << 32) ^ (cz & 0xffffffffL);
        }

        private bool TryGetAveragedTrenchProfile(float x, float z, out float bed, out float depth, out float halfWidth)
        {
            bed = depth = halfWidth = 0f;
            Vector3[] course = trenchProfileCourse; Dictionary<long, int> cells = trenchProfileCells;
            if (course == null || cells == null || cells.Count == 0) return false;
            long cx = (long)Mathf.Floor(x / TrenchProfileCellMetres), cz = (long)Mathf.Floor(z / TrenchProfileCellMetres);
            int best = -1; float bestDistance = float.MaxValue;
            for (long ox = -1; ox <= 1; ox++)
                for (long oz = -1; oz <= 1; oz++)
                {
                    if (!cells.TryGetValue(((cx + ox) << 32) ^ ((cz + oz) & 0xffffffffL), out int index)) continue;
                    float dx = course[index].x - x, dz = course[index].z - z, d = dx * dx + dz * dz;
                    if (d < bestDistance) { bestDistance = d; best = index; }
                }
            if (best < 0) return false;
            bed = trenchProfileBed[best]; depth = trenchProfileDepth[best]; halfWidth = trenchProfileHalf[best];
            return true;
        }

        private static void GaussianAlongArc(int m, float[] arc, float[] source, float[] radius, float[] target)
        {
            for (int i = 0; i < m; i++)
            {
                float r = radius[i], sigma = Mathf.Max(1f, r * 0.5f), inv = 1f / (2f * sigma * sigma);
                float sum = 0f, weight = 0f;
                for (int j = i; j >= 0 && arc[i] - arc[j] <= r; j--) { float d = arc[i] - arc[j]; float w = Mathf.Exp(-d * d * inv); sum += source[j] * w; weight += w; }
                for (int j = i + 1; j < m && arc[j] - arc[i] <= r; j++) { float d = arc[j] - arc[i]; float w = Mathf.Exp(-d * d * inv); sum += source[j] * w; weight += w; }
                target[i] = weight > 0f ? sum / weight : source[i];
            }
        }
    }
}
