using System;
using System.Collections.Generic;
using UnityEngine;
using UniverseCreator.Integration;

namespace UniverseCreator.TerrainSystem
{
    public static partial class TerrainShapeApplier
    {
        // T09-07: The guard keeps interpolation at the ring edge clear of the ordinary road corridor.
        private static bool InsideCorridorExclusion(Vector3[] circles, float x, float z, float spacing)
        {
            if (circles == null) { return false; }
            foreach (Vector3 circle in circles)
            {
                if (circle.y <= 0f || !float.IsFinite(circle.y)) { continue; }
                float dx = x - circle.x, dz = z - circle.z;
                float radius = circle.y + spacing * Mathf.Sqrt(2f);
                if (dx * dx + dz * dz <= radius * radius) { return true; }
            }
            return false;
        }

        private static int ApplyPavementPatches(IReadOnlyList<TerrainShapeRequest> requests, float[,] heights,
            Bounds chunk, float spacing, float verticalRange)
        {
            int changed = 0;
            foreach (TerrainShapeRequest request in requests)
            {
                if (request == null || request.kind != TerrainShapeKind.ConformCorridor
                    || request.pavementPatches == null) { continue; }
                foreach (TerrainPavementPatch patch in request.pavementPatches)
                {
                    if (request.TryGetPavementInfluence(patch, chunk, spacing, out Bounds footprint))
                    {
                        changed += ApplyPavementPatch(request, patch, heights, chunk, footprint, spacing, verticalRange);
                    }
                }
            }
            return changed;
        }

        private static int ApplyPavementPatch(TerrainShapeRequest request, TerrainPavementPatch patch,
            float[,] heights, Bounds chunk, Bounds footprint, float spacing, float verticalRange)
        {
            Vector3[] vertices = patch.vertices;
            int[] indices = patch.triangles;
            int resZ = heights.GetLength(0), resX = heights.GetLength(1);
            foreach (Vector3 vertex in vertices)
            {
                if (!float.IsFinite(vertex.x) || !float.IsFinite(vertex.y) || !float.IsFinite(vertex.z)) { return 0; }
            }
            foreach (int index in indices)
            {
                if ((uint)index >= (uint)vertices.Length) { return 0; }
            }

            SampleWindow(footprint, chunk, spacing, resZ, resX, out int x0, out int x1, out int z0, out int z1);
            int width = x1 - x0 + 1;
            Vector3 origin = chunk.min;
            var pavementHeight = new float[width * (z1 - z0 + 1)];
            Array.Fill(pavementHeight, float.PositiveInfinity);
            var edges = new Dictionary<(int, int), int>();
            for (int i = 0; i < indices.Length; i += 3)
            {
                int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                Vector3 a = vertices[ia], b = vertices[ib], c = vertices[ic];
                float abX = b.x - a.x, abZ = b.z - a.z, acX = c.x - a.x, acZ = c.z - a.z;
                float area = abX * acZ - abZ * acX;
                if (Mathf.Abs(area) <= 1e-7f) { continue; }
                CountEdge(ia, ib);
                CountEdge(ib, ic);
                CountEdge(ic, ia);
                int firstX = Mathf.Max(x0, Mathf.FloorToInt((Mathf.Min(a.x, b.x, c.x) - origin.x) / spacing));
                int lastX = Mathf.Min(x1, Mathf.CeilToInt((Mathf.Max(a.x, b.x, c.x) - origin.x) / spacing));
                int firstZ = Mathf.Max(z0, Mathf.FloorToInt((Mathf.Min(a.z, b.z, c.z) - origin.z) / spacing));
                int lastZ = Mathf.Min(z1, Mathf.CeilToInt((Mathf.Max(a.z, b.z, c.z) - origin.z) / spacing));
                for (int z = firstZ; z <= lastZ; z++)
                {
                    float dz = origin.z + z * spacing - a.z;
                    for (int x = firstX; x <= lastX; x++)
                    {
                        float dx = origin.x + x * spacing - a.x;
                        float u = (dx * acZ - dz * acX) / area;
                        float v = (abX * dz - abZ * dx) / area;
                        if (u < -1e-5f || v < -1e-5f || u + v > 1.00001f) { continue; }
                        float surface = a.y + u * (b.y - a.y) + v * (c.y - a.y);
                        int sample = (z - z0) * width + x - x0;
                        pavementHeight[sample] = Mathf.Min(surface, pavementHeight[sample]);
                    }
                }
            }

            var boundary = new List<(Vector3 a, Vector3 b)>();
            foreach (var entry in edges)
            {
                if (entry.Value == 1) { boundary.Add((vertices[entry.Key.Item1], vertices[entry.Key.Item2])); }
            }

            float clearance = Mathf.Max(0.02f, request.matchTerrainSubtractionMetres);
            float guard = spacing * Mathf.Sqrt(2f);
            float cutTop = Mathf.Max(guard, request.cutVergeMetres);
            float fillTop = Mathf.Max(guard, request.fillFlatHalfWidthMetres
                - (request.cutFlatHalfWidthMetres - request.cutVergeMetres));
            float cutRun = request.cutRunPerRise > 0f ? request.cutRunPerRise : 1.5f;
            float fillRun = request.fillRunPerRise > 0f ? request.fillRunPerRise : 2f;
            float reach = Mathf.Max(0f, request.batterMaxReachMetres);
            float ease = Mathf.Max(0f, request.toeEaseMetres);
            float minSurface = patch.bounds.min.y - clearance, maxSurface = patch.bounds.max.y - clearance;
            int changed = 0;
            for (int z = z0; z <= z1; z++)
            {
                float wz = origin.z + z * spacing;
                for (int x = x0; x <= x1; x++)
                {
                    float natural = origin.y + heights[z, x] * verticalRange;
                    float surface = pavementHeight[(z - z0) * width + x - x0];
                    float target = surface - clearance;
                    if (float.IsPositiveInfinity(surface))
                    {
                        float wx = origin.x + x * spacing;
                        float islandWeight = 1f;
                        if (patch.island.y > 0f && float.IsFinite(patch.island.y))
                        {
                            float rx = wx - patch.island.x, rz = wz - patch.island.z;
                            // Blend the inner batter into the untouched centre even if the terrain is far above the apron.
                            float radius = Mathf.Sqrt(rx * rx + rz * rz);
                            islandWeight = Smoothstep01(patch.island.y * .5f,
                                Mathf.Max(patch.island.y - guard, patch.island.y * .75f), radius);
                            if (islandWeight <= 0f) { continue; }
                        }

                        float cutReach = Mathf.Max(0f, natural - minSurface + ease) * cutRun;
                        float fillReach = Mathf.Max(0f, maxSurface - natural + ease) * fillRun;
                        if (!request.cutToDaylight) { cutReach = Mathf.Min(reach, cutReach); }
                        if (!request.fillToDaylight) { fillReach = Mathf.Min(reach, fillReach); }
                        float search = Mathf.Max(cutTop + cutReach, fillTop + fillReach);
                        if (!TryNearestPavementEdge(boundary, wx, wz, search, out float distance, out surface)) { continue; }
                        float cutDistance = Mathf.Max(0f, distance - cutTop);
                        float fillDistance = Mathf.Max(0f, distance - fillTop);
                        float band = surface - clearance;
                        if (natural > band && !request.cutToDaylight && cutDistance > reach
                            || natural < band && !request.fillToDaylight && fillDistance > reach) { continue; }
                        target = (float)TerrainEarthworkProfile.SurfaceMetres(natural, band, cutDistance,
                            fillDistance, cutRun, fillRun, ease);
                        target = Mathf.Lerp(natural, target, islandWeight);
                    }
                    float height = Mathf.Clamp01((target - origin.y) / verticalRange);
                    if (Mathf.Abs(height - heights[z, x]) * verticalRange < 0.0005f) { continue; }
                    heights[z, x] = height;
                    changed++;
                }
            }
            return changed;

            void CountEdge(int a, int b)
            {
                var key = a < b ? (a, b) : (b, a);
                edges.TryGetValue(key, out int count);
                edges[key] = count + 1;
            }
        }

        private static bool TryNearestPavementEdge(List<(Vector3 a, Vector3 b)> boundary, float x, float z,
            float reach, out float distance, out float elevation)
        {
            float best = reach * reach;
            bool found = false;
            elevation = 0f;
            foreach (var edge in boundary)
            {
                Vector3 a = edge.a, b = edge.b;
                if (x < Mathf.Min(a.x, b.x) - reach || x > Mathf.Max(a.x, b.x) + reach
                    || z < Mathf.Min(a.z, b.z) - reach || z > Mathf.Max(a.z, b.z) + reach) { continue; }
                float dx = b.x - a.x, dz = b.z - a.z;
                float lengthSquared = dx * dx + dz * dz;
                if (lengthSquared <= 1e-10f) { continue; }
                float t = Mathf.Clamp01(((x - a.x) * dx + (z - a.z) * dz) / lengthSquared);
                float rx = x - a.x - t * dx, rz = z - a.z - t * dz;
                float squared = rx * rx + rz * rz;
                if (squared > best) { continue; }
                float y = Mathf.LerpUnclamped(a.y, b.y, t);
                if (found && squared == best && y >= elevation) { continue; }
                best = squared;
                elevation = y;
                found = true;
            }
            distance = Mathf.Sqrt(best);
            return found;
        }
    }
}
