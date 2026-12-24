// D42 (GWTS, owner 2026-12-22): designed long main rivers.
//
// Image #24 / #21: the map needs long main rivers that run across the island from the
// interior hills (or a lake) to the sea or a lake, 8-12 km on a 20 km world and scaled by
// the world span / area, each fed by tributaries, with deltas at their water mouths and
// some strays sinking inland. Natural D8 trees on an eroded island top out at ~4-5 km, so
// this pass lays out the long courses on the solved filled surface (filled never rises
// downstream, so every link passes the extractor's and outlets' monotonic checks) and
// installs them into the drainage routing before the normal extractor, family selection
// and carve run. The normal pipeline still validates and carves every link and the delta
// builder still forks distributaries at each water mouth.
// Every length and count comes from the options (world area and world span), never from a
// constant for one world size. Internal, default-off (driven only when the node has long
// rivers configured).
using System.Collections.Generic;
using UniverseCreator.Nodes;
using UnityEngine;

namespace UniverseCreator.TerrainSystem
{
    public static partial class RiverNetworkExtractor
    {
        private static readonly int[] DesignNx = { -1, 0, 1, -1, 1, -1, 0, 1 };
        private static readonly int[] DesignNz = { -1, -1, -1, 0, 0, 1, 1, 1 };

        private static float DesignHash(int a, int b)
        {
            uint h = (uint)(a * 73856093) ^ (uint)(b * 19349663);
            h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
            return (h & 0xFFFFFFu) / 16777216f;
        }

        private static int DesignStepCode(int from, int to, int resX)
        {
            int dx = (to % resX) - (from % resX);
            int dz = (to / resX) - (from / resX);
            for (int n = 0; n < 8; n++)
                if (DesignNx[n] == dx && DesignNz[n] == dz) return n;
            return -1;
        }

        // True when `cell` touches any already-used or designed-channel cell other than allowA / allowB.
        private static bool DesignTouches(bool[] used, bool[] channel, int cell, int allowA, int allowB, int resX, int resZ)
        {
            int x = cell % resX, z = cell / resX;
            for (int n = 0; n < 8; n++)
            {
                int nx = x + DesignNx[n], nz = z + DesignNz[n];
                if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                int nb = nz * resX + nx;
                if (nb == allowA || nb == allowB) continue;
                if (used[nb] || channel[nb]) return true;
            }
            return false;
        }

        /// <summary>Installs designed long main rivers (with tributaries) into the solve routing.
        /// Returns false (and outputs null) when nothing could be designed, leaving the natural solve untouched.</summary>
        public static bool DesignLongRivers(WorldDrainage wd, bool[] water, bool[] lake, RiverNetworkOptions opt, StopToken stop,
            out int[] outDir, out float[] outAccum, out bool[] outChannel, out string summary)
        {
            outDir = null; outAccum = null; outChannel = null; summary = "none";
            if (wd == null || wd.dir == null || wd.height == null || wd.height.arr == null || wd.filled == null ||
                water == null || opt.longTrunkCount <= 0) { summary = "bail: null inputs (wd=" + (wd != null) + " water=" + (water != null) + " long=" + opt.longTrunkCount + ")"; return false; }
            int resX = wd.resX, resZ = wd.resZ, count = resX * resZ;
            if (resX < 16 || resZ < 16 || water.Length < count || wd.filled.Length < count || wd.dir.Length < count)
            { summary = "bail: grid res=" + resX + "x" + resZ + " waterLen=" + water.Length + " filledLen=" + wd.filled.Length + " dirLen=" + wd.dir.Length; return false; }
            bool[] isLake = lake != null && lake.Length >= count ? lake : new bool[count];
            float[] ground = wd.height.arr, filled = wd.filled;
            Vector2 px = wd.height.PixelSize;
            float mpp = Mathf.Max(1e-3f, (px.x + px.y) * 0.5f);
            float worldHeightM = wd.height.worldHeight > 1e-3f ? wd.height.worldHeight : 1f;
            // D45 (owner 2026-12-23): the water surface must never climb - every designed step keeps
            // the filled surface non-rising (downhill or flat pool, never up). The ground may rise,
            // and the carve (EnforceDownhillTrench, cap 90 m) digs the valley so the river bed only
            // falls or stays level; the 90 m valley cap bounds how much the bed can be kept level.
            int longMax = opt.longMaxCells > 0 ? opt.longMaxCells : Mathf.Max(8, Mathf.RoundToInt(count * 0.02f));
            int longMin = Mathf.Clamp(opt.longMinCells > 0 ? opt.longMinCells : 1, 1, longMax);
            int wanted = Mathf.Clamp(opt.longTrunkCount, 1, 512);
            float lakeFrac = Mathf.Clamp01(opt.lakeLongFraction > 0f ? opt.lakeLongFraction : 1f / 9f);
            float strayFrac = Mathf.Clamp01(opt.strayLongFraction > 0f ? opt.strayLongFraction : 1f / 9f);
            int lakeShare = Mathf.Clamp(Mathf.RoundToInt(wanted * lakeFrac), wanted >= 1 ? 1 : 0, Mathf.Max(0, wanted - 1));
            int strayShare = Mathf.Clamp(Mathf.RoundToInt(wanted * strayFrac), 0, Mathf.Max(0, wanted - lakeShare));
            int sourceShare = lakeShare > 0 ? Mathf.Clamp(Mathf.RoundToInt(wanted * lakeFrac * 0.5f), 1, lakeShare) : 0;
            int lakeMouthShare = lakeShare - sourceShare;
            int seaShare = Mathf.Max(0, wanted - lakeShare - strayShare);
            int tributariesPerRiver = Mathf.Clamp(opt.longSideRiversPerTrunk > 0 ? opt.longSideRiversPerTrunk : opt.sideRiversPerTrunk, 1, 8);

            int[] dir = (int[])wd.dir.Clone();
            bool[] used = new bool[count];
            bool[] channel = new bool[count];
            int[] visited = new int[count];
            int stamp = 0;

            // --- distance to water (cells), so heads sit in the interior ---------------------------
            int[] dist = new int[count];
            int[] queue = new int[count];
            int qh = 0, qt = 0;
            for (int i = 0; i < count; i++)
            {
                if (water[i]) { dist[i] = 0; queue[qt++] = i; }
                else dist[i] = int.MaxValue;
            }
            while (qh < qt)
            {
                int c = queue[qh++]; int x = c % resX, z = c / resX, nd = dist[c] + 1;
                if (x > 0 && dist[c - 1] > nd) { dist[c - 1] = nd; queue[qt++] = c - 1; }
                if (x + 1 < resX && dist[c + 1] > nd) { dist[c + 1] = nd; queue[qt++] = c + 1; }
                if (z > 0 && dist[c - resX] > nd) { dist[c - resX] = nd; queue[qt++] = c - resX; }
                if (z + 1 < resZ && dist[c + resX] > nd) { dist[c + resX] = nd; queue[qt++] = c + resX; }
            }
            float maxLandFill = 0f, minLandFill = float.PositiveInfinity;
            int islandRadiusCells = 0, landCount = 0;
            for (int i = 0; i < count; i++)
            {
                if (water[i] || dist[i] == int.MaxValue) continue;
                landCount++;
                if (dist[i] > islandRadiusCells) islandRadiusCells = dist[i];
                float f = filled[i];
                if (f > maxLandFill) maxLandFill = f;
                if (f < minLandFill) minLandFill = f;
            }
            int waterCellsCount = 0;
            for (int i = 0; i < count; i++) if (water[i]) waterCellsCount++;
            if (landCount == 0 || islandRadiusCells < 8)
            {
                summary = "bail: water=" + waterCellsCount + "/" + count + " land=" + landCount + " islandR=" + islandRadiusCells;
                return false;
            }

            // Candidate heads: interior land cells high in the filled surface. D44: the candidate band is
            // wider (0.25 x longMin from water, 35% of the land fill range) because the D43 band (0.55 x
            // longMin, 50%) was a tiny disc at the island centre (1768 cells within 21 cells of the peak);
            // the first designed river used that disc's only long corridor and every other head then had
            // no 8+ km monotone course (seaSkip noPath=2999). The reach table below filters by real length.
            var heads = new List<int>();
            float highFloor = minLandFill + (maxLandFill - minLandFill) * 0.35f;
            int minHeadDist = Mathf.Max(8, Mathf.RoundToInt(islandRadiusCells * 0.20f));
            int longHeadDist = Mathf.Max(minHeadDist, Mathf.RoundToInt(longMin * 0.25f));
            for (int pass = 0; pass < 2 && heads.Count == 0; pass++)
            {
                int needDist = pass == 0 ? longHeadDist : minHeadDist;
                for (int i = 0; i < count; i++)
                    if (!water[i] && dist[i] >= needDist && filled[i] >= highFloor && ground[i] >= highFloor - 0.02f) heads.Add(i);
            }
            if (heads.Count == 0)
                for (int i = 0; i < count; i++)
                    if (!water[i] && dist[i] >= minHeadDist) heads.Add(i);
            heads.Sort((a, b) => { int c = filled[b].CompareTo(filled[a]); return c != 0 ? c : a.CompareTo(b); });
            if (heads.Count == 0)
            {
                summary = "bail: no heads (water=" + waterCellsCount + " land=" + landCount + " islandR=" + islandRadiusCells + ")";
                return false;
            }

            // D44 (GWTS): reach table. The filled surface only allows non-rising steps, so the allowed
            // steps form a DAG ordered by (filled, ground, index). `reach[c]` = longest dry-cell course
            // from c to water on that DAG, `minWater[c]` = fewest steps to water. The walker below uses
            // `reach` as a hard look-ahead so an 8-12 km course is only attempted where such a course
            // exists, and never gets stranded at the coast before its target length (D43: only 1 of 3000
            // sea walks and 0 lake-source walks reached water long enough because the island radius is
            // 4.8 km while the course must be 8-12 km).
            int[] reach = new int[count];
            int[] minWater = new int[count];
            int[] order = new int[count];
            bool[] blocked = new bool[count];
            System.Action rebuildReach = delegate
            {
                for (int i = 0; i < count; i++) { blocked[i] = used[i] || channel[i]; order[i] = i; }
                System.Array.Sort(order, (a, b) =>
                {
                    int c = filled[a].CompareTo(filled[b]);
                    if (c != 0) return c;
                    c = ground[a].CompareTo(ground[b]);
                    return c != 0 ? c : a.CompareTo(b);
                });
                for (int k = 0; k < count; k++)
                {
                    int c = order[k];
                    if (water[c] || blocked[c]) { reach[c] = 0; minWater[c] = 0; continue; }
                    int bestR = 0, bestM = 0;
                    int x = c % resX, z = c / resX;
                    for (int n = 0; n < 8; n++)
                    {
                        int nx = x + DesignNx[n], nz = z + DesignNz[n];
                        if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                        int nb = nz * resX + nx;
                        if (water[nb])
                        {
                            if (filled[nb] < filled[c])
                            {
                                if (bestR < 1) bestR = 1;
                                if (bestM == 0) bestM = 1;
                            }
                            continue;
                        }
                        if (blocked[nb] || reach[nb] <= 0) continue;
                        // D44/D45: filled non-rising; flat (pool) only if the ground descends or by index.
                        bool ok = filled[nb] < filled[c] ||
                                  (filled[nb] == filled[c] && (ground[nb] < ground[c] || (ground[nb] == ground[c] && nb < c)));
                        if (!ok) continue;
                        if (reach[nb] + 1 > bestR) bestR = reach[nb] + 1;
                        if (minWater[nb] > 0 && (bestM == 0 || minWater[nb] + 1 < bestM)) bestM = minWater[nb] + 1;
                    }
                    reach[c] = bestR; minWater[c] = bestM;
                }
            };

            // --- shared helpers ---------------------------------------------------------------------
            // Walker: from `head` follows a heading that arcs across the island (turned a little every step
            // plus a smooth wiggle). Only steps that do not rise on the filled surface are taken (the
            // extractor / outlet monotonic rule). D44: every step must keep `reach[nb] >= target - count`,
            // so the walk is guaranteed to still reach water at the target length (8-12 km) instead of
            // stranding at the nearest coast. With `groundStrict` the ground must not rise either.
            // Returns the water cell the course reached, or -1 when it stops dry.
            int minWaterLen = 0; // D44: target dry-cell length of the course (0 = no minimum)
            bool headingDownhill = false; // true for lake-pour walks (start heading DOWN the filled surface)
            int forbidBodyId = -1; // lake-source walks cannot end in (or enter) their own lake body
            int[] bodyIdOf = null; // water-body id per cell (lake-source pass); null = not built yet
            System.Func<int, float, float, int, float, int, bool, List<int>, int> growDownhill = delegate (int head, float turn, float phase, int seed, float meander, int maxLen, bool groundStrict, List<int> pathOut)
            {
                pathOut.Clear();
                pathOut.Add(head);
                int target = Mathf.Max(1, minWaterLen);
                stamp++;
                if (stamp == int.MaxValue) { for (int k = 0; k < count; k++) visited[k] = 0; stamp = 1; }
                visited[head] = stamp;
                int cur = head, endW = -1;
                // Initial heading: AWAY from the nearest water (into the island interior / high ground),
                // or DOWN the filled surface for a lake pour (never pointing back into the lake).
                float ux = 1f, uz = 0f; float bestAway = float.NegativeInfinity;
                int sx0 = head % resX, sz0 = head / resX;
                for (int n = 0; n < 8; n++)
                {
                    float inv = 1f / (DesignNx[n] == 0 || DesignNz[n] == 0 ? 1f : 1.4142f);
                    float dx = DesignNx[n] * inv, dz = DesignNz[n] * inv;
                    int nx = sx0 + DesignNx[n], nz = sz0 + DesignNz[n];
                    float away = 0f, fUp = 0f;
                    if (nx >= 0 && nz >= 0 && nx < resX && nz < resZ)
                    {
                        int nb0 = nz * resX + nx;
                        if (headingDownhill && water[nb0]) continue;
                        fUp = filled[nb0] - filled[head];
                        if (dist[nb0] != int.MaxValue) away = Mathf.Min(6, dist[nb0]) * 0.10f;
                    }
                    float sc = headingDownhill ? (-400f * fUp + 0.05f * (DesignHash(sx0 * 31 + n, sz0 * 17 + seed) - 0.5f))
                                               : (away + 400f * fUp + 0.05f * (DesignHash(sx0 * 31 + n, sz0 * 17 + seed) - 0.5f));
                    if (sc > bestAway) { bestAway = sc; ux = dx; uz = dz; }
                }
                float hx = ux, hz = uz;
                int safety = maxLen * 3 + 32;
                while (safety-- > 0)
                {
                    if (pathOut.Count > maxLen) break;
                    int x = cur % resX, z = cur / resX;
                    bool canEnd = pathOut.Count >= target;
                    if (canEnd)
                    {
                        // Length met: enter the first acceptable water neighbour (sea or another lake).
                        int wBest = -1; float wScore = float.NegativeInfinity;
                        for (int n = 0; n < 8; n++)
                        {
                            int nx = x + DesignNx[n], nz = z + DesignNz[n];
                            if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                            int nb = nz * resX + nx;
                            if (!water[nb]) continue;
                            if (forbidBodyId >= 0 && bodyIdOf != null && bodyIdOf[nb] == forbidBodyId) continue;
                            if (filled[nb] > filled[cur]) continue;
                            if (groundStrict && ground[nb] > ground[cur]) continue;
                            float ws = -filled[nb] + 0.001f * (DesignHash(nb, seed) - 0.5f);
                            if (ws > wScore) { wScore = ws; wBest = nb; }
                        }
                        if (wBest >= 0) { endW = wBest; break; }
                    }
                    float a = turn + meander * Mathf.Cos(pathOut.Count * 0.11f + phase);
                    float cs = Mathf.Cos(a), sn = Mathf.Sin(a);
                    float nxh = hx * cs - hz * sn, nzh = hx * sn + hz * cs;
                    hx = nxh; hz = nzh;
                    int need = target - pathOut.Count;
                    int best = -1, bx = 0, bz = 0; float bestScore = float.NegativeInfinity;
                    int fb = -1, fbx = 0, fbz = 0; float fbScore = float.NegativeInfinity; int fbReach = -1;
                    for (int n = 0; n < 8; n++)
                    {
                        int nx = x + DesignNx[n], nz = z + DesignNz[n];
                        if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                        int nb = nz * resX + nx;
                        if (water[nb] || used[nb] || channel[nb] || visited[nb] == stamp) continue;
                        if (reach[nb] <= 0) continue;
                        float fDrop = filled[cur] - filled[nb], gDrop = ground[cur] - ground[nb];
                        // D44/D45: filled surface never rises; flat (pool) only if ground descends or by index.
                        bool okStep = fDrop > 0f || (fDrop == 0f && (gDrop > 0f || (gDrop == 0f && nb < cur)));
                        if (!okStep) continue;
                        if (groundStrict && gDrop < 0f) continue;
                        if (DesignTouches(used, channel, nb, cur, -1, resX, resZ)) continue;
                        float inv = 1f / (DesignNx[n] == 0 || DesignNz[n] == 0 ? 1f : 1.4142f);
                        float dot = DesignNx[n] * inv * hx + DesignNz[n] * inv * hz;
                        float score = 0.62f * dot + 55f * fDrop + 12f * Mathf.Clamp(gDrop, -0.04f, 0.04f) + 0.07f * (DesignHash(nb, seed + pathOut.Count) - 0.5f);
                        if (reach[nb] >= need)
                        {
                            if (score > bestScore) { best = nb; bestScore = score; bx = DesignNx[n]; bz = DesignNz[n]; }
                        }
                        else if (canEnd)
                        {
                            // Length met but water not adjacent: head for the nearest water along the DAG.
                            float esc = score - 0.35f * Mathf.Min(400, minWater[nb]);
                            if (esc > fbScore) { fbScore = esc; fb = nb; fbx = DesignNx[n]; fbz = DesignNz[n]; }
                        }
                        else if (reach[nb] > fbReach)
                        {
                            fbReach = reach[nb]; fb = nb; fbx = DesignNx[n]; fbz = DesignNz[n];
                        }
                    }
                    if (best < 0) { best = fb; bx = fbx; bz = fbz; }
                    if (best < 0) break;
                    float bl = Mathf.Sqrt(bx * bx + bz * bz);
                    hx = 0.70f * hx + 0.30f * (bx / bl); hz = 0.70f * hz + 0.30f * (bz / bl);
                    float hl = Mathf.Sqrt(hx * hx + hz * hz); if (hl > 1e-4f) { hx /= hl; hz /= hl; }
                    visited[best] = stamp;
                    pathOut.Add(best); cur = best;
                }
                return endW;
            };

            System.Action<List<int>, int> commit = delegate (List<int> path, int waterEnd)
            {
                int last = path.Count - 1;
                for (int k = 0; k < last; k++)
                    dir[path[k]] = DesignStepCode(path[k], path[k + 1], resX);
                dir[path[last]] = waterEnd >= 0 ? DesignStepCode(path[last], waterEnd, resX) : -1;
                for (int k = 0; k < path.Count; k++) { used[path[k]] = true; channel[path[k]] = true; }
            };

            // Tributaries that join a committed main stem at a junction cell (dry uphill chains only).
            System.Func<int, float, float, int, int, List<int>> buildUpstream = delegate (int endCell, float phase, float meander, int seed, int maxLen)
            {
                var path = new List<int>(maxLen + 8);
                path.Add(endCell);
                int cur = endCell, safety = maxLen * 3 + 64;
                float pdx = 0f, pdz = 0f; bool hasPrev = false;
                while (path.Count <= maxLen && safety-- > 0)
                {
                    int x = cur % resX, z = cur / resX;
                    float wantX = 0f, wantZ = 0f;
                    if (hasPrev)
                    {
                        float ang = meander * Mathf.Sin(path.Count * 0.07f + phase);
                        float cs = Mathf.Cos(ang), sn = Mathf.Sin(ang);
                        wantX = pdx * cs - pdz * sn; wantZ = pdx * sn + pdz * cs;
                    }
                    int best = -1, bx = 0, bz = 0; float bestScore = float.NegativeInfinity;
                    int prevCell = path.Count >= 2 ? path[path.Count - 2] : -1;
                    for (int n = 0; n < 8; n++)
                    {
                        int nx = x + DesignNx[n], nz = z + DesignNz[n];
                        if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                        int nb = nz * resX + nx;
                        if (water[nb] || used[nb] || channel[nb] || nb == prevCell) continue;
                        float fRise = filled[nb] - filled[cur], gRise = ground[nb] - ground[cur];
                        // Upstream: filled never falls (hard rule); flat only if ground rises upstream.
                        if (fRise < 0f || (fRise <= 0f && gRise <= 0f)) continue;
                        if (DesignTouches(used, channel, nb, cur, prevCell, resX, resZ)) continue;
                        float inv = 1f / (DesignNx[n] == 0 || DesignNz[n] == 0 ? 1f : 1.4142f);
                        float dot = hasPrev ? (DesignNx[n] * inv * wantX + DesignNz[n] * inv * wantZ) : 0f;
                        float score = 0.8f * dot - 500f * fRise + 120f * gRise + 0.09f * (DesignHash(nb, seed + path.Count) - 0.5f);
                        if (score > bestScore) { best = nb; bestScore = score; bx = DesignNx[n]; bz = DesignNz[n]; }
                    }
                    if (best < 0) break;
                    float len = Mathf.Sqrt(bx * bx + bz * bz);
                    pdx = bx / len; pdz = bz / len; hasPrev = true;
                    path.Add(best); cur = best;
                }
                path.Reverse(); // flow order: head ... endCell
                return path;
            };

            System.Action<List<int>, int, int> addTributaries = delegate (List<int> trunk, int seed, int riverIndex)
            {
                if (trunk.Count < 24 || tributariesPerRiver <= 0) return;
                int added = 0, attempts = 0;
                for (int a = 0; a < tributariesPerRiver * 6 && added < tributariesPerRiver && attempts < 72; a++)
                {
                    attempts++;
                    float frac = 0.12f + 0.76f * ((a + 0.5f) / (tributariesPerRiver * 6f)) + (DesignHash(seed + riverIndex * 31, a) - 0.5f) * 0.06f;
                    int jk = Mathf.Clamp(Mathf.RoundToInt(frac * (trunk.Count - 2)), 2, trunk.Count - 3);
                    int junction = trunk[jk];
                    int prev = trunk[Mathf.Max(0, jk - 1)], next = trunk[Mathf.Min(trunk.Count - 1, jk + 1)];
                    float dx = (next % resX) - (prev % resX), dz = (next / resX) - (prev / resX);
                    float dl = Mathf.Sqrt(dx * dx + dz * dz);
                    if (dl < 1e-3f) continue;
                    float sx = -dz / dl, sz = dx / dl; // lateral
                    int side = ((added + riverIndex) & 1) == 0 ? 1 : -1;
                    int jx = junction % resX, jz = junction / resX;
                    int start = -1; float startScore = float.NegativeInfinity;
                    for (int n = 0; n < 8; n++)
                    {
                        int nx = jx + DesignNx[n], nz = jz + DesignNz[n];
                        if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                        int nb = nz * resX + nx;
                        if (water[nb] || used[nb] || channel[nb]) continue;
                        float fRise = filled[nb] - filled[junction], gRise = ground[nb] - ground[junction];
                        if (fRise < 0f || (fRise <= 0f && gRise <= 0f)) continue;
                        if (DesignTouches(used, channel, nb, junction, -1, resX, resZ)) continue;
                        float lat = (DesignNx[n] * sx + DesignNz[n] * sz) * side;
                        float score = 0.6f * lat - 420f * fRise + 120f * gRise + 0.2f * (DesignHash(nb, seed + a) - 0.5f);
                        if (score > startScore) { start = nb; startScore = score; }
                    }
                    if (start < 0) continue;
                    float spanFrac = 0.06f + 0.16f * DesignHash(seed + a, riverIndex);
                    // A tributary must stay shorter than the main stem remaining ABOVE the junction, so the
                    // family selection always follows the main stem (longest child) rather than a tributary.
                    int remainingTrunk = trunk.Count - 1 - jk;
                    int target = Mathf.Min(Mathf.Clamp(Mathf.RoundToInt(trunk.Count * spanFrac), Mathf.Max(opt.minReachCells + 4, 24), Mathf.Max(28, longMax * 2 / 5)),
                                           Mathf.Max(12, remainingTrunk / 2));
                    if (target < 14) continue;
                    List<int> trib = buildUpstream(start, 1.7f * (added + 1) + DesignHash(seed, a) * 3f, 0.42f, seed + 977 * (a + 1), target);
                    if (trib.Count < Mathf.Max(opt.minReachCells + 2, 14)) continue;
                    int tl = trib.Count - 1;
                    for (int k = 0; k < tl; k++) dir[trib[k]] = DesignStepCode(trib[k], trib[k + 1], resX);
                    dir[trib[tl]] = DesignStepCode(trib[tl], junction, resX);
                    for (int k = 0; k < trib.Count; k++) { used[trib[k]] = true; channel[trib[k]] = true; }
                    added++;
                }
            };

            float worstRiseNorm = 0f; // D45 diag: worst ground rise above the running low along a made course
            System.Func<List<int>, float> pathRise = delegate (List<int> p)
            {
                float lo = float.PositiveInfinity, worst = 0f;
                for (int k = 0; k < p.Count; k++) { float g = ground[p[k]]; if (g < lo) lo = g; else if (g - lo > worst) worst = g - lo; }
                return worst;
            };
            int seaDone = 0, lakeMouthDone = 0, lakeSourceDone = 0, strayDone = 0;
            int seaMaxLen = 0, seaMinLen = int.MaxValue, srcMaxLen = 0, strayMaxLen = 0;
            int riverIndex = 0;
            var work = new List<int>(longMax + 8);

            // --- 1) long rivers from interior heads to the sea or a lake -----------------------------
            rebuildReach(); // D44: reach/minWater look-ahead over the current (unblocked) filled surface
            int seaTries = 0;
            int seaNoPath = 0, seaRejected = 0, seaNoWater = 0;
            int[] headTries = new int[count];
            int maxRounds = 400;
            while ((seaDone < seaShare || lakeMouthDone < lakeMouthShare) && maxRounds-- > 0)
            {
                if (stop != null && stop.StopRequested) return false;
                bool wantSea = seaDone < seaShare;
                // D44: always take the head with the longest monotone course left (ties: highest filled
                // first, since heads is sorted by filled desc). The D43 round-robin over 1768 heads in the
                // central disc wasted 2999 attempts after the one long corridor was used.
                int head = -1, bestReach = longMin - 1;
                for (int k = 0; k < heads.Count; k++)
                {
                    int h = heads[k];
                    if (used[h] || channel[h] || headTries[h] >= 3) continue;
                    if (reach[h] <= bestReach) continue;
                    if (DesignTouches(used, channel, h, -1, -1, resX, resZ)) continue;
                    bestReach = reach[h]; head = h;
                }
                if (head < 0) { seaNoPath++; break; } // no 8+ km monotone course left anywhere
                headTries[head]++;
                seaTries++;
                // D44: vary each big river's length across the 8-12 km window (longMin..longMax), but never
                // ask for more than the reach table proves exists from this head.
                int targetLen = longMin + (int)(DesignHash(riverIndex * 7 + 13, seaTries % 101) * (longMax - longMin + 1));
                if (targetLen > longMax) targetLen = longMax;
                if (targetLen > reach[head]) targetLen = Mathf.Min(longMax, reach[head]);
                float turnMag = 0.0040f + 0.0160f * DesignHash(seaTries + 17, seaTries % 97);
                float turn = (DesignHash(seaTries + 3, seaTries % 53) < 0.5f ? -1f : 1f) * turnMag;
                float phase = 6.283f * DesignHash(seaTries + 9, seaTries % 31);
                float meander = 0.22f + 0.55f * DesignHash(seaTries + 23, seaTries % 71);
                int seed = 64559 + 131 * (riverIndex + 1) + seaTries;
                minWaterLen = targetLen;
                headingDownhill = false;
                forbidBodyId = -1;
                int endW = growDownhill(head, turn, phase, seed, meander, longMax * 2 + 8, false, work);
                minWaterLen = 0;
                int dryLen = work.Count;
                if (endW < 0) { seaNoWater++; continue; }
                bool intoLake = isLake[endW];
                if (intoLake ? lakeMouthDone >= lakeMouthShare : !wantSea) { seaRejected++; continue; }
                if (dryLen < longMin) { seaRejected++; continue; }
                if (dryLen > longMax)
                {
                    work.RemoveRange(0, dryLen - longMax);
                    dryLen = work.Count;
                }
                commit(work, endW);
                float pr = pathRise(work); if (pr > worstRiseNorm) worstRiseNorm = pr;
                addTributaries(work, 9001 + 37 * riverIndex, riverIndex);
                if (dryLen > seaMaxLen) seaMaxLen = dryLen;
                if (dryLen < seaMinLen) seaMinLen = dryLen;
                if (intoLake) lakeMouthDone++; else seaDone++;
                riverIndex++;
                rebuildReach(); // committed cells are now blocked for the next river
            }

            // --- 2) lake-source long rivers (lake pours out, runs to water) -------------------------
            int lakeBodiesTried = 0, lakePoursTried = 0, lakeBodiesSeen = 0;
            if (sourceShare > 0)
            {
                bool[] seen = new bool[count];
                int[] stack = new int[count];
                // D43: also treat the ocean as a water body that a lake-source river can run INTO.
                // Before, only isLake cells counted, so a lake with no second lake downhill had no
                // reachable water at all and the whole lake-source quota (1 big river in 4) made 0.
                var bodies = new List<List<int>>();
                for (int s = 0; s < count; s++)
                {
                    if (!water[s] || seen[s]) continue;
                    var cells = new List<int>();
                    int top = 0; stack[top++] = s; seen[s] = true;
                    while (top > 0)
                    {
                        int c = stack[--top]; cells.Add(c);
                        int x = c % resX, z = c / resX;
                        if (x > 0 && isLake[c - 1] && !seen[c - 1]) { seen[c - 1] = true; stack[top++] = c - 1; }
                        if (x + 1 < resX && isLake[c + 1] && !seen[c + 1]) { seen[c + 1] = true; stack[top++] = c + 1; }
                        if (z > 0 && isLake[c - resX] && !seen[c - resX]) { seen[c - resX] = true; stack[top++] = c - resX; }
                        if (z + 1 < resZ && isLake[c + resX] && !seen[c + resX]) { seen[c + resX] = true; stack[top++] = c + resX; }
                    }
                    if (cells.Count > 0) bodies.Add(cells);
                }
                bodies.Sort((a, b) => b.Count.CompareTo(a.Count));
                lakeBodiesSeen = bodies.Count;
                var bodyOf = new int[count];
                for (int i = 0; i < count; i++) bodyOf[i] = -1;
                for (int b = 0; b < bodies.Count; b++) for (int k = 0; k < bodies[b].Count; k++) bodyOf[bodies[b][k]] = b;
                bodyIdOf = bodyOf; // D44: the walker refuses to enter its own lake body
                rebuildReach();    // D44: reach table over the current routing (after the sea rivers committed)
                int sourcesMade = 0;
                for (int bi = 0; bi < bodies.Count && sourcesMade < sourceShare; bi++)
                {
                    List<int> body = bodies[bi];
                    if (body.Count < 12) continue;
                    if (!isLake[body[0]]) continue; // ocean body: cannot be a lake source
                    lakeBodiesTried++;
                    float level = float.PositiveInfinity;
                    for (int k = 0; k < body.Count; k++) if (filled[body[k]] < level) level = filled[body[k]];
                    // Pour candidates: dry cells touching the lake. A dug lake basin has a rim ABOVE the
                    // lake surface, so require only that the dry neighbour's ground sits within a small
                    // tolerance of the lake level; widen the tolerance on the second scan. Lowest ground first.
                    var pours = new List<int>();
                    for (int pass = 0; pass < 2 && pours.Count == 0; pass++)
                    {
                        float groundTol = pass == 0 ? 0.02f : 0.12f;
                        for (int k = 0; k < body.Count; k++)
                        {
                            int c = body[k];
                            int x = c % resX, z = c / resX;
                            for (int n = 0; n < 8; n++)
                            {
                                int nx = x + DesignNx[n], nz = z + DesignNz[n];
                                if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                                int nb = nz * resX + nx;
                                if (water[nb] || used[nb] || channel[nb] || pours.Contains(nb)) continue;
                                if (ground[nb] > level + groundTol) continue;
                                if (DesignTouches(used, channel, nb, -1, -1, resX, resZ)) continue;
                                pours.Add(nb);
                            }
                        }
                    }
                    pours.Sort((a, b) => { int c = ground[a].CompareTo(ground[b]); return c != 0 ? c : DesignHash(a, bi).CompareTo(DesignHash(b, bi)); });
                    int maxPours = Mathf.Min(pours.Count, 14);
                    bool made = false;
                    for (int pi = 0; pi < maxPours && !made; pi++)
                    {
                        int pour = pours[pi];
                        if (used[pour] || channel[pour] || water[pour]) continue;
                        if (DesignTouches(used, channel, pour, -1, -1, resX, resZ)) continue;
                        if (reach[pour] < longMin) continue; // D44: no 8+ km monotone course leaves this pour
                        lakePoursTried++;
                        for (int trial = 0; trial < 6 && !made; trial++)
                        {
                            if (stop != null && stop.StopRequested) return false;
                            // D44: vary the lake-source river length across the 8-12 km window.
                            int targetLen = longMin + (int)(DesignHash(bi * 11 + pi * 5 + 7, trial * 13 + 3) * (longMax - longMin + 1));
                            if (targetLen > longMax) targetLen = longMax;
                            if (targetLen > reach[pour]) targetLen = Mathf.Min(longMax, reach[pour]);
                            float turnMag = 0.002f + 0.006f * DesignHash(bi + 1 + pi, trial);
                            float turn = (DesignHash(bi + 2 + pi, trial) < 0.5f ? -1f : 1f) * turnMag;
                            float phase = 6.283f * DesignHash(bi + 3 + pi, trial);
                            float meander = 0.10f + 0.26f * DesignHash(bi + 4 + pi, trial);
                            minWaterLen = targetLen;
                            headingDownhill = true; // leave the lake rim going downhill, away from the lake
                            forbidBodyId = bi;
                            int endW = growDownhill(pour, turn, phase, 3307 + 53 * bi + trial * 13 + pi * 7, meander, longMax + 8, false, work);
                            headingDownhill = false;
                            forbidBodyId = -1;
                            minWaterLen = 0;
                            if (endW < 0) continue;
                            if (isLake[endW] && bodyOf[endW] == bi) continue; // returned to its own lake
                            if (work.Count < longMin || work.Count > longMax) continue;
                            commit(work, endW);
                            float pr = pathRise(work); if (pr > worstRiseNorm) worstRiseNorm = pr;
                            if (opt.lakeSourceCells != null && opt.lakeSourceCells.Length >= count) opt.lakeSourceCells[work[0]] = true;
                            addTributaries(work, 5501 + 41 * riverIndex, riverIndex);
                            if (work.Count > srcMaxLen) srcMaxLen = work.Count;
                            sourcesMade++; riverIndex++; made = true;
                            rebuildReach();
                        }
                    }
                    if (made) lakeSourceDone = sourcesMade;
                }
                lakeSourceDone = sourcesMade;
            }

            // --- 3) designed strays: long interior courses that sink inland -------------------------
            if (strayShare > 0)
            {
                int target = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(longMin + 16, longMax, 0.25f)), longMin + 8, longMax);
                int budget = 220;
                for (int k = 0; k < heads.Count * 2 && strayDone < strayShare && budget-- > 0; k++)
                {
                    if (stop != null && stop.StopRequested) return false;
                    int head = heads[(k * 7 + 3) % heads.Count];
                    if (used[head] || channel[head]) continue;
                    if (DesignTouches(used, channel, head, -1, -1, resX, resZ)) continue;
                    if (dist[head] < target * 0.70f) continue; // too close to the coast: the course would reach water
                    float turnMag = 0.003f + 0.007f * DesignHash(k + 5, 11);
                    float turn = (DesignHash(k + 6, 5) < 0.5f ? -1f : 1f) * turnMag;
                    float phase = 6.283f * DesignHash(k + 7, 3);
                    float meander = 0.14f + 0.30f * DesignHash(k + 8, 9);
                    int endW = growDownhill(head, turn, phase, 8209 + 59 * k, meander, target, false, work);
                    if (endW >= 0) continue; // reached water: not a stray
                    if (work.Count < longMin + 8) continue;
                    int last = work[work.Count - 1];
                    if (dist[last] <= 4) continue;
                    commit(work, -1);
                    addTributaries(work, 7001 + 29 * riverIndex, riverIndex);
                    if (work.Count > strayMaxLen) strayMaxLen = work.Count;
                    strayDone++; riverIndex++;
                }
            }

            int total = seaDone + lakeMouthDone + lakeSourceDone + strayDone;
            summary = "designed " + total + " long river(s): sea=" + seaDone + " lakeMouth=" + lakeMouthDone + " lakeSource=" + lakeSourceDone +
                      " stray=" + strayDone + " (want sea=" + seaShare + " lakeMouth=" + lakeMouthShare + " lakeSource=" + sourceShare + " stray=" + strayShare +
                      ", len " + (longMin * mpp / 1000f).ToString("0.0") + "-" + (longMax * mpp / 1000f).ToString("0.0") + " km, made " +
                      (seaDone > 0 ? ((seaMinLen * mpp / 1000f).ToString("0.0") + "-" + (seaMaxLen * mpp / 1000f).ToString("0.0")) : "-") + " sea, " +
                      (lakeSourceDone > 0 ? (srcMaxLen * mpp / 1000f).ToString("0.0") : "-") + " lakeSrc, " +
                      (strayDone > 0 ? (strayMaxLen * mpp / 1000f).ToString("0.0") : "-") + " stray km, heads=" + heads.Count +
                      " islandR=" + (islandRadiusCells * mpp / 1000f).ToString("0.0") + " km, seaSkip noPath=" + seaNoPath + " rej=" + seaRejected + " noEnd=" + seaNoWater +
                      ", lake bodies=" + lakeBodiesSeen + " tried=" + lakeBodiesTried + " pours=" + lakePoursTried + ", maxRiseM=" + (worstRiseNorm * worldHeightM).ToString("0.0") + ")";
            if (total <= 0) { summary = "bail: no course reached water (sea=" + seaDone + " lakeMouth=" + lakeMouthDone + " lakeSource=" + lakeSourceDone + " stray=" + strayDone + " heads=" + heads.Count + " want sea=" + seaShare + " src=" + sourceShare + ")"; return false; }
            outDir = dir;
            outChannel = channel;
            outAccum = Hydrology.FlowAccumulation(dir, resX, resZ, null, null);
            return true;
        }
    }
}
