// -----------------------------------------------------------------------------
//  Universe Creator - Module 1: Terrain Core
//
//  File:    RiverNetworkExtractor.Families.cs
//  Purpose: Keep the drainage FAMILIES that read as rivers on a map.
//
//  WHY THIS FILE EXISTS (GWTS D38, 2026-12-21)
//  -------------------------------------------
//  Extract() answers "where may a channel exist" with the Montgomery-Dietrich
//  law. On a real heightfield that answer includes hundreds of short hillside
//  rills, so a large world drew as scattered slivers instead of a handful of long
//  trunk rivers joined by branching tributaries. This pass sits after extraction
//  and walks the reach tree:
//
//    trunk  - the longest drainage trees that end at the sea or a lake; their
//             main stem is followed from the mouth upstream, always taking the
//             largest tributary at each confluence.
//    river  - the side branches entering that main stem, ranked by upstream
//             length, each followed upstream along its own main stem.
//    stream - the branches entering a side river, ranked the same way.
//
//  D39 (GWTS owner requirement, 2026-12-21): THE QUOTA OF EVERY SEVEN FAMILIES
//  -------------------------------------------------------------------------
//  In every 25 km2 the owner wants about seven river families: two that drain to
//  LAKES, four (or so) that reach the SEA, and one STRAY (endorheic) river that
//  starts in the hills and sinks inland without ever reaching sea or lake.
//  Every trunk that reaches water builds a small DELTA: distributary branches
//  fork off near its mouth and find the water on their own. The per-world counts
//  come from the node (world area / reference area); this file turns them into
//  mouths, strays and distributaries on the same solve lattice.
//
//  Branch heads are kept apart by `headSeparationMetres` so a trunk is not
//  crowded by parallel neighbours (trunks at full separation, side rivers and
//  streams much closer, because they are children of the same basin). Everything
//  not admitted is dropped, which is what removes stray fragments and dots. Lake
//  outflow routes are protected so a lake's spill is never severed from the carve.
//
//  With `trunkCount == 0` this file does nothing: direct callers and the
//  absolute-value reference tests keep the original extraction untouched.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    public static partial class RiverNetworkExtractor
    {
        /// <summary>Deterministic 0..1 hash for the small jitter used by delta distributary walks.</summary>
        private static float FamilyHash01(int x, int y)
        {
            uint h = unchecked((uint)x * 73856093u ^ (uint)y * 19349663u);
            h ^= h >> 13; h *= 0x5bd1e995u; h ^= h >> 15;
            return (h & 0xFFFFFFu) / 16777216f;
        }

        /// <summary>
        /// Filters an extracted network down to <see cref="RiverNetworkOptions.trunkCount"/>
        /// river families, splitting them by mouth type (lake / sea / stray) and adding
        /// delta distributaries when asked. Returns the input unchanged when selection is
        /// off or nothing can be selected; never returns null for a non-null network.
        /// </summary>
        public static RiverNetwork SelectFamilies(RiverNetwork net, WorldDrainage wd, RiverNetworkOptions opt,
                                                  bool[] channel, bool[] waterCells, bool[] lakeChannel, StopToken stop)
        {
            if (net == null || net.reaches == null || net.reaches.Count == 0) return net;
            if (opt.trunkCount <= 0) return net;
            if (wd == null || wd.height == null) return net;

            int n = net.reaches.Count;
            int resX = wd.resX, resZ = wd.resZ;
            int count = resX * resZ;
            if (count <= 0 || n > count) return net;
            Vector2 pix = wd.height.PixelSize;
            float mppX = Mathf.Max(1e-3f, pix.x);
            float mppZ = Mathf.Max(1e-3f, pix.y);
            float cellArea = wd.cellArea > 1e-6f ? wd.cellArea : Mathf.Max(1e-6f, mppX * mppZ);
            float worldHeightM = wd.height.worldHeight > 1e-3f ? wd.height.worldHeight : 1f;
            float runoff = Mathf.Max(0f, opt.runoffMetresPerSecond);
            float beltMul = Mathf.Max(1f, opt.floodplainWidthMultiple);
            bool[] lake = opt.lakeCells != null && opt.lakeCells.Length >= count ? opt.lakeCells : null;
            bool haveWater = waterCells != null && waterCells.Length >= count;
            float[] ground = wd.height.arr;

            int[] down = new int[n];
            bool[] lakeLinked = new bool[n]; // D44: down[r] goes THROUGH a lake (r ends in the lake, down[r] starts at its spill)
            for (int r = 0; r < n; r++)
            {
                down[r] = -1;
                int d = net.reaches[r].downstream;
                if (d >= 0 && d < n && d != r) down[r] = d;
            }
            bool[] sourceCell = opt.lakeSourceCells != null && opt.lakeSourceCells.Length >= count ? opt.lakeSourceCells : null;

            // D41 (owner rule: a river enters a lake and leaves it at the lake's outlet - the lake is a
            // link in the river, not its end). Link every reach that ends in a lake to the reach that
            // starts at that lake's spill point (its selected outflow). The raw network was cut at every
            // lake (water is never channel), so without this link a world of lakes only held trees of
            // 1-2 km; with it a main stem runs continuously from the hills, through its lakes, to the sea.
            if (lake != null && sourceCell != null && lakeChannel != null)
            {
                int linkedLakeMouths = 0;
                int[] lakeBody = new int[count];
                int[] stack = new int[count];
                int bodies = 0;
                for (int start = 0; start < count; start++)
                {
                    if (stop != null && (start & 8191) == 0 && stop.StopRequested) return net;
                    if (!lake[start] || lakeBody[start] != 0) continue;
                    bodies++;
                    int top = 0;
                    stack[top++] = start; lakeBody[start] = bodies;
                    while (top > 0)
                    {
                        int i = stack[--top];
                        int x = i % resX, z = i / resX;
                        if (x > 0) { int nb = i - 1; if (lake[nb] && lakeBody[nb] == 0) { lakeBody[nb] = bodies; stack[top++] = nb; } }
                        if (x < resX - 1) { int nb = i + 1; if (lake[nb] && lakeBody[nb] == 0) { lakeBody[nb] = bodies; stack[top++] = nb; } }
                        if (z > 0) { int nb = i - resX; if (lake[nb] && lakeBody[nb] == 0) { lakeBody[nb] = bodies; stack[top++] = nb; } }
                        if (z < resZ - 1) { int nb = i + resX; if (lake[nb] && lakeBody[nb] == 0) { lakeBody[nb] = bodies; stack[top++] = nb; } }
                    }
                }
                if (bodies > 0)
                {
                    int[] cellReach = new int[count];
                    for (int i = 0; i < count; i++) cellReach[i] = -1;
                    for (int r = 0; r < n; r++)
                    {
                        List<int> cells = net.reaches[r].cells;
                        for (int k = 0; k < cells.Count; k++)
                        {
                            int c = cells[k];
                            if (c >= 0 && c < count && cellReach[c] < 0) cellReach[c] = r;
                        }
                    }
                    int[] bodySpillReach = new int[bodies + 1];
                    for (int b = 0; b <= bodies; b++) bodySpillReach[b] = -1;
                    for (int c = 0; c < count; c++)
                    {
                        if (!sourceCell[c]) continue;
                        int sr = cellReach[c];
                        if (sr < 0)
                        {
                            int d = Hydrology.DownstreamCell(wd.dir, c, resX, resZ);
                            if (d >= 0 && d < count && !lake[d]) sr = cellReach[d];
                        }
                        if (sr < 0) continue;
                        // Which lake feeds this spill? The lake cell(s) that route into the source cell.
                        // D41: on a dug lake basin the spill may be the lake's POUR POINT (the lowest dry
                        // rim cell at the flat lake level) rather than a cell whose routing direction
                        // leaves the lake, so accept an adjacent lake cell of the spill cell even when its
                        // ground-routed direction points back into the basin.
                        int x = c % resX, z = c / resX;
                        bool routedIn = false, anyAdjacent = false;
                        for (int dz = -1; dz <= 1; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            int nx = x + dx, nz = z + dz;
                            if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                            int nb = nz * resX + nx;
                            if (!lake[nb] || lakeBody[nb] <= 0) continue;
                            anyAdjacent = true;
                            if (Hydrology.DownstreamCell(wd.dir, nb, resX, resZ) == c)
                            {
                                bodySpillReach[lakeBody[nb]] = sr;
                                routedIn = true;
                            }
                        }
                        if (!routedIn && anyAdjacent)
                        {
                            for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dz == 0) continue;
                                int nx = x + dx, nz = z + dz;
                                if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                                int nb = nz * resX + nx;
                                if (!lake[nb] || lakeBody[nb] <= 0) continue;
                                if (bodySpillReach[lakeBody[nb]] < 0) bodySpillReach[lakeBody[nb]] = sr;
                            }
                        }
                    }
                    for (int r = 0; r < n; r++)
                    {
                        if (down[r] >= 0) continue;
                        RiverReach rr = net.reaches[r];
                        if (rr.end != RiverReachEnd.Water || rr.cells.Count == 0) continue;
                        int last = rr.cells[rr.cells.Count - 1];
                        if (last < 0 || last >= count || lakeBody[last] <= 0) continue;
                        int sr = bodySpillReach[lakeBody[last]];
                        if (sr < 0 || sr == r) continue;
                        // Guard against a cycle: the spill reach must not drain back into r.
                        int cur = sr, guard = 0;
                        bool cycle = false;
                        while (cur >= 0 && guard++ <= n) { if (cur == r) { cycle = true; break; } cur = down[cur]; }
                        if (!cycle) { down[r] = sr; lakeLinked[r] = true; linkedLakeMouths++; }
                    }
                }
                net.rawLinkedLakeMouths = linkedLakeMouths;
            }

            int[] firstChild = new int[n];
            int[] nextSibling = new int[n];
            int[] childCount = new int[n];
            for (int r = 0; r < n; r++) { firstChild[r] = -1; nextSibling[r] = -1; childCount[r] = 0; }
            for (int r = 0; r < n; r++)
            {
                int d = down[r];
                if (d >= 0 && d < n && d != r)
                {
                    nextSibling[r] = firstChild[d];
                    firstChild[d] = r;
                    childCount[d]++;
                }
            }

            // Upstream length (cells) and largest outlet area of every reach's subtree.
            // Kahn from the leaves: a reach is ready once all its children have folded in.
            float[] upLen = new float[n];
            float[] upArea = new float[n];
            int[] rem = new int[n];
            int[] queue = new int[n];
            // D41: stemLen[r] = longest single path (cells) from any head to the outlet of reach r.
            // The main stem must follow the LONGEST path, not the bushiest subtree: a wide fan of
            // short feeders has a larger total (upLen) but no long river in it.
            float[] stemLen = new float[n];
            float[] childStem = new float[n];
            int qh = 0, qt = 0;
            for (int r = 0; r < n; r++)
            {
                upLen[r] = net.reaches[r].cells.Count;
                upArea[r] = net.reaches[r].outletAreaM2;
                rem[r] = childCount[r];
                if (rem[r] == 0) queue[qt++] = r;
            }
            while (qh < qt)
            {
                int r = queue[qh++];
                stemLen[r] = net.reaches[r].cells.Count + childStem[r];
                int d = down[r];
                if (d < 0) continue;
                upLen[d] += upLen[r];
                if (upArea[r] > upArea[d]) upArea[d] = upArea[r];
                if (stemLen[r] > childStem[d]) childStem[d] = stemLen[r];
                if (--rem[d] == 0) queue[qt++] = d;
            }

            bool[] selected = new bool[n];
            List<Vector2> admittedHeads = new List<Vector2>(256);
            float sep = Mathf.Max(0f, opt.headSeparationMetres);
            float sepTrunk = sep;
            float sepSide = sep * 0.45f;
            float sepStream = sep * 0.15f;

            // True when a branch head is far enough from every already-admitted head.
            // A non-positive separation accepts everything (opt-out).
            System.Func<int, float, bool> admitHead = delegate (int cell, float minSep)
            {
                if (minSep <= 0f) return true;
                float x = (cell % resX) * mppX, z = (cell / resX) * mppZ;
                float s2 = minSep * minSep;
                for (int k = 0; k < admittedHeads.Count; k++)
                {
                    float dx = admittedHeads[k].x - x, dz = admittedHeads[k].y - z;
                    if (dx * dx + dz * dz < s2) return false;
                }
                admittedHeads.Add(new Vector2(x, z));
                return true;
            };

            // Walk a branch upstream along its largest tributary. Fills `chain` with the
            // reaches of the stem (downstream first) and `others` with the side branches
            // hanging off it.
            List<int> chain = new List<int>(32);
            List<int> others = new List<int>(32);
            System.Action<int> gatherChain = delegate (int root)
            {
                chain.Clear(); others.Clear();
                int cur = root, guard = 0;
                while (cur >= 0 && guard++ <= n)
                {
                    chain.Add(cur);
                    int best = -1, c = firstChild[cur];
                    while (c >= 0)
                    {
                        if (best < 0 || stemLen[c] > stemLen[best]) best = c;
                        c = nextSibling[c];
                    }
                    c = firstChild[cur];
                    while (c >= 0)
                    {
                        if (c != best) others.Add(c);
                        c = nextSibling[c];
                    }
                    cur = best;
                }
            };

            // Rank lists by upstream tree length, descending.
            System.Comparison<int> byTreeLength = delegate (int a, int b)
            {
                int cmp = stemLen[b].CompareTo(stemLen[a]);
                return cmp != 0 ? cmp : a.CompareTo(b);
            };

            // 1) Classify terminals: mouths at lakes, mouths at the sea, everything else.
            List<int> lakeTerms = new List<int>(32);
            List<int> oceanTerms = new List<int>(32);
            List<int> otherTerms = new List<int>(16);
            int rawWaterTerms = 0, rawSinkTerms = 0;
            for (int r = 0; r < n; r++)
            {
                if (down[r] >= 0) continue;
                RiverReach rr = net.reaches[r];
                if (rr.end == RiverReachEnd.Water)
                {
                    rawWaterTerms++;
                    int last = rr.cells.Count > 0 ? rr.cells[rr.cells.Count - 1] : -1;
                    bool lakeMouth = lake != null && last >= 0 && last < count && lake[last];
                    if (lakeMouth) lakeTerms.Add(r); else oceanTerms.Add(r);
                }
                else
                {
                    rawSinkTerms++;
                    otherTerms.Add(r);
                }
            }
            if (rawWaterTerms == 0)
                for (int k = 0; k < otherTerms.Count; k++) oceanTerms.Add(otherTerms[k]);
            lakeTerms.Sort(byTreeLength);
            oceanTerms.Sort(byTreeLength);
            otherTerms.Sort(byTreeLength);

            // D41: always report the raw tree's mouths and its longest main stem, even when nothing is
            // selected afterwards (so the console shows WHY long selection found or missed stems).
            {
                int longestStemCells = 0;
                for (int pass = 0; pass < 3; pass++)
                {
                    List<int> terms = pass == 0 ? lakeTerms : (pass == 1 ? oceanTerms : otherTerms);
                    for (int t = 0; t < terms.Count; t++)
                    {
                        gatherChain(terms[t]);
                        int acc = 0;
                        for (int k = 0; k < chain.Count; k++) acc += net.reaches[chain[k]].cells.Count;
                        if (acc > longestStemCells) longestStemCells = acc;
                    }
                }
                net.rawWaterTerminals = rawWaterTerms;
                net.rawSinkTerminals = rawSinkTerms;
                net.rawLongestStemM = longestStemCells * mppX;
            }

            // D41 (owner equation, 2026-12-21): the river count follows the 5 x 5 km = 9 rivers
            // reference: one river family per 25/9 km2. Of every nine families one is a BIG (long)
            // main river -> one long river per 25 km2 (1 on 5 km, 16 on 20 km). Of the big rivers one
            // in nine has its SOURCE in a lake (lake-mouth, a lake is the source of that river), one
            // in nine is an endorheic stray, and the rest reach the sea (lake-spill trees preferred).
            int trunksWanted = Mathf.Clamp(opt.trunkCount, 1, 512);
            int sideWanted = Mathf.Clamp(opt.sideRiversPerTrunk, 0, 64);
            int streamWanted = Mathf.Clamp(opt.streamsPerRiver, 0, 64);
            int straysWanted = Mathf.Clamp(opt.strayRiverCount, 0, Mathf.Max(0, trunksWanted - 1));
            int waterGoal = trunksWanted - straysWanted;
            int lakeGoal = Mathf.Clamp(opt.lakeTrunkTarget, 0, waterGoal);
            int trunksKept = 0, riversKept = 0, streamsKept = 0;
            int lakeKept = 0, oceanKept = 0, straysKept = 0;

            List<int> trunkSides = new List<int>(32);
            List<int> branchStreams = new List<int>(32);
            // Per water trunk: the main stem in flow order (upstream first; last cell = water mouth cell).
            List<List<int>> stems = new List<List<int>>(128);
            List<int> stemKind = new List<int>(128); // D42: 2 = long main river, 1 = short trunk
            int currentKind = 1;

            // GWTS D41: role constants for RiverReach.familyRole.
            // 0 = unset (RoleNone, the default), 1 trunk, 2 long main river, 3 side river,
            // 4 stream, 5 delta distributary, 6 endorheic stray.
            const int RoleTrunk = 1, RoleLongTrunk = 2, RoleSide = 3, RoleStream = 4, RoleDelta = 5, RoleStray = 6;
            int[] roleArr = new int[n];

            // Main stem of one selected trunk in flow order (upstream first; last cell = mouth cell).
            System.Func<int, List<int>> buildStem = delegate (int terminal)
            {
                List<int> body = new List<int>(128);
                int cur = terminal, guard = 0;
                while (cur >= 0 && guard++ <= n)
                {
                    List<int> cells = net.reaches[cur].cells;
                    for (int j = 0; j < cells.Count; j++)
                    {
                        int c = cells[j];
                        if (body.Count > 0 && body[body.Count - 1] == c) continue;
                        body.Add(c);
                    }
                    int best = -1, c2 = firstChild[cur];
                    while (c2 >= 0)
                    {
                        if (best < 0 || stemLen[c2] > stemLen[best]) best = c2;
                        c2 = nextSibling[c2];
                    }
                    cur = best;
                }
                return body;
            };

            // Selects one trunk from `terminal` with its side rivers and streams.
            // D41: returns the main stem length in solve cells (0 = nothing selected). sideCap/streamCap
            // let a long main river carry a richer branching network than a short one.
            System.Func<int, int, int, int> selectTrunkCore = delegate (int terminal, int sideCap, int streamCap)
            {
                gatherChain(terminal);
                if (chain.Count == 0) return 0;
                trunkSides.Clear();
                for (int k = 0; k < chain.Count; k++) { selected[chain[k]] = true; roleArr[chain[k]] = RoleTrunk; }
                for (int k = 0; k < others.Count; k++) trunkSides.Add(others[k]);
                admitHead(net.reaches[chain[chain.Count - 1]].cells[0], sepTrunk);
                trunksKept++;

                // Main stem cells, upstream first, without repeating junction cells.
                List<int> stem = new List<int>(128);
                for (int k = chain.Count - 1; k >= 0; k--)
                {
                    List<int> cells = net.reaches[chain[k]].cells;
                    for (int j = 0; j < cells.Count; j++)
                    {
                        int c = cells[j];
                        if (stem.Count > 0 && stem[stem.Count - 1] == c) continue;
                        stem.Add(c);
                    }
                }
                stems.Add(stem);
                stemKind.Add(currentKind);

                // Side rivers entering the trunk's main stem.
                trunkSides.Sort(byTreeLength);
                int sidesAdmitted = 0;
                for (int s = 0; s < trunkSides.Count && sidesAdmitted < sideCap; s++)
                {
                    if (stop != null && stop.StopRequested) return 0;
                    gatherChain(trunkSides[s]);
                    if (chain.Count == 0) continue;
                    int sideHead = net.reaches[chain[chain.Count - 1]].cells[0];
                    if (!admitHead(sideHead, sepSide)) continue;
                    for (int k = 0; k < chain.Count; k++) { selected[chain[k]] = true; roleArr[chain[k]] = RoleSide; }
                    sidesAdmitted++;
                    riversKept++;

                    // Streams entering this side river.
                    branchStreams.Clear();
                    for (int k = 0; k < others.Count; k++) branchStreams.Add(others[k]);
                    branchStreams.Sort(byTreeLength);
                    int streamsAdmitted = 0;
                    for (int st = 0; st < branchStreams.Count && streamsAdmitted < streamCap; st++)
                    {
                        gatherChain(branchStreams[st]);
                        if (chain.Count == 0) continue;
                        int streamHead = net.reaches[chain[chain.Count - 1]].cells[0];
                        if (!admitHead(streamHead, sepStream)) continue;
                        for (int k = 0; k < chain.Count; k++) { selected[chain[k]] = true; roleArr[chain[k]] = RoleStream; }
                        streamsAdmitted++;
                        streamsKept++;
                    }
                }
                return stem.Count;
            };

            System.Func<int, int> selectTrunk = delegate (int terminal)
            {
                return selectTrunkCore(terminal, sideWanted, streamWanted);
            };

            // -----------------------------------------------------------------
            // D41: LONG MAIN RIVERS FIRST.
            //
            // The owner's rule: a 20 km world needs about TEN long main rivers,
            // each 8-10 km long (0.40-0.50 of the world span), and the count scales
            // with the world (one long river per ~40 km2, so a 5 x 5 km world grows
            // about one). They are the longest drainage trees that end at a LAKE or
            // the SEA; of every seven long rivers two drain into a lake, four reach
            // the sea and one is a stray that sinks inland. A lake-source (spill)
            // tree is preferred for the sea share, so a lake that spills becomes the
            // source of a long river. Every long tree is cut to longMaxCells at its
            // head (spring fade in the carve) and keeps its branching side rivers
            // and streams; only long water-reaching trunks build delta distributaries.
            // -----------------------------------------------------------------
            int[] cutLen = new int[n];          // -1 = not a cut stray root; else cells kept of that reach (from its HEAD)
            for (int r = 0; r < n; r++) cutLen[r] = -1;
            bool[] strayReach = new bool[n];
            int longWanted = Mathf.Clamp(opt.longTrunkCount, 0, 512);
            int longMinCells = opt.longMinCells > 0 ? opt.longMinCells : 1;
            int longMaxCells = opt.longMaxCells > 0 ? opt.longMaxCells : int.MaxValue;
            int[] cutHeadLen = new int[n];       // -1 = not head-trimmed; else cells kept of that head reach
            for (int r = 0; r < n; r++) cutHeadLen[r] = -1;
            bool[] longReach = new bool[n];
            int longWantedStrays = 0, longWantedLake = 0, longWantedSea = 0;
            if (longWanted > 0)
            {
                // 1 in 9 lake-mouth (lake source), 1 in 9 stray, the rest sea-mouth. The lake share is at
                // least 1 whenever there is a single long river (5 x 5 km world: 1 big river out of 9).
                // D42 (owner 2026-12-22): the BIG rivers use the long-river split, not the per-9 small-river
                // quota: 1 of 4 lake (the design pass lays the lake-SOURCE river), 3 of 4 ocean-mouth.
                longWantedSea = longWanted;
                longWantedLake = longWanted >= 4 ? Mathf.Max(1, longWanted / 4) : 0;
                longWantedStrays = 0;
                if (longWantedLake > longWanted) longWantedLake = longWanted;
                longWantedSea = longWanted - longWantedLake - longWantedStrays;
            }
            // Lake-linked long trees: those whose source is a lake (a lake spill tree, `sourceCell`
            // at the head of the main stem) and those whose mouth is on a lake. D41 owner rule: one
            // long river in nine has its SOURCE in a lake, so lake-source trees are preferred for the
            // lake share; lake-mouth trees fill any remaining lake slots. The rest are sea trees.
            List<int> longLakePool = new List<int>(64);
            List<int> longLakeSpill = new List<int>(16);
            List<int> longSeaPool = new List<int>(64);
            List<int> longSeaSpill = new List<int>(16);
            if (longWanted > 0)
            {
                for (int t = 0; t < lakeTerms.Count; t++)
                {
                    int term = lakeTerms[t];
                    bool spilled = false;
                    if (sourceCell != null)
                    {
                        int cur = term, guard = 0;
                        while (cur >= 0 && guard++ <= n)
                        {
                            List<int> cc = net.reaches[cur].cells;
                            if (cc.Count > 0 && sourceCell[cc[0]]) { spilled = true; break; }
                            int best = -1, c2 = firstChild[cur];
                            while (c2 >= 0)
                            {
                                if (best < 0 || stemLen[c2] > stemLen[best]) best = c2;
                                c2 = nextSibling[c2];
                            }
                            cur = best;
                        }
                    }
                    if (spilled) longLakeSpill.Add(term);
                    longLakePool.Add(term);
                }
                for (int t = 0; t < oceanTerms.Count; t++)
                {
                    int term = oceanTerms[t];
                    bool spilled = false;
                    if (sourceCell != null)
                    {
                        int cur = term, guard = 0;
                        while (cur >= 0 && guard++ <= n)
                        {
                            List<int> cc = net.reaches[cur].cells;
                            if (cc.Count > 0 && sourceCell[cc[0]]) { spilled = true; break; }
                            int best = -1, c2 = firstChild[cur];
                            while (c2 >= 0)
                            {
                                if (best < 0 || stemLen[c2] > stemLen[best]) best = c2;
                                c2 = nextSibling[c2];
                            }
                            cur = best;
                        }
                    }
                    if (spilled)
                    {
                        longSeaSpill.Add(term);
                        longLakeSpill.Add(term);
                        longLakePool.Add(term);
                    }
                    else longSeaPool.Add(term);
                }
                net.rawSpillTrees = longSeaSpill.Count;
                longLakePool.Sort(byTreeLength);
                longLakeSpill.Sort(byTreeLength);
                longSeaPool.Sort(byTreeLength);
                longSeaSpill.Sort(byTreeLength);
            }
            int longLakeKept = 0, longLakeSourceKept = 0, longSeaKept = 0, longStraysKept = 0;
            longMinCells = Mathf.Min(longMinCells, longMaxCells);
            float minLongM = longMinCells * mppX;

            // D42 (owner 2026-12-22): trim an over-long long river by its TOTAL chain length, so every long main
            // river ends up at the cap (12 km on 20 km) rather than leaving an 8 km natural tree unextended while
            // a 20 km tree is cut to 12 km. Both bounds are span fractions from the node, so this adapts to world size.
            System.Func<int, List<int>, int> trimHead = delegate (int terminal, List<int> chainList)
            {
                int tailCells = net.reaches[terminal].cells.Count;
                if (tailCells >= longMaxCells)
                {
                    cutHeadLen[terminal] = longMaxCells; // the mouth reach alone is over the cap
                    return 0;
                }
                int acc = 0, cutK = -1, cutM = -1;
                for (int k = 0; k < chainList.Count; k++)
                {
                    int len = net.reaches[chainList[k]].cells.Count;
                    if (acc + len >= longMaxCells)
                    {
                        cutK = k;
                        cutM = Mathf.Clamp(longMaxCells - acc, 1, len - 1);
                        break;
                    }
                    acc += len;
                }
                if (cutK < 0 || cutM < 1) return -1;
                cutHeadLen[chainList[cutK]] = cutM;
                return cutK;
            };

            // A long stray: the UPSTREAM part of a long water tree (or an inland tree), cut off inland so
            // its trench starts in the hills and sinks into the ground before any water.
            System.Func<int, bool> selectLongStray = delegate (int terminal)
            {
                gatherChain(terminal);
                if (chain.Count == 0) return false;
                List<int> full = chain; // downstream first
                int total = 0;
                for (int k = 0; k < full.Count; k++) total += net.reaches[full[k]].cells.Count;
                if (total <= Mathf.Min(longMaxCells, longMinCells) + 2) return false;
                int keepCells = Mathf.Min(longMaxCells, total - Mathf.Max(net.reaches[terminal].cells.Count, 1));
                if (keepCells <= 2) return false;
                // Upstream-first walk: accumulate cells from the head, find the reach where keepCells ends.
                int acc = 0, cutK = -1, cutM = -1;
                for (int k = full.Count - 1; k >= 0; k--)
                {
                    int len = net.reaches[full[k]].cells.Count;
                    if (acc + len >= keepCells)
                    {
                        cutK = k;
                        cutM = Mathf.Clamp(keepCells - acc, 1, len - 1);
                        break;
                    }
                    acc += len;
                }
                if (cutK < 0 || cutM < 1) return false;
                for (int k = cutK; k < full.Count; k++)
                {
                    selected[full[k]] = true;
                    strayReach[full[k]] = true;
                }
                cutLen[full[cutK]] = cutM;
                trunksKept++; // D42: a stray consumes one of the trunk slots
                return true;
            };

            // Helper: is this tree's main stem long enough?
            System.Func<int, List<int>, float, bool> stemLongEnough = delegate (int terminal, List<int> chainList, float minCells)
            {
                int stemCells = 0;
                for (int k = 0; k < chainList.Count; k++)
                {
                    int id2 = chainList[k];
                    int best = -1, c2 = firstChild[id2];
                    while (c2 >= 0)
                    {
                        if (best < 0 || stemLen[c2] > stemLen[best]) best = c2;
                        c2 = nextSibling[c2];
                    }
                    stemCells += net.reaches[id2].cells.Count;
                }
                return stemCells >= minCells;
            };

            // D41: picks one terminal as a long main river: gathers its chain, trims an over-long head
            // to longMaxCells, selects trunk + side rivers + streams, and tags the kept stem as long.
            // D42 (owner 2026-12-22): a BIG river carries a richer branching network than a small one:
            // Long Side Rivers side rivers, each with Long Streams Per River streams.
            int longSideWanted = Mathf.Clamp(opt.longSideRiversPerTrunk > 0 ? opt.longSideRiversPerTrunk : sideWanted, 0, 64);
            int longStreamWanted = Mathf.Clamp(opt.longStreamsPerRiver > 0 ? opt.longStreamsPerRiver : streamWanted, 0, 64);
            System.Action<int> takeLong = delegate (int terminal)
            {
                gatherChain(terminal);
                if (chain.Count == 0) return;
                // chain is DOWNSTREAM-first (chain[0] = mouth reach). trimHead returns the index of the
                // reach where the cap falls; reaches below it (mouth side) stay selected, reaches above
                // it (head side) are dropped so the river keeps its mouth and its 10 km length.
                List<int> chainCopy = new List<int>(chain);
                int cutK = trimHead(terminal, chainCopy);
                currentKind = 2;
                selectTrunkCore(terminal, longSideWanted, longStreamWanted);
                currentKind = 1;
                if (cutK >= 0) for (int k = cutK + 1; k < chainCopy.Count; k++) selected[chainCopy[k]] = false;
                int longLast = cutK >= 0 ? cutK : chainCopy.Count - 1;
                for (int k = 0; k <= longLast; k++) longReach[chainCopy[k]] = true;
            };

            // D41: long main rivers first, mouth quota 2 lake / 4 sea / 1 stray per 7 long rivers.
            // Pass 0 accepts only stems of longMinCells or more (the 8 km class). If the raw network
            // cannot supply that many, pass 1 tops the quota up with the longest remaining water trees
            // so the world always gets its count of long main rivers instead of falling back to a
            // scatter of short trunks.
            if (longWanted > 0)
            {
                float longMin = longMinCells;
                // 1) lake long rivers: D41 owner rule - the lake share is FIRST filled from trees whose
                //    SOURCE is a lake (lake spill trees, inland or sea-mouth), then from lake-mouth trees.
                for (int pass = 0; pass < 4 && longLakeKept < longWantedLake; pass++)
                {
                    List<int> pool = pass < 2 ? longLakeSpill : longLakePool;
                    float need = (pass & 1) == 0 ? longMin : 4f;
                    for (int t = 0; t < pool.Count && longLakeKept < longWantedLake; t++)
                    {
                        if (stop != null && stop.StopRequested) return net;
                        int terminal = pool[t];
                        if (selected[terminal]) continue;
                        gatherChain(terminal);
                        if (!stemLongEnough(terminal, chain, need)) continue;
                        bool sourceInLake = false;
                        if (sourceCell != null && chain.Count > 0)
                        {
                            int topReach = chain[chain.Count - 1];
                            List<int> topCells = net.reaches[topReach].cells;
                            sourceInLake = topCells.Count > 0 && sourceCell[topCells[0]];
                        }
                        takeLong(terminal);
                        longLakeKept++;
                        if (sourceInLake) longLakeSourceKept++;
                    }
                }
                // 2) sea-mouth long rivers: lake-source (spill) trees first, then the longest sea trees
                for (int pass = 0; pass < 4 && longSeaKept < longWantedSea; pass++)
                {
                    List<int> pool = (pass & 1) == 0 ? longSeaSpill : longSeaPool;
                    float need = pass < 2 ? longMin : 4f;
                    for (int t = 0; t < pool.Count && longSeaKept < longWantedSea; t++)
                    {
                        if (stop != null && stop.StopRequested) return net;
                        int terminal = pool[t];
                        if (selected[terminal]) continue;
                        gatherChain(terminal);
                        if (!stemLongEnough(terminal, chain, need)) continue;
                        takeLong(terminal);
                        longSeaKept++;
                    }
                }
                // 2b) if one mouth pool fell short, top the water share up from the other.
                int waterLongGoal = longWantedLake + longWantedSea;
                if (longLakeKept + longSeaKept < waterLongGoal)
                {
                    for (int t = 0; t < oceanTerms.Count && longLakeKept + longSeaKept < waterLongGoal; t++)
                    {
                        int terminal = oceanTerms[t];
                        if (selected[terminal]) continue;
                        gatherChain(terminal);
                        if (!stemLongEnough(terminal, chain, 4f)) continue;
                        takeLong(terminal); longSeaKept++;
                    }
                    for (int t = 0; t < lakeTerms.Count && longLakeKept + longSeaKept < waterLongGoal; t++)
                    {
                        int terminal = lakeTerms[t];
                        if (selected[terminal]) continue;
                        gatherChain(terminal);
                        if (!stemLongEnough(terminal, chain, 4f)) continue;
                        takeLong(terminal); longLakeKept++;
                    }
                }
                // 3) long strays: the upstream part of the longest remaining water-ending trees (or the
                //    longest inland trees), cut off inland so the trench starts in the hills and sinks
                //    into the ground before any water is reached.
                if (longWantedStrays > 0)
                {
                    List<int> strayPool = new List<int>(128);
                    // First: the upstream part of the LONGEST remaining trees (they end at water, so the
                    // stray is guaranteed to sit in real hills); then inland-ending terminals.
                    for (int r = 0; r < n; r++)
                        if (down[r] < 0 && !selected[r] && net.reaches[r].cells.Count > 0) strayPool.Add(r);
                    strayPool.Sort(byTreeLength);
                    for (int t = 0; t < strayPool.Count && longStraysKept < longWantedStrays; t++)
                    {
                        if (stop != null && stop.StopRequested) return net;
                        int terminal = strayPool[t];
                        if (selected[terminal]) continue;
                        if (selectLongStray(terminal)) longStraysKept++;
                    }
                    // Long strays count toward the stray trunks; nothing else to do here.
                }
                // Drop side rivers and streams that hung off a head-trimmed reach: they would otherwise
                // survive as short fragments with no downstream trunk (D41 no-stray-fragments rule).
                for (int sweep = 0; sweep < 64; sweep++)
                {
                    bool dropped = false;
                    for (int r = 0; r < n; r++)
                    {
                        if (!selected[r] || strayReach[r] || longReach[r]) continue;
                        int d = down[r];
                        if (d >= 0 && d < n && !selected[d]) { selected[r] = false; dropped = true; }
                    }
                    if (!dropped) break;
                }
            }
            // 2) D42 (owner 2026-12-22): SMALL RIVER TRUNKS. The owner's base math: 9 rivers per 25 km2
            //    (144 on 20 x 20 km) counting tributaries/streams/deltas as extra; 4 of them are the big
            //    long main rivers above, the other 140 are ordinary small river trunks with mouth quota
            //    3 lake / 5 ocean / 1 stray per 9 minus what the big rivers already took. So small trunks
            //    ALWAYS run, also when long rivers were selected first.
            int longTrunksKept = longLakeKept + longSeaKept + longStraysKept;
            int smallSlots = Mathf.Max(0, trunksWanted - longTrunksKept);
            int smallLakeGoal = Mathf.Clamp(lakeGoal - longLakeKept, 0, smallSlots);
            int smallStrayGoal = Mathf.Clamp(straysWanted - longStraysKept, 0, Mathf.Max(0, smallSlots - smallLakeGoal));
            int smallWaterGoal = Mathf.Clamp(smallSlots - smallStrayGoal, 0, smallSlots);
            int smallLakeKept = 0, smallOceanKept = 0, smallStraysKept = 0;
            for (int t = 0; t < lakeTerms.Count && smallLakeKept < smallLakeGoal; t++)
            {
                if (stop != null && stop.StopRequested) return net;
                int terminal = lakeTerms[t];
                if (selected[terminal]) continue;
                if (selectTrunk(terminal) <= 0) continue;
                smallLakeKept++;
            }
            for (int t = 0; t < oceanTerms.Count && smallLakeKept + smallOceanKept < smallWaterGoal; t++)
            {
                if (stop != null && stop.StopRequested) return net;
                int terminal = oceanTerms[t];
                if (selected[terminal]) continue;
                if (selectTrunk(terminal) <= 0) continue;
                smallOceanKept++;
            }
            // Short on water terminals: fill with whatever terminal remains (any end).
            for (int t = 0; t < otherTerms.Count && smallLakeKept + smallOceanKept < smallWaterGoal; t++)
            {
                if (stop != null && stop.StopRequested) return net;
                int terminal = otherTerms[t];
                if (selected[terminal]) continue;
                if (selectTrunk(terminal) <= 0) continue;
                smallOceanKept++;
            }

            // 3) Stray (endorheic) rivers: the upstream part of the longest remaining trees,
            //    cut off inland so the trench sinks into the ground before any water.
            if (smallStrayGoal > 0)
            {
                int maxCells = Mathf.Max(8, opt.strayMaxCells > 0 ? opt.strayMaxCells : 60);
                List<int> pool = new List<int>(128);
                for (int r = 0; r < n; r++)
                    if (down[r] < 0 && !selected[r] && net.reaches[r].cells.Count > 0) pool.Add(r);
                pool.Sort(byTreeLength);
                for (int t = 0; t < pool.Count && smallStraysKept < smallStrayGoal; t++)
                {
                    if (stop != null && stop.StopRequested) return net;
                    gatherChain(pool[t]);
                    if (chain.Count == 0) continue;
                    int total = 0;
                    for (int k = 0; k < chain.Count; k++) total += net.reaches[chain[k]].cells.Count;
                    if (total <= maxCells + 2) continue; // whole tree is short: nothing left to sink before water

                    int acc = 0, cutK = -1, cutM = -1;
                    for (int k = chain.Count - 1; k >= 0; k--)
                    {
                        int len = net.reaches[chain[k]].cells.Count;
                        if (acc + len >= maxCells)
                        {
                            cutK = k;
                            cutM = Mathf.Clamp(maxCells - acc, 1, len - 1);
                            break;
                        }
                        acc += len;
                    }
                    if (cutK < 0 || cutM < 1) continue;
                    for (int k = cutK; k < chain.Count; k++)
                    {
                        selected[chain[k]] = true;
                        strayReach[chain[k]] = true;
                    }
                    cutLen[chain[cutK]] = cutM;
                    trunksKept++; // D42: a stray consumes one of the trunk slots
                    smallStraysKept++;
                }
            }

            // 4) Protect lake outflow routes: a selected lake spill and every reach below
            //    it stay carved, even when that family was not among the longest trunks.
            if (lakeChannel != null)
            {
                for (int r = 0; r < n; r++)
                {
                    if (selected[r]) continue;
                    List<int> cells = net.reaches[r].cells;
                    bool hasLake = false;
                    for (int k = 0; k < cells.Count; k++)
                    {
                        int c = cells[k];
                        if (c >= 0 && c < count && lakeChannel[c]) { hasLake = true; break; }
                    }
                    if (!hasLake) continue;
                    int cur = r, guard = 0;
                    while (cur >= 0 && !selected[cur] && guard++ <= n)
                    {
                        selected[cur] = true;
                        if (roleArr[cur] == 0) roleArr[cur] = RoleTrunk; // D41: overlay draws protected spill routes as lines, not dots
                        cur = down[cur];
                    }
                }
            }

            // 5) D39 delta distributaries. Walk new channels from a fork point on each
            //    water-reaching trunk's main stem out to the water, splayed to the sides
            //    of the mouth direction. Only branches that actually reach water are kept.
            List<RiverReach> extraReaches = new List<RiverReach>(64);
            int K = Mathf.Clamp(opt.distributariesPerTrunk, 0, 16);
            // D42 (owner 2026-12-22): every BIG river has >= longDeltaMin deltas at its mouth, chosen
            // at random up to longDeltaMaxOcean (sea / any water mouth, 6) or longDeltaMaxLake (lake
            // mouth, 4). A small LAKE-draining river has a delta with probability lakeDeltaChance,
            // which the node scales with the number of lakes and the world size (owner: "one of the
            // lake rivers has a delta and the lake must be big enough ... increase with lake count and
            // world size"). Small sea rivers keep the authored distributariesPerTrunk.
            int longDeltaMin = Mathf.Max(0, opt.longDeltaMin);
            int longDeltaMaxOcean = Mathf.Max(longDeltaMin, opt.longDeltaMaxOcean > 0 ? opt.longDeltaMaxOcean : 6);
            int longDeltaMaxLake = Mathf.Max(longDeltaMin, opt.longDeltaMaxLake > 0 ? opt.longDeltaMaxLake : 4);
            float lakeDeltaChance = Mathf.Clamp01(opt.lakeDeltaChance);
            if (opt.longDeltaMin <= 0 && lakeDeltaChance <= 0f && K <= 0) K = 0;
            if (stems.Count > 0 && (K > 0 || longDeltaMin > 0 || lakeDeltaChance > 0f))
            {
                bool[] used = new bool[count];
                for (int r = 0; r < n; r++)
                {
                    if (!selected[r]) continue;
                    List<int> cells = net.reaches[r].cells;
                    for (int k = 0; k < cells.Count; k++)
                    {
                        int c = cells[k];
                        if (c >= 0 && c < count) used[c] = true;
                    }
                }
                int[] ndx = { 1, 1, 0, -1, -1, -1, 0, 1 };
                int[] ndz = { 0, 1, 1, 1, 0, -1, -1, -1 };
                float deltaFrac = Mathf.Clamp(opt.deltaFraction, 0.02f, 0.6f);
                const float SpreadRad = 1.1f;
                HashSet<int> visited = new HashSet<int>();
                List<int> path = new List<int>(64);

                for (int s = 0; s < stems.Count; s++)
                {
                    if (stop != null && stop.StopRequested) return net;
                    List<int> stem = stems[s];
                    if (stem.Count < 6) continue;
                    int mouthWater = stem[stem.Count - 1];
                    if (!(haveWater && waterCells[mouthWater])) continue; // only water-reaching trunks get deltas
                    int mouthLand = stem.Count - 2;
                    bool mouthIsLake = lake != null && mouthWater >= 0 && mouthWater < count && lake[mouthWater];
                    int branches;
                    if (s < stemKind.Count && stemKind[s] == 2)
                    {
                        int maxD = mouthIsLake ? longDeltaMaxLake : longDeltaMaxOcean;
                        int span = Mathf.Max(0, maxD - longDeltaMin);
                        branches = longDeltaMin + (int)(FamilyHash01(stem[0] * 7 + s * 131, mouthLand) * (span + 1));
                        branches = Mathf.Clamp(branches, 0, 16);
                    }
                    else if (mouthIsLake)
                    {
                        branches = FamilyHash01(stem[0] * 11 + s * 53, 3) < lakeDeltaChance ? Mathf.Max(1, K) : 0;
                    }
                    else branches = K;
                    if (branches <= 0) continue;
                    int forkOffset = Mathf.Max(2, Mathf.RoundToInt((stem.Count - 1) * deltaFrac));
                    int forkIdx = Mathf.Clamp(stem.Count - 1 - forkOffset, 0, stem.Count - 3);
                    int fork = stem[forkIdx];
                    float forkAreaM2 = Mathf.Max(cellArea, wd.accum[fork] * cellArea);

                    // Mouth direction, averaged over the last few land cells.
                    int back = Mathf.Max(0, mouthLand - 4);
                    float dirX = ((mouthLand % resX) - (back % resX)) * mppX;
                    float dirZ = ((mouthLand / resX) - (back / resX)) * mppZ;
                    float dirLen = Mathf.Sqrt(dirX * dirX + dirZ * dirZ);
                    if (dirLen < 1e-4f) continue;
                    dirX /= dirLen; dirZ /= dirLen;
                    float baseAngle = Mathf.Atan2(dirZ, dirX);

                    int maxSteps = Mathf.Clamp(forkOffset * 5 + 30, 30, 400);
                    for (int k = 0; k < branches; k++)
                    {
                        float t = branches == 1 ? 0.55f : ((k + 0.5f) / branches) * 2f - 1f;
                        float branchAngle = baseAngle + t * SpreadRad;
                        float phase = FamilyHash01(fork * 31 + k * 17, 7) * 6.2831853f;
                        path.Clear();
                        visited.Clear();
                        path.Add(fork);
                        visited.Add(fork);
                        int cur = fork;
                        bool reached = false;
                        for (int step = 0; step < maxSteps; step++)
                        {
                            int cx = cur % resX, cz = cur / resX;
                            float a = branchAngle + Mathf.Sin(step * 0.62f + phase) * 0.5f;
                            float gx = Mathf.Cos(a), gz = Mathf.Sin(a);
                            int best = -1;
                            float bestScore = float.NegativeInfinity;
                            for (int d = 0; d < 8; d++)
                            {
                                int nx = cx + ndx[d], nz = cz + ndz[d];
                                if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) continue;
                                int next = nz * resX + nx;
                                if (visited.Contains(next)) continue;
                                float sx = ndx[d] * mppX, sz = ndz[d] * mppZ;
                                float sl = Mathf.Sqrt(sx * sx + sz * sz);
                                sx /= sl; sz /= sl;
                                float align = sx * gx + sz * gz;
                                bool wet = haveWater && waterCells[next];
                                float score;
                                if (wet)
                                {
                                    score = 50f + align;
                                }
                                else
                                {
                                    if (used[next] || (sourceCell != null && sourceCell[next])) continue; // D41: never clear a lake spill source cell
                                    float drop = (ground[cur] - ground[next]) * worldHeightM / sl;
                                    float slopeBonus = Mathf.Clamp(drop * 40f, -0.7f, 0.3f);
                                    float jitter = (FamilyHash01(next, k * 101 + 13) - 0.5f) * 0.10f;
                                    score = align + slopeBonus + jitter;
                                }
                                if (score > bestScore) { bestScore = score; best = next; }
                            }
                            if (best < 0) break;
                            path.Add(best);
                            if (haveWater && waterCells[best]) { reached = true; break; }
                            if (sourceCell != null && sourceCell[best]) continue; // D41: a lake spill head stays a lake outlet, not delta
                            used[best] = true;
                            visited.Add(best);
                            cur = best;
                        }
                        if (!reached || path.Count < 3) continue;

                        RiverReach dr = new RiverReach();
                        dr.cells = new List<int>(path);
                        dr.order = 1;
                        dr.end = RiverReachEnd.Water;
                        dr.downstream = -1;
                        dr.distributary = true;
                        dr.familyRole = RoleDelta;
                        float share = forkAreaM2 / (branches + 1f) * (0.85f + 0.30f * FamilyHash01(fork + k * 53, 19));
                        dr.creditAreaM2 = Mathf.Max(cellArea, share);
                        dr.outletAreaM2 = dr.creditAreaM2;
                        dr.outletDischargeM3PerS = runoff * dr.creditAreaM2;
                        int o0 = path[path.Count - 1], o1 = path[path.Count - 2];
                        float dz = (ground[o1] - ground[o0]) * worldHeightM;
                        if (dz < 0f) dz = 0f;
                        float rx = ((o0 % resX) - (o1 % resX)) * mppX;
                        float rz = ((o0 / resX) - (o1 / resX)) * mppZ;
                        float run = Mathf.Sqrt(rx * rx + rz * rz);
                        float sOutlet = run > 1e-4f ? dz / run : 0f;
                        float halfW, depth;
                        RiverCourseSolver.HydraulicGeometry(dr.outletDischargeM3PerS, sOutlet, out halfW, out depth);
                        dr.outletHalfWidthM = halfW;
                        dr.outletDepthM = depth;
                        dr.outletFloodplainHalfWidthM = halfW * beltMul;
                        extraReaches.Add(dr);
                    }
                }
            }

            // D44: keep the emitted network's declared receivers honest. A reach that was lake-linked
            // (ends in a lake, down[] jumps across the water to the lake's spill reach) is emitted as a
            // LAKE-MOUTH reach (downstream = -1): BuildOutlets rejects a reach that both ends in water and
            // declares a river receiver ("ambiguous water/river destinations") and requires every declared
            // receiver to start on the sender's last cell ("does not share the declared junction"). The
            // lake itself is the link; the spill reach is a separate lake-source tree.
            // Then drop any selected reach whose receiver is gone or was head-trimmed (cells[0] moved
            // downstream), and cascade that drop to the reaches that flowed into it.
            for (int sweep = 0; sweep < 256; sweep++)
            {
                bool dropped = false;
                // D45c: head-trimming a long reach (cutHeadLen) moves its first cell downstream, where a
                // separate reach can already start at the confluence, so two emitted reaches could claim
                // the same head cell and BuildOutlets rejected the chunk ("Ambiguous or invalid river
                // reach identity/receiver"). Keep the first reach on a head cell and drop the duplicate;
                // the sweep below then cascades to any reach that declared the dropped one as receiver.
                HashSet<int> emittedHeads = new HashSet<int>();
                for (int r = 0; r < n; r++)
                {
                    if (!selected[r]) continue;
                    List<int> sc = net.reaches[r].cells;
                    int headCell = cutHeadLen[r] >= 0 && cutHeadLen[r] < sc.Count ? sc[sc.Count - cutHeadLen[r]] : sc[0];
                    if (!emittedHeads.Add(headCell)) { selected[r] = false; dropped = true; continue; }
                    int d = down[r];
                    if (d < 0 || d >= n) continue;
                    if (lakeLinked[r]) continue; // emitted as a lake-mouth reach, no river receiver
                    if (!selected[d]) { selected[r] = false; dropped = true; continue; }
                    List<int> recv = net.reaches[d].cells;
                    int recvHead = recv[0];
                    if (cutHeadLen[d] >= 0 && cutHeadLen[d] < recv.Count) recvHead = recv[recv.Count - cutHeadLen[d]];
                    List<int> rc = net.reaches[r].cells;
                    if (rc.Count > 0 && rc[rc.Count - 1] != recvHead) { selected[r] = false; dropped = true; }
                }
                if (!dropped) break;
            }
            // D42: reported quota = big long rivers + small trunks (big + small = 9 per 25 km2 = 144 on 20 km).
            lakeKept = longLakeKept + smallLakeKept;
            oceanKept = longSeaKept + smallOceanKept;
            straysKept = longStraysKept + smallStraysKept;
            trunksKept = lakeKept + oceanKept + straysKept;
            longTrunksKept = longLakeKept + longSeaKept + longStraysKept;
            int kept = 0;
            int[] map = new int[n];
            for (int r = 0; r < n; r++) { map[r] = selected[r] ? kept++ : -1; }
            if (kept == 0 && extraReaches.Count == 0) return net;

            RiverNetwork result = new RiverNetwork();
            result.resX = net.resX;
            result.resZ = net.resZ;
            result.familyTrunks = trunksKept;
            result.familyRivers = riversKept;
            result.familyStreams = streamsKept;
            result.familyStrays = straysKept;
            result.familyDistributaries = extraReaches.Count;
            result.familyLakeTrunks = lakeKept;
            result.familyOceanTrunks = oceanKept;
            result.familyLongTrunks = longTrunksKept;
            result.familyLongLake = longLakeKept;
            result.familyLongLakeSource = longLakeSourceKept;
            result.familyLongSea = longSeaKept;
            result.familyLongStray = longStraysKept;
            result.familyLongMinM = minLongM;
            result.familyLongTargetM = longMaxCells * mppX;
            if (longWanted > 0)
            {
                float longest = 0f;
                for (int t = 0; t < lakeTerms.Count; t++) { List<int> st = buildStem(lakeTerms[t]); if (st.Count > longest) longest = st.Count; }
                for (int t = 0; t < oceanTerms.Count; t++) { List<int> st = buildStem(oceanTerms[t]); if (st.Count > longest) longest = st.Count; }
                result.rawLongestStemM = longest * mppX;
            }
            // D42: report the kept stems' main-stem lengths so the console shows whether the big rivers
            // really are 8-12 km (the owner's requirement) and how many stems each class has.
            {
                int longCount = 0, shortCount = 0; float longestLong = 0f, shortestLong = float.PositiveInfinity;
                for (int s = 0; s < stems.Count && s < stemKind.Count; s++)
                {
                    if (stemKind[s] != 2) { shortCount++; continue; }
                    longCount++;
                    float lenM = stems[s].Count * mppX;
                    if (lenM > longestLong) longestLong = lenM;
                    if (lenM < shortestLong) shortestLong = lenM;
                }
                UnityEngine.Debug.Log("[UC River Network] stems: shortStems=" + shortCount + ", longStems=" + longCount +
                    ", longest long=" + (longCount > 0 ? (longestLong / 1000f).ToString("0.0") : "0.0") + " km, shortest long=" +
                    (longCount > 0 ? (shortestLong / 1000f).ToString("0.0") : "0.0") + " km");
            }
            result.rawReachCount = net.rawReachCount;
            result.rawMaxOrder = net.rawMaxOrder;
            result.rawWaterTerminals = rawWaterTerms;
            result.rawSinkTerminals = rawSinkTerms;
            result.rawLinkedLakeMouths = net.rawLinkedLakeMouths;
            result.rawSpillTrees = net.rawSpillTrees;
            result.reaches.Capacity = kept + extraReaches.Count;
            for (int r = 0; r < n; r++)
            {
                if (!selected[r]) continue;
                RiverReach src = net.reaches[r];
                RiverReach copy = new RiverReach();
                int keepLen = cutLen[r] >= 0 ? cutLen[r] : src.cells.Count;
                if (cutLen[r] >= 0 && keepLen < src.cells.Count)
                {
                    copy.cells = src.cells.GetRange(0, keepLen);
                    copy.end = RiverReachEnd.Sink;
                    copy.downstream = -1;
                }
                else if (cutHeadLen[r] >= 0 && cutHeadLen[r] < src.cells.Count)
                {
                    // D41: a long main river longer than the cap keeps its MOUTH end; its head is trimmed.
                    copy.cells = src.cells.GetRange(src.cells.Count - cutHeadLen[r], cutHeadLen[r]);
                    copy.end = src.end;
                    copy.downstream = down[r] >= 0 && !lakeLinked[r] ? map[down[r]] : -1; // D44: lake-linked ends at the lake
                }
                else
                {
                    copy.cells = src.cells;                      // shared, immutable after extraction
                    copy.end = src.end;
                    copy.downstream = down[r] >= 0 && !lakeLinked[r] ? map[down[r]] : -1; // D44: lake-linked ends at the lake
                }
                copy.order = src.order;
                copy.outletAreaM2 = src.outletAreaM2;
                copy.outletDischargeM3PerS = src.outletDischargeM3PerS;
                copy.outletHalfWidthM = src.outletHalfWidthM;
                copy.outletDepthM = src.outletDepthM;
                copy.outletFloodplainHalfWidthM = src.outletFloodplainHalfWidthM;
                copy.hierarchyLevel = src.hierarchyLevel;
                copy.courseId = src.courseId;
                copy.parentCourseId = src.parentCourseId;
                copy.stray = strayReach[r];
                copy.familyRole = strayReach[r] ? RoleStray : (longReach[r] ? RoleLongTrunk : roleArr[r]);
                result.reaches.Add(copy);
            }
            for (int k = 0; k < extraReaches.Count; k++) result.reaches.Add(extraReaches[k]);

            // Strahler order over the selected tree only, so a kept branch reads at its
            // true order once the dropped tributaries are gone.
            RecomputeStrahler(result);

            // The mask is exactly the selected channels (plus delta distributaries); water cells never belong to it.
            bool[] mask = new bool[count > 0 ? count : 0];
            for (int r = 0; r < result.reaches.Count; r++)
            {
                RiverReach reach = result.reaches[r];
                List<int> cells = reach.cells;
                for (int k = 0; k < cells.Count; k++)
                {
                    int c = cells[k];
                    if (c < 0 || c >= count) continue;
                    if (!reach.distributary && channel != null && !channel[c]) continue;
                    if (waterCells != null && c < waterCells.Length && waterCells[c]) continue;
                    mask[c] = true;
                }
            }
            int maskCount = 0;
            for (int i = 0; i < count; i++) if (mask[i]) maskCount++;
            result.channelCellCount = maskCount;
            if (maskCount > 0)
            {
                int[] list = new int[maskCount];
                int k = 0;
                for (int i = 0; i < count; i++) if (mask[i]) list[k++] = i;
                result.channelCellList = list;
            }
            return result;
        }

        /// <summary>Strahler (1952) order over a reach list's downstream links.</summary>
        private static void RecomputeStrahler(RiverNetwork net)
        {
            int n = net.reaches.Count;
            for (int i = 0; i < n; i++) net.reaches[i].order = 1;
            int[] maxTrib = new int[n];
            int[] tribCount = new int[n];
            for (int sweep = 0; sweep <= n; sweep++)
            {
                for (int i = 0; i < n; i++) { maxTrib[i] = 0; tribCount[i] = 0; }
                for (int i = 0; i < n; i++)
                {
                    int d = net.reaches[i].downstream;
                    if (d < 0 || d >= n) continue;
                    int o = net.reaches[i].order;
                    if (o > maxTrib[d]) { maxTrib[d] = o; tribCount[d] = 1; }
                    else if (o == maxTrib[d]) tribCount[d]++;
                }
                bool changed = false;
                for (int i = 0; i < n; i++)
                {
                    int want = maxTrib[i] == 0 ? 1 : (tribCount[i] >= 2 ? maxTrib[i] + 1 : maxTrib[i]);
                    if (net.reaches[i].order != want) { net.reaches[i].order = want; changed = true; }
                }
                if (!changed) break;
            }
        }
    }
}
