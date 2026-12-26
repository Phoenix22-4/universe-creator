// -----------------------------------------------------------------------------
//  Universe Creator - Module 1: Terrain Core
//
//  File:    RiverNetworkNodes.cs
//  Purpose: The GRAPH NODE that places rivers procedurally - the trenches, the
//           network, the confluences where trenches join, the drain into a lake
//           or the sea, and the floodplain.
//
//  WHY THIS NODE EXISTS (author question 2026-10-06: "did you create the node in
//  the node graph or not")
//  ------------------------------------------------------------------------------
//  The answer was no. RiverNetworkExtractor.cs held the whole network solve but
//  had ZERO callers and was a plain static class, so nothing in the graph could
//  reach it and there was nothing to find in the add-node menu. This file is that
//  missing seam: NodeCatalog scans the runtime assembly for Generator subclasses,
//  so declaring this class is what makes "River Network" appear in the menu.
//
//  WHAT IS PROCEDURAL AND WHAT IS MANUAL - both, deliberately
//  ---------------------------------------------------------
//  Procedural (this node): WHERE channels begin, which way they run, where they
//  JOIN, where they end, how wide and deep each station is, and the floodplain.
//  Manual (UCRiverNode + UCWaterBodyInspector): hand-laid or hand-edited courses.
//  They are not alternatives - this node shapes the LAND (it carves the trench
//  network into the heightfield), exactly as Unreal's water system lets a
//  landscape be deformed procedurally while individual splines stay editable.
//
//  HOW IT AVOIDS DUPLICATING WORK ALREADY IN THE PROJECT
//  ----------------------------------------------------
//    - Flow directions / accumulation / depression fill: WorldDrainage.Solve
//      (needFlow: true). Not re-derived.
//    - Channel initiation, confluences, Strahler order, discharge:
//      RiverNetworkExtractor. Not re-derived.
//    - Channel width / depth: RiverCourseSolver.HydraulicGeometry (Leopold +
//      Shields). Not re-derived, so one set of coefficients serves both the
//      manual river and this one.
//    - Ocean classification: SeaLevelFloor.FloodOceanFromEdges - the SAME
//      classification the terrain floor, the coastal shelf and the continental
//      rise use, so "where the sea is" has one definition, not five.
//    - Coarse-to-chunk reading: wd.ReadAtChunk, the established seam-free pattern.
//      A per-chunk network would restart at every border and step at the seams.
//
//  Task 37: ground grade selects the channel directions. Hydraulic depths can
//  still vary between stations, so the coarse bed needs its own downhill pass.
//  The native terrain and fitted water are verified separately after settlement.
//
//  Deterministic: a pure function of the height field. No RNG, no clock.
// -----------------------------------------------------------------------------

using UnityEngine;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Nodes.Selectors
{
    /// <summary>
    /// Carves a procedurally-routed river network into the terrain and reports where
    /// the channels and floodplains are. See the file header for the division of
    /// labour with the manual river and for what it reuses rather than re-derives.
    /// </summary>
    /// <remarks>
    /// OUTPUTS
    ///   Height     - the input height with the trench network cut into it.
    ///   River Mask - 1 in the channel, falling to 0 across the floodplain, for
    ///                texture and scatter to read (wet banks, no trees in the bed).
    ///
    /// DEEPENING ONLY. Like Lake Basin and River Carve, the bed is a Min against the
    /// ground: a channel is a cut, and raising ground to meet a shallow bed would
    /// fill the valley the river runs through.
    /// </remarks>
    [System.Serializable]
    public class RiverNetworkNode : Generator, IPreparedGraphInputs, IGenerationSnapshotInputs
    {
        public override string NodeName { get { return "River Network"; } }
        public override NodeCategory Category { get { return NodeCategory.Modifier; } }

        public override string Tooltip
        {
            get
            {
                return "Procedurally routes and carves a whole river network: channel " +
                       "heads from the slope-area law, trenches that join at confluences, " +
                       "draining into lakes and the sea, sized by Leopold hydraulic geometry.";
            }
        }

        private static readonly Port[] Ins =
        {
            new Port("Height", PortType.Matrix, PortDirection.Input)
        };

        private static readonly Port[] Outs =
        {
            new Port("Height", PortType.Matrix, PortDirection.Output, true),
            new Port("River Mask", PortType.Matrix, PortDirection.Output, true)
        };

        public override Port[] GetInputs() { return Ins; }
        public override Port[] GetOutputs() { return Outs; }

        // -- Where the network is solved ------------------------------------------
        /// <summary>
        /// Whole-world solve cells per side. The network is a world-scale question
        /// (a river's catchment is not inside one chunk), so it is solved once at this
        /// resolution and read onto each chunk - which is also what makes it seam-free.
        /// Minimum 16, maximum 2048; larger values are rejected during generation and storage requires budget admission.
        /// </summary>
        public int solveResolution = 256;

        /// <summary>Normalised sea height, for finding where rivers reach the ocean.</summary>
        public float seaLevel = 0.35f;

        /// <summary>
        /// Pooled depth (normalised) above which a depression counts as a lake, so a
        /// river entering it ends as a mouth. Matches the terrain passes' basinDepth.
        /// </summary>
        public float lakeBasinDepth = DefaultLakeBasinDepth;
        internal const float DefaultLakeBasinDepth = 0.01f;

        /// <summary>D41: keep only this many LARGEST solver lake bodies (the placed lakes); -1 = every pool.
        /// Valley hollows that were never placed as lakes stay dry land, so rivers run through them.</summary>
        public int lakeBodyLimit = -1;

        /// <summary>D42 (GWTS, owner 2026-12-22): same lake SIZE limits as Lake Fill, so the river solve treats the
        /// lakes the terrain actually places as its lakes. 0 = off (every pool is a lake).</summary>
        public float lakeMinimumAreaSquareMetres = 0f;
        public float lakeMaximumAreaSquareMetres = 0f;

        // UC-T03-07: valid lake spills bypass initiation thresholds, never protected lake cells.
        /// <summary>Generate dry downhill channels from existing open lakes; false retains threshold-only extraction.</summary>
        public bool generateLakeOutlets = true;
        /// <summary>Maximum valid lake-source channels, -1 for all or 0 for none; highest discharge is admitted first.
        /// Only active when generateLakeOutlets is true; closed lakes never count towards this cap.</summary>
        public int maximumLakeOutletSources = -1;

        // -- World scaling (author directive 2026-10-15) ---------------------------
        //
        //  WHY A VIRTUAL WORLD CANNOT USE REAL ABSOLUTE NUMBERS
        //  ---------------------------------------------------
        //  The two numbers below this block - a 1 km2 channel threshold and a runoff
        //  of 1e-8 m/s - are correct for Earth. They are wrong for a game world, and
        //  the author put it exactly right: a real river can run 50 km, but you do
        //  not copy that into a 4 km world, you SCALE IT DOWN so it still reads as a
        //  river. Used literally on a 4 km world they ask for 1 km2 of catchment
        //  before a channel may start (~4,100 solve cells, which a small island never
        //  reaches) and then yield a discharge of ~0.01 m3/s, which Leopold turns into
        //  a channel a few CENTIMETRES deep - computed, written, and invisible.
        //
        //  WHAT IS SCALED, AND WHAT IS DELIBERATELY NOT
        //  --------------------------------------------
        //  Only the SCALE moves. The physical law does not. Leopold's exponents are
        //  what make a hierarchy - a headwater stream small, a trunk river large, and
        //  every tributary in proportion - so they are left exactly alone and a single
        //  runoff coefficient is solved for instead. Streams stay streams, big rivers
        //  stay big, and the whole family shrinks together. Rescaling the exponents
        //  would flatten the hierarchy into one uniform ditch, which is the thing that
        //  stops a river network looking real.
        //
        //  HOW THE COEFFICIENT IS FOUND
        //  ----------------------------
        //  Leopold is w = C * q^E, so it inverts in closed form: the discharge that
        //  produces the target trunk width is q = (w / C)^(1/E), and the runoff that
        //  produces that discharge on THIS world's largest catchment is q / area.
        //  No search, no tuning table, and it re-solves itself when the world resizes.

        [Tooltip("Scale the river network to this world instead of using Earth's absolute "
               + "numbers. ON: the channel threshold is a fraction of world area and the "
               + "runoff is solved so the biggest river reaches the target width below, with "
               + "every tributary in proportion. OFF: the raw Min Drainage Area and Runoff "
               + "fields below are used as authored, which is correct only at real-world scale.")]
        public bool scaleToWorld = true;

        /// <summary>UC-T03-05: optional counts of continuous trunks, side rivers and streams per river.
        /// Disabled preserves the full thresholded network; enabled selects connected courses without
        /// changing authored initiation/runoff values. Results accompany the generated output bag.</summary>
        public RiverHierarchyTargets hierarchyTargets = new RiverHierarchyTargets();

        // -- River families (GWTS D38, 2026-12-21) ---------------------------------
        //
        //  A map shows a handful of long trunk rivers, each fed by branching side
        //  rivers and streams - not every hillside rill the slope-area law admits.
        //  With Scale To World ON these fields keep only that hierarchy and drop the
        //  rest, so a large world grows a few long rivers instead of hundreds of
        //  slivers. The count is derived from WORLD AREA (one trunk family per
        //  Trunk Reference Area), so it grows and shrinks with the world instead of
        //  being a fixed number for every map. Turn Scale To World OFF or clear
        //  Select River Families to keep the raw thresholded network.

        [Tooltip("Keep only the river families: long trunks ending at the sea or a lake, with their " +
                 "branching side rivers and streams. OFF keeps every channel above the threshold.")]
        public bool selectRiverFamilies = true;

        [Tooltip("Square kilometres of world that support one trunk river family. The trunk count is " +
                 "world area divided by this, so bigger worlds grow more trunks. Default 3.571 = 7 families " +
                 "per 25 km2 (so 20 x 20 km grows about 112). Used only with Select River Families and Scale To World ON.")]
        public float trunkReferenceAreaKm2 = 3.5714f;

        [Tooltip("Most trunk river families kept, however large the world. 1..512.")]
        public int maxTrunkRivers = 512;

        [Tooltip("Side rivers kept on each trunk, ranked by upstream length.")]
        public int sideRiversPerTrunk = 4;

        [Tooltip("Streams kept on each side river, ranked by upstream length.")]
        public int streamsPerRiver = 3;

        // -- River quota, deltas and stray rivers (GWTS D39, 2026-12-21) ----------
        //  Of every seven families: about two drain to LAKES, about four reach the
        //  SEA, and one is a STRAY (endorheic) river that starts in the hills and
        //  sinks inland without reaching sea or lake. Every water-reaching trunk
        //  builds a small delta: Distributaries Per Trunk branches fork off near
        //  the mouth and find the water on their own.

        [Tooltip("Split the trunk families by mouth type: Lake Fraction drain to lakes, Stray Fraction stop inland, " +
                 "the rest reach the sea. OFF keeps the longest trunks that end at water.")]
        public bool quotaByMouthType = true;

        [Tooltip("Fraction of the trunk families that drain to lakes (2/7 = 0.2857 by default).")]
        [Range(0f, 0.9f)]
        public float lakeFamilyFraction = 2f / 7f;

        [Tooltip("Fraction of the trunk families that are endorheic stray rivers ending inland, not at sea or lake " +
                 "(1/7 = 0.1429 by default).")]
        [Range(0f, 0.5f)]
        public float strayFamilyFraction = 1f / 7f;

        [Tooltip("Longest stray (endorheic) river, in metres. Its trench starts in the hills and stops inland.")]
        public float strayMaxLengthMetres = 2200f;

        // -- Long main rivers (GWTS D41, 2026-12-21) --------------------------------
        //  The owner's rule: a 20 km world shows about TEN long main rivers, each about
        //  8-10 km long (not star-shaped stubs), and the count and length scale with the
        //  world (one long river per ~40 km2: about one on a 5 x 5 km world, ten on 20 km).
        //  Of every seven long rivers two end at a lake, four at the sea (a lake spill is
        //  preferred as a source) and one is a stray that sinks inland. When Long Trunks
        //  is 0 the older short-family quota above is used unchanged.

        [Tooltip("Long main rivers chosen first, from the longest drainage trees. 0 = use only the short-family quota. " +
                 "About 1 per 40 km2 of world (10 on 20 x 20 km, 1 on 5 x 5 km).")]
        public int longTrunkRivers = 10;

        [Tooltip("Kilometres of world side that support ONE long main river. The long count is world span divided by this " +
                 "(5 = 1 big river per 5 x 5 km: 1 on 5 km, 4 on 20 km, 8 on 40 km). D42, owner 2026-12-22.")]
        public float longRiverReferenceSpanKm = 5f;

        [Tooltip("Longest length of a long main river, as a fraction of the world span (0.6 = 12 km on a 20 km world, 3 km on 5 km). " +
                 "Longer trees are cut at the head; the mouth is always kept.")]
        [Range(0.1f, 0.9f)]
        public float longRiverMaxLengthFraction = 0.6f;

        [Tooltip("Shortest main stem a long main river must have, as a fraction of its longest length (0.667 = 8 km when " +
                 "the cap is 12 km). Shorter trees are left to the short-family quota.")]
        [Range(0.2f, 1f)]
        public float longRiverMinLengthFraction = 0.667f;

        [Tooltip("Side rivers kept on each LONG main river (ranked by upstream length).")]
        public int longRiverSideRivers = 6;

        [Tooltip("Streams kept on each side river of a LONG main river.")]
        public int longRiverStreamsPerSide = 4;

        [Tooltip("Most metres a downhill alignment pass may deepen a channel bed, so a routed path over rising " +
                 "ground cannot dig a needle canyon. 0 = unlimited (legacy).")]
        public float maxEnforcedCutMetres = 54f;

        [Tooltip("Distributary branches (delta fan) cut near the mouth of every trunk that reaches water. 0 = none.")]
        [Range(0, 8)]
        public int distributariesPerTrunk = 3;

        [Tooltip("Fraction of a trunk's length, upstream from its mouth, where the delta distributaries fork off.")]
        [Range(0.02f, 0.5f)]
        public float deltaFraction = 0.14f;

        [Tooltip("Metres. How wide the LARGEST river in this world should be. Everything else "
               + "follows from it by hydraulic geometry, so this is the one dial for river "
               + "scale. Clamped to the channel-width limits the solver supports.")]
        public float trunkChannelWidthMetres = 18f;

        [Tooltip("Fraction of the WORLD's area a catchment needs before a channel starts. "
               + "This is what sets how dense the river network looks, and because it is a "
               + "fraction it looks the same on a 4 km world and a 100 km one. Smaller = more, "
               + "finer streams. With Scale To World ON, the resolved area is capped at half "
               + "this world's own largest catchment, so a world whose biggest drainage is "
               + "smaller than the fraction still grows a network instead of none.")]
        [Range(0.00005f, 0.2f)]
        public float channelInitiationFraction = 0.004f;

        // -- Channel initiation: Montgomery and Dietrich (1992) -------------------
        /// <summary>Minimum catchment before a channel may start, in SQUARE METRES.
        /// Used as authored only when <see cref="scaleToWorld"/> is off.</summary>
        public float minDrainageAreaM2 = 1e6f;

        /// <summary>Slope exponent theta in A * S^theta >= C. 0 = pure support area.</summary>
        public float slopeExponent = 1f;

        /// <summary>
        /// Threshold C in A * S^theta >= C, in SQUARE METRES (an area at unit slope).
        /// Larger = fewer, longer rivers. Used as authored only when
        /// <see cref="scaleToWorld"/> is off; with it on, C is re-derived from the
        /// world's own mean slope so a small world is not held to an Earth-sized
        /// catchment (see RiverNetworkOptions.scaleThresholdToWorld).
        /// </summary>
        [Tooltip("Threshold C of the slope-area law A*S^theta >= C, in square metres. "
               + "Larger = fewer, longer rivers. Only used as authored when Scale To World "
               + "is OFF; with it ON, C is re-derived from this world's mean slope so a "
               + "small world still grows a network.")]
        public float slopeAreaThreshold = 1e5f;

        /// <summary>Reaches shorter than this many solve cells are discarded as noise.</summary>
        public int minReachCells = 3;

        // -- Discharge: the rational method Q = runoff * A -------------------------
        /// <summary>
        /// Runoff depth shed by the catchment, METRES PER SECOND. 1e-8 is about
        /// 315 mm/year of effective runoff - temperate. Arid worlds use less.
        /// </summary>
        public float runoffMetresPerSecond = 1e-8f;

        // -- Shape of the cut ------------------------------------------------------
        /// <summary>Floodplain half-width as a MULTIPLE of bankfull width (Leopold ~10-20x).</summary>
        public float floodplainWidthMultiple = 12f;

        /// <summary>
        /// How deep the floodplain sits relative to the channel, 0..1. 0 leaves the
        /// floodplain at ground level; 1 would drop it to the thalweg. A real
        /// floodplain is a shallow bench well above the bed, so this is small.
        /// </summary>
        public float floodplainDepthFraction = 0.15f;

        /// <summary>Multiplies the computed channel depth. 1 = exactly Leopold + Shields.</summary>
        public float depthScale = 1f;

        /// <summary>
        /// D40 (GWTS): lateral width of the carved channel footprint as a multiple of the
        /// computed bankfull HALF-width (pubHalfW / coarse cell). 0 keeps the legacy
        /// single-coarse-cell slot cut (a 100 m river reading as a ~20 m slot on a 20 km
        /// world). 1 cuts the true bankfull cross-section: full depth at the centreline,
        /// a smooth U profile tapering to the floodplain bench at the bankfull edge, and
        /// the wetted strength spread across the same width so River Fill waters it.
        /// </summary>
        public float trenchBankMultiple = 0f;

        /// <summary>Lowest Strahler order that is carved. 2 drops the finest headwaters.</summary>
        public int minOrderToCarve = 1;

        [Tooltip("A catchment this many times the channel-initiation area is a river even on flat " +
                 "ground. Keeps rivers alive across lowland so they reach the lake or sea instead of " +
                 "dying at the foothills. 0 = pure slope-area law.")]
        public float trunkAreaMultiple = 3f;

        [Tooltip("Shallowest trench cut anywhere on the network, in METRES. Leopold depth for a " +
                 "headwater on a big world can be a few centimetres - computed, written, invisible. " +
                 "This floor makes every carved reach readable. 0 = pure hydraulic depth.")]
        public float minTrenchDepthMetres = 1.2f;

        [Tooltip("Size the trunk river from the WORLD: a bigger world gets a wider biggest river, so a " +
                 "small world makes streams and small rivers and a large one grows real big rivers. " +
                 "ON overrides Trunk Channel Width. OFF uses the number you typed.")]
        public bool autoTrunkWidth = true;

        [System.NonSerialized] private System.Collections.Generic.List<HeightOutputNode.LakeFootprint> _lakeFootprints;
        // UC-T03-LAKES / UC-T01-07: full content, not quantized bounds that miss changed shorelines.
        [System.NonSerialized] private string _lakeSignature;
        [System.NonSerialized] private HeightOutputNode.PreparedLakeFootprints preparedLakeState;

        /// <summary>Hands the scene's placed lakes/ponds in, so a trench treats them as WATER: it ends at
        /// a lake's shore and never runs through it.</summary>
        /// <param name="footprints">World-metre rings/bounds; null or empty clears exclusions.</param>
        /// <returns>True when complete footprint content changed, including in-place geometry edits.</returns>
        /// <remarks>Main-thread only, before hashing/dispatch. Keep the supplied data stable during the bake.</remarks>
        public bool SetLakeFootprints(System.Collections.Generic.List<HeightOutputNode.LakeFootprint> footprints)
        {
            _lakeFootprints = footprints;
            object prepared = GetPreparedInputsForHash();
            string sig = prepared != null ? JsonUtility.ToJson(prepared) : null;
            bool changed = !string.Equals(sig, _lakeSignature, System.StringComparison.Ordinal);
            _lakeSignature = sig;
            return changed;
        }

        /// <summary>UC-T01-06: deep-copies pushed lake exclusions into a detached river node.</summary>
        /// <param name="snapshot">Same-type generation node; another type is rejected. Main thread only.</param>
        public void CopyInputsTo(Generator snapshot)
        {
            RiverNetworkNode target = snapshot as RiverNetworkNode;
            if (target == null) throw new System.ArgumentException("Expected a River Network snapshot.", "snapshot");
            HeightOutputNode.PreparedLakeFootprints data = new HeightOutputNode.PreparedLakeFootprints { footprints = _lakeFootprints };
            target.SetLakeFootprints(JsonUtility.FromJson<HeightOutputNode.PreparedLakeFootprints>(JsonUtility.ToJson(data)).footprints);
        }

        /// <summary>UC-T03-LAKES: includes scene lake geometry in retained height and mask dependencies.</summary>
        /// <returns>A reusable serializable wrapper, or null when no lake exclusions apply.</returns>
        /// <remarks>Main-thread only, before worker dispatch; graph assets remain scene-independent.</remarks>
        public object GetPreparedInputsForHash()
        {
            if (_lakeFootprints == null || _lakeFootprints.Count == 0)
            {
                if (preparedLakeState != null) preparedLakeState.footprints = null;
                return null;
            }
            if (preparedLakeState == null) preparedLakeState = new HeightOutputNode.PreparedLakeFootprints();
            preparedLakeState.footprints = _lakeFootprints;
            return preparedLakeState;
        }

        [Range(0f, 2f)]
        [Tooltip("How natural the procedural channel is: pools and riffles in the bed, a wandering bank " +
                 "line and an uneven flood plain. 0 = the clean computed channel, 1 = natural, 2 = rugged. " +
                 "Only ever varies the depth of the cut (never raises ground) and is zero away from the river.")]
        public float naturalRuggedness = 1f;

        [Tooltip("Seed for the natural variation. The same seed always gives the same river bed.")]
        public int naturalSeed = 0;

        [Tooltip("Smallest drop between neighbouring solve cells used when routing across filled " +
                 "flats, normalised height. Must be above zero: with zero a filled lake or flat has " +
                 "no flow direction, every river that reaches one stops dead, and the network breaks.")]
        public float flatRoutingEpsilon = 1e-5f;

        private static bool PointInRing(Vector2[] ring, float x, float z)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                float zi = ring[i].y, zj = ring[j].y;
                if ((zi > z) != (zj > z) &&
                    x < (ring[j].x - ring[i].x) * (z - zi) / (zj - zi + 1e-9f) + ring[i].x)
                    inside = !inside;
            }
            return inside;
        }

        private const int MinLakeAreaCells = 4;

        /// <summary>Connected pools of depression-filled land: depth >= minDepth and at least
        /// MinLakeAreaCells cells. Ocean cells are excluded (they are water already).
        /// D41: maxBodies &gt; 0 keeps only that many LARGEST bodies, the same rule Lake Fill uses
        /// for its placed lakes, so valley hollows that were never placed as lakes do not become
        /// water in the river solve and do not cut every drainage tree short.</summary>
        internal static bool[] ClassifyLakes(WorldDrainage wd, bool[] ocean, float minDepth,
                                            int resX, int resZ, int count, StopToken stop, int maxBodies = -1,
                                            float minAreaM2 = 0f, float maxAreaM2 = 0f)
        {
            bool[] pooled = new bool[count];
            for (int i = 0; i < count; i++)
            {
                if (ocean != null && ocean[i]) continue;
                if (wd.filled[i] - wd.height.arr[i] >= minDepth && minDepth > 0f) pooled[i] = true;
            }

            bool[] lake = new bool[count];
            bool[] seen = new bool[count];
            int[] stack = new int[count];
            int[] body = new int[count];
            int[] bodyOf = maxBodies > 0 ? new int[count] : null;
            System.Collections.Generic.List<int> bodySize = maxBodies > 0 ? new System.Collections.Generic.List<int>(64) : null;
            int bodyCount = 0;

            for (int start = 0; start < count; start++)
            {
                if (!pooled[start] || seen[start]) continue;
                if (stop != null && (start & 8191) == 0 && stop.StopRequested) return lake;

                int top = 0, size = 0;
                stack[top++] = start; seen[start] = true;
                while (top > 0)
                {
                    int i = stack[--top];
                    body[size++] = i;
                    int x = i % resX, z = i / resX;
                    if (x > 0)        { int n = i - 1;    if (pooled[n] && !seen[n]) { seen[n] = true; stack[top++] = n; } }
                    if (x < resX - 1) { int n = i + 1;    if (pooled[n] && !seen[n]) { seen[n] = true; stack[top++] = n; } }
                    if (z > 0)        { int n = i - resX; if (pooled[n] && !seen[n]) { seen[n] = true; stack[top++] = n; } }
                    if (z < resZ - 1) { int n = i + resX; if (pooled[n] && !seen[n]) { seen[n] = true; stack[top++] = n; } }
                }

                if (size < MinLakeAreaCells) continue;
                if (minAreaM2 > 0f || maxAreaM2 > 0f)
                {
                    float areaM2 = wd.AreaOfCells(size);
                    if (areaM2 < minAreaM2) continue;
                    if (maxAreaM2 > 0f && areaM2 > maxAreaM2) continue;
                }
                if (bodyOf != null)
                {
                    bodyCount++;
                    bodySize.Add(size);
                    for (int k = 0; k < size; k++) bodyOf[body[k]] = bodyCount;
                    continue;
                }
                for (int k = 0; k < size; k++) lake[body[k]] = true;
            }

            if (bodyOf == null) return lake;
            // Keep the largest bodies only (ties: the body found first, which is the lowest index).
            int keep = Mathf.Clamp(maxBodies, 0, bodyCount);
            bool[] keepBody = new bool[bodyCount + 1];
            int[] rank = new int[bodyCount];
            for (int b = 0; b < bodyCount; b++) rank[b] = b + 1;
            System.Array.Sort(rank, (a, b) => { int cmp = bodySize[b - 1].CompareTo(bodySize[a - 1]); return cmp != 0 ? cmp : a.CompareTo(b); });
            for (int k = 0; k < keep; k++) keepBody[rank[k]] = true;
            for (int i = 0; i < count; i++)
                if (bodyOf[i] > 0 && keepBody[bodyOf[i]]) lake[i] = true;
            return lake;
        }

        // UC repair 30: only immutable coarse fields are shared; chunk carving keeps its original lattice and math.
        private sealed class WorldFields
        {
            internal WorldDrainage drainage;
            internal float[] cut, plain, strength, water;
            internal float[] halfWidth, ground; // Per solve cell, for drawing continuous channels.
            internal int[] downstream;
            internal float originX, originZ, mppX, mppZ;
            internal int resX;
            internal GraphPublication[] publications;
        }

        /// <summary>Builds or borrows revision-owned coarse channels, then samples and carves this chunk without changing authored detail.</summary>
        /// <param name="outputIndex">Zero for carved heights, one for the river mask.</param>
        /// <param name="tile">Captured chunk geometry, inputs and world memory owner.</param>
        /// <param name="stop">Optional requester cancellation; shared factories observe the world lifetime.</param>
        /// <returns>Independent chunk matrix, or null on cancellation; absent drainage passes through height or an empty mask.</returns>
        /// <exception cref="System.InvalidOperationException">Required live storage exceeds the budget, or a shared cache miss would block the UI thread.</exception>
        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            Matrix src = GetInputMatrix(tile, 0, stop);
            if (src == null) return tile.CreateMatrix();
            if (stop != null && stop.StopRequested) return null;

            WorldFields fields;
            if (tile.drainageCache != null && tile.Graph != null && contentHash != 0)
            {
                string key = tile.drainageCache.BuildInputKey(this, 0, tile, TileWindows.DrainageResolution(solveResolution),
                    Mathf.Max(0f, flatRoutingEpsilon), true) + "|river:" + id + "|h" + contentHash;
                fields = tile.drainageCache.GetOrComputeProduct(key, sharedStop => BuildWorldFields(tile, sharedStop), stop, tile);
            }
            else
            {
                // Unhashed authoring/test nodes may change in place; never cache them under an incomplete key.
                fields = BuildWorldFields(tile, stop);
                tile.TrackProductMemory(fields, id + ":world-river");
            }
            if (fields == null || stop != null && stop.StopRequested) return null;
            tile.ReplayPublications(fields.publications);
            if (fields.cut == null) return outputIndex == 1 ? src.Blank() : new Matrix(src);
            return ReadWorldFields(outputIndex, src, fields, stop);
        }

        private WorldFields BuildWorldFields(TileData tile, StopToken stop)
        {

            // needFlow: true - this node is the reason the flow pass exists. Without it
            // `dir` and `accum` are null and there is no network to trace.
            WorldDrainage wd = WorldDrainage.Solve(this, 0, tile,
                                                   TileWindows.DrainageResolution(solveResolution),
                                                   Mathf.Max(0f, flatRoutingEpsilon), true, stop);
            if (stop != null && stop.StopRequested) return null;

            // No solve (single tile, nothing connected) means no network. Pass the height
            // through untouched rather than inventing rivers from a world we cannot see.
            if (wd == null || wd.dir == null || wd.accum == null)
            {
                // 2026-12-04 audit: this is the first place a "no trenches" run can die, so
                // it is reported rather than passed through silently.
                ReportNetwork(tile, "NO WHOLE-WORLD DRAINAGE SOLVE - the Height input could not be pulled, so no network can exist",
                    wd, null, 0f, 0f, _lakeFootprints != null ? _lakeFootprints.Count : 0, null, 0, 0, 0f, 0f);
                return new WorldFields();
            }

            int resX = wd.resX, resZ = wd.resZ;
            int count = resX * resZ;
            if (count <= 0 || wd.height == null || wd.height.arr == null || wd.filled == null)
                return new WorldFields();
            if (wd.height.arr.Length < count || wd.filled.Length < count)
                return new WorldFields();

            // UC-T03-06: classification/record scratch remains admitted through publication.
            // UC-T03-10 (Phase 3.2): reserve the arrays that are actually live at peak (~120 B/cell:
            // isLake/namedLakeIds/water/lakeSourceCells 11, cut/plain/strength/halfW/depth/surface 24,
            // downstream/reachIds 12, waterCoarse 4, extractor channel/slope/lakeChannel/owner/inDegree/consumed 15,
            // design arrays 41, family cellReach/lakeBody/stack 12) plus headroom; the old 384 B/cell over-reserved 3x.
            using var outletMemory = tile.ReserveProductMemory(4096L + count * 136L);

            float sea = Mathf.Clamp01(seaLevel);

            // WHERE THE WATER ALREADY IS, so a reach ends at a mouth instead of running
            // on through a lake, and so a lake gets an outflow river below it.
            //
            // The lake test is NOT a bare pooled-depth check. It reuses
            // ContinentalRise.BuildBasinLift's classification, which also requires a basin
            // to span at least ContinentalRise.MinLakeAreaM2 before it counts as a lake -
            // the author's rule "where there is no lake is not a basin". Calling the same
            // routine the terrain pass calls is deliberate: if the river used a looser
            // definition it would treat dry hollows as lakes, end reaches in them, and
            // leave the trench stopping in the middle of dry ground. One definition of
            // "lake", shared, not two that can drift.
            bool[] ocean = SeaLevelFloor.FloodOceanFromEdges(wd.height.arr, resX, resZ, sea);
            if (stop != null && stop.StopRequested) return null;

            // FIX 2026-10-19: the lake test is now LOCAL to this node. It used to call
            // ContinentalRise.BuildBasinLift, a class outside the river system whose definition
            // of "lake" could flood large dry areas as water - and WATER IS NEVER CHANNEL, so every
            // cell it claimed silently lost its river. Here a lake is a connected pool of land cells
            // whose depression-fill depth is at least lakeBasinDepth and whose area is at least
            // MinLakeAreaCells solve cells. Nothing else is water but the sea.
            // UC-T03-07: epsilon is only for routing, never an artificial standing-water depth.
            WorldDrainage flat = WorldDrainage.Solve(this, 0, tile, TileWindows.DrainageResolution(solveResolution), 0f, false, stop);
            if (stop != null && stop.StopRequested) return null;
            if (flat == null) return new WorldFields();
            // D41 (2026-12-22): when the graph already placed real lakes (Lake Fill / Lake Basin
            // footprints pushed into the world), THOSE are the lakes. The local pool classifier
            // marked 57,900 solve cells (~22 km2 = 25% of the island) as "lake" from deep eroded
            // valleys, and because water is never channel every drainage tree was cut at ~4.6 km.
            // With the footprints as the only lakes the 8-12 km main rivers run uninterrupted.
            System.Collections.Generic.List<HeightOutputNode.LakeFootprint> placedLakes = _lakeFootprints;
            bool[] isLake = placedLakes != null && placedLakes.Count > 0
                ? new bool[count]
                : ClassifyLakes(flat, ocean, Mathf.Max(0f, lakeBasinDepth), resX, resZ, count, stop, lakeBodyLimit,
                    Mathf.Max(0f, lakeMinimumAreaSquareMetres), Mathf.Max(0f, lakeMaximumAreaSquareMetres));
            if (stop != null && stop.StopRequested) return null;

            // Lakes the author PLACED in the scene are water too, wherever the terrain says nothing about
            // a basin: rasterise their rings so no trench is cut through them.
            string[] namedLakeIds = new string[count]; // UC-T03-06: carry body identity alongside the existing water exclusion.
            var authoredLakeLevels = new System.Collections.Generic.Dictionary<string, float>(System.StringComparer.Ordinal); // UC-T03-07.
            if (placedLakes != null && placedLakes.Count > 0)
            {
                Vector2 cp0 = wd.height.PixelSize;
                float ox0 = wd.height.worldPos.x, oz0 = wd.height.worldPos.z;
                for (int f = 0; f < placedLakes.Count; f++)
                {
                    HeightOutputNode.LakeFootprint fp = placedLakes[f];
                    if (fp == null || fp.ringXZ == null || fp.ringXZ.Length < 3) continue;
                    // UC-T03-07: authored surface is captured with the same geometry/identity hash.
                    if (fp.hasSurfaceLevel && !string.IsNullOrEmpty(fp.bodyId))
                    {
                        if (authoredLakeLevels.TryGetValue(fp.bodyId, out float level) && level != fp.surfaceMetres)
                            throw new System.InvalidOperationException("Placed lake identity has inconsistent surface levels.");
                        authoredLakeLevels[fp.bodyId] = fp.surfaceMetres;
                    }
                    Bounds pb = fp.planBounds;
                    int x0 = Mathf.Max(0, Mathf.FloorToInt((pb.min.x - ox0) / cp0.x) - 1);
                    int x1 = Mathf.Min(resX - 1, Mathf.CeilToInt((pb.max.x - ox0) / cp0.x) + 1);
                    int z0 = Mathf.Max(0, Mathf.FloorToInt((pb.min.z - oz0) / cp0.y) - 1);
                    int z1 = Mathf.Min(resZ - 1, Mathf.CeilToInt((pb.max.z - oz0) / cp0.y) + 1);
                    for (int zz = z0; zz <= z1; zz++)
                        for (int xx = x0; xx <= x1; xx++)
                            if (PointInRing(fp.ringXZ, ox0 + xx * cp0.x, oz0 + zz * cp0.y))
                            {
                                int cell = zz * resX + xx;
                                isLake[cell] = true;
                                ocean[cell] = false; // UC-T03-07: captured placed water owns its footprint over terrain-derived ocean classification.
                                // UC-T03-06: overlapping named bodies need a resolved owner, not whichever list entry ran last.
                                if (string.IsNullOrEmpty(fp.bodyId)) continue;
                                if (namedLakeIds[cell] != null && namedLakeIds[cell] != fp.bodyId)
                                    throw new System.InvalidOperationException("Placed lake footprints have ambiguous overlapping body identities.");
                                namedLakeIds[cell] = fp.bodyId;
                            }
                }
            }

            bool[] water = new bool[count];
            int oceanCellCount = 0, lakeCellCount = 0;
            for (int i = 0; i < count; i++)
            {
                water[i] = ocean[i] || (isLake != null && isLake[i]);
                if (ocean[i]) oceanCellCount++;
                if (isLake != null && isLake[i]) lakeCellCount++;
            }

            // Task 37: derive the channel tree once, after classifying both kinds of receiving water.
            WorldDrainage readLattice = wd;
            wd = wd.RouteRiversOnGround(water, stop);
            if (stop != null && stop.StopRequested) return null;

            // -----------------------------------------------------------------
            // WORLD SCALING. Resolve the two absolute numbers into values this world
            // can actually produce a visible, proportioned river network from. See the
            // field block for why only the scale moves and the law does not.
            // -----------------------------------------------------------------
            float cellAreaM2 = wd.cellArea > 1e-6f ? wd.cellArea : 1f;
            float effectiveMinAreaM2 = Mathf.Max(0f, minDrainageAreaM2);
            float effectiveRunoff = Mathf.Max(0f, runoffMetresPerSecond);

            // The largest catchment THIS world actually has. Water cells are skipped:
            // accumulation keeps growing across a lake or the sea, and sizing the trunk
            // from an ocean cell would scale every river off the whole map's runoff.
            // Hoisted out of the scaling branch (2026-12-04) so the audit report can
            // always state it, and so the initiation floor below can see it.
            float maxAccumCells = 0f;
            for (int i = 0; i < count; i++)
            {
                if (water[i]) continue;
                if (wd.accum[i] > maxAccumCells) maxAccumCells = wd.accum[i];
            }

            float maxCatchmentM2 = Mathf.Max(cellAreaM2, maxAccumCells * cellAreaM2);

            if (scaleToWorld)
            {
                // Channel initiation as a FRACTION of the world, so the network reads at
                // the same density whatever the world measures. Floored at one solve cell:
                // a threshold below the grid cannot be resolved and would claim every cell.
                float worldAreaM2 = Mathf.Max(cellAreaM2, count * cellAreaM2);
                effectiveMinAreaM2 = Mathf.Max(cellAreaM2,
                                               Mathf.Clamp(channelInitiationFraction, 0.00005f, 0.2f)
                                               * worldAreaM2);

                // 2026-12-04 audit fix: a world whose OWN largest catchment is smaller than
                // the fraction asks for cannot grow a single head - every cell fails the hard
                // area floor, the extractor returns an empty network, and this node passes
                // the height through untouched ("the river network does nothing"). Scale the
                // floor down to the biggest catchment the solve actually found, half of it so
                // several heads qualify and the trunk still reads as the trunk. Worlds that
                // already clear the fraction are untouched (the Min keeps the larger ask).
                effectiveMinAreaM2 = Mathf.Min(effectiveMinAreaM2,
                                               Mathf.Max(cellAreaM2, maxCatchmentM2 * 0.5f));

                // Invert Leopold for the target width: w = C * q^E  =>  q = (w / C)^(1/E).
                // Clamped to the solver's own channel-width limits so the target cannot ask
                // for a river the geometry refuses to produce - which would silently scale
                // every tributary against a width the trunk never reaches.
                float worldSizeM = Mathf.Max(wd.height.PixelSize.x * resX, wd.height.PixelSize.y * resZ);
                float trunkWanted = autoTrunkWidth ? Mathf.Clamp(worldSizeM * 0.015f, 8f, 100f) : trunkChannelWidthMetres;
                float widthTarget = Mathf.Clamp(trunkWanted,
                                                RiverCourseSolver.MinChannelWidthM,
                                                RiverCourseSolver.MaxChannelWidthM);

                float qTrunk = Mathf.Pow(widthTarget / RiverCourseSolver.WidthDischargeCoeff,
                                         1f / RiverCourseSolver.WidthDischargeExponent);

                effectiveRunoff = qTrunk / maxCatchmentM2;
            }

            RiverNetworkOptions opt = new RiverNetworkOptions();
            opt.minDrainageAreaM2       = effectiveMinAreaM2;
            opt.slopeExponent           = Mathf.Max(0f, slopeExponent);
            opt.slopeAreaThreshold      = Mathf.Max(0f, slopeAreaThreshold);
            opt.runoffMetresPerSecond   = effectiveRunoff;
            opt.floodplainWidthMultiple = Mathf.Max(1f, floodplainWidthMultiple);
            opt.minReachCells           = Mathf.Max(1, minReachCells);
            // Third absolute number to move with the scale: C lives in square metres, so
            // the same Earth figure applied to a 4 km world demands an eighth of the map
            // for one channel head and grows nothing. The extractor re-derives it from
            // the world's own mean slope in this mode.
            opt.scaleThresholdToWorld   = scaleToWorld;
            opt.trunkAreaMultiple       = Mathf.Max(0f, trunkAreaMultiple);

            // D38: river families. When scaling to the world, keep only the trunk rivers
            // with their side rivers and streams; counts follow the WORLD AREA so the
            // number of rivers grows and shrinks with the map instead of being fixed.
            if (scaleToWorld && selectRiverFamilies)
            {
                // D39: one family per trunkReferenceAreaKm2 of WORLD area (default 25/7 km2 = 7 per
                // 25 km2 -> about 112 families on a 20 x 20 km world), then split by mouth type.
                float worldAreaKm2 = Mathf.Max(0.0001f, (count * cellAreaM2) / 1e6f);
                int families = Mathf.Clamp(Mathf.RoundToInt(worldAreaKm2 / Mathf.Max(0.05f, trunkReferenceAreaKm2)),
                                           1, Mathf.Clamp(maxTrunkRivers, 1, 512));
                int strays = quotaByMouthType ? Mathf.Clamp(Mathf.RoundToInt(families * Mathf.Clamp01(strayFamilyFraction)), 0, families - 1) : 0;
                int lakeGoal = quotaByMouthType ? Mathf.Clamp(Mathf.RoundToInt(families * Mathf.Clamp01(lakeFamilyFraction)), 0, families - strays) : 0;
                float worldSpanM = Mathf.Max(wd.height.PixelSize.x * resX, wd.height.PixelSize.y * resZ);
                float mppHint = (wd.height.PixelSize.x + wd.height.PixelSize.y) * 0.5f;

                // D42 (owner 2026-12-22): world-size adaptable, nothing hard-coded to 20 km. The count is SPAN
                // scaled: ONE big long main river per longRiverReferenceSpanKm of world side (5 km -> 1 big
                // river on a 5 x 5 km world, 4 on 20 x 20 km, 8 on 40 km; owner correction: "1 big river in
                // 5 by 5 km, so 4 big rivers in 20 km by 20 km"). The length bounds are SPAN fractions too
                // (0.6 / 0.667 of the world side -> 12 km / 8 km on 20 km, 3 km / 2 km on 5 km, 24 km / 16 km
                // on 40 km). Count is 0 (off) when Long Trunks is 0.
                float longSpanKm = Mathf.Max(0.5f, longRiverReferenceSpanKm > 0f ? longRiverReferenceSpanKm : 5f);
                int longCount = Mathf.Clamp(longTrunkRivers <= 0 ? 0 : Mathf.RoundToInt(worldSpanM / (longSpanKm * 1000f)), 0, Mathf.Clamp(maxTrunkRivers, 1, 512));
                int longMaxCells = Mathf.Max(8, Mathf.RoundToInt(worldSpanM * Mathf.Clamp(longRiverMaxLengthFraction, 0.1f, 0.9f) / Mathf.Max(1f, mppHint)));
                int longMinCells = Mathf.Clamp(Mathf.RoundToInt(longMaxCells * Mathf.Clamp(longRiverMinLengthFraction, 0.2f, 1f)), 1, longMaxCells);
                // D42 (owner 2026-12-22 correction): the family count is the TOTAL river count of the owner's base
                // math: 9 rivers per 25 km2 (0.36/km2) -> 144 on 20 x 20 km, and tributaries, streams and deltas
                // are NOT part of it ("the 144 does not include tributaries or deltas"). Of those 144, `longCount`
                // (span / 5 km: 1 on 5 km, 4 on 20 km) are the BIG long main rivers laid out by the design pass and
                // the rest (140 on 20 km) are ordinary small trunks with mouth quota 3 lake / 5 ocean / 1 stray per
                // 9 minus what the big rivers take. Family.cs keeps BOTH sets: long rivers first, then small trunks.
                opt.trunkCount = families;
                opt.lakeTrunkTarget = lakeGoal;
                opt.strayRiverCount = strays;
                opt.longTrunkCount = longCount;
                opt.longMinCells = longMinCells;
                opt.longMaxCells = longMaxCells;
                opt.lakeSourceCells = new bool[count];
                opt.lakeLongFraction = Mathf.Clamp01(lakeFamilyFraction);
                opt.strayLongFraction = Mathf.Clamp01(strayFamilyFraction);

                // D42 (owner): tributary hierarchy - a big river has 6 side tributaries x 4 streams, a small river
                // 4 x 3. Big-river deltas: at least 2 at every big river mouth, random up to 6 (ocean) / 4 (lake);
                // a small lake-draining river has a delta with a chance that grows with lake count and world size
                // (one in nine at the 10-lake / 20 km base: lakeDeltaChance = 1/9 on 20 km -> 1 of the 9 lake rivers).
                opt.sideRiversPerTrunk      = Mathf.Clamp(sideRiversPerTrunk, 0, 64);
                opt.streamsPerRiver         = Mathf.Clamp(streamsPerRiver, 0, 64);
                opt.longSideRiversPerTrunk  = Mathf.Clamp(longRiverSideRivers, 1, 8);
                opt.longStreamsPerRiver     = Mathf.Clamp(longRiverStreamsPerSide, 1, 8);
                opt.longDeltaMin            = 2;
                opt.longDeltaMaxOcean       = 6;
                opt.longDeltaMaxLake        = 4;
                float lakeScale = families / 144f; // 1 at the 20 km base world
                int lakeBodies = placedLakes != null && placedLakes.Count > 0 ? placedLakes.Count : Mathf.Max(1, lakeBodyLimit);
                float chance = (1f / 9f) * lakeScale * (lakeBodies / 10f); // 1/9 at the 10-lake, 20 km base
                opt.lakeDeltaChance         = Mathf.Clamp(chance, lakeGoal > 0 ? 1f / Mathf.Max(9, lakeBodies * 2) : 0f, 0.6f);

                // Trunk head spacing eases as the family count grows so 100+ families fit on the island.
                float spacing = worldSpanM / Mathf.Sqrt((float)Mathf.Max(1, families));
                opt.headSeparationMetres = Mathf.Clamp(spacing * 0.55f, 40f, worldSpanM * 0.03f);
                opt.strayMaxCells        = Mathf.Max(8, Mathf.RoundToInt(Mathf.Max(200f, strayMaxLengthMetres) / Mathf.Max(1f, mppHint)));
                opt.distributariesPerTrunk = Mathf.Clamp(distributariesPerTrunk, 0, 16);
                opt.deltaFraction        = Mathf.Clamp(deltaFraction, 0.02f, 0.6f);
            }
            opt.lakeCells            = isLake;

            // D42 (GWTS, owner 2026-12-22): designed long main rivers. Long main rivers 8-12 km on a 20 km world
            // (lengths as fractions of the world span, counts from world area) cannot all come from the natural
            // D8 tree on an eroded island, so the courses are laid out on the solved filled/ground surfaces and
            // installed into the routing before extraction; the extractor, family selection, delta builder and
            // downhill trench carve still validate and finish every one of them.
            if (opt.longTrunkCount > 0)
            {
                bool[] designChannel;
                int[] designDir; float[] designAccum; string designSummary;
                if (RiverNetworkExtractor.DesignLongRivers(wd, water, isLake, opt, stop, out designDir, out designAccum, out designChannel, out designSummary))
                {
                    wd = WorldDrainage.WithRouting(wd, designDir, designAccum);
                    opt.designedChannel = designChannel;
                    UnityEngine.Debug.Log("[UC River Network] designed: " + designSummary);
                }
                else
                {
                    UnityEngine.Debug.Log("[UC River Network] designed: none - " + designSummary);
                }
            }

            // UC-T03-07: classification, flat fill and routing share the existing world solve/cache owners.
            RiverOutletWater outletWater = RiverOutletWater.Capture(tile.RunId.WorldId, id, resX, resZ, ocean, isLake, namedLakeIds, stop);
            if (stop != null && stop.StopRequested) return null;
            var lakeSources = RiverNetworkExtractor.ResolveLakeOutlets(wd, flat, outletWater, authoredLakeLevels,
                sea, effectiveRunoff, generateLakeOutlets ? Mathf.Max(-1, maximumLakeOutletSources) : 0, stop);
            if (stop != null && stop.StopRequested) return null;
            RiverNetwork net = RiverNetworkExtractor.Extract(wd, opt, water, lakeSources, stop);
            if (stop != null && stop.StopRequested) return null;
            var publications = new System.Collections.Generic.List<GraphPublication>(2);
            // UC-T03-05: select once from the solved tree; a cached product replays the same immutable report.
            if (net != null && hierarchyTargets != null && hierarchyTargets.enabled)
            {
                // UC climate/memory repair: selection allocates by actual reach count, not every solve pixel.
                // Copied reaches borrow their cell lists; this scratch retires before raster publication.
                using var hierarchyMemory = tile.ReserveProductMemory(4096L + net.reaches.Count * 512L);
                net = RiverNetworkExtractor.SelectHierarchy(wd, net, hierarchyTargets, scaleToWorld, minOrderToCarve, stop);
                if (stop != null && stop.StopRequested) return null;
                if (net != null) publications.Add(new RiverHierarchyGraphPublication(id + ":hierarchy", net.hierarchy));
            }
            LakeOutletSnapshot lakeOutlets = RiverNetworkExtractor.BindLakeOutlets(wd, net, lakeSources,
                tile.RunId.WorldId, id, Mathf.Max(1, minOrderToCarve), stop);
            if (stop != null && stop.StopRequested) return null;
            if (net == null || net.reaches.Count == 0)
            {
                // UC-T03-07: closed/disabled lakes retain diagnostics even when no channel exists.
                if (lakeOutlets.Lakes.Count > 0)
                    publications.Add(new ChannelGraphPublication(id + ":channels", new float[count], new float[count], resX, resZ,
                        wd.height.worldPos.x, wd.height.worldPos.z, wd.height.PixelSize.x, wd.height.PixelSize.y, null, lakeOutlets));
                // 2026-12-04 audit: the decisive case. The report states the initiation area,
                // the world's own largest catchment and how many land cells clear the area, so
                // the next generation shows WHY no reach exists instead of leaving it to guess.
                ReportNetwork(tile, "NO CHANNEL TRACED - the extractor found no network above the initiation threshold",
                    wd, water, effectiveMinAreaM2, effectiveRunoff,
                    placedLakes != null ? placedLakes.Count : 0, net, 0, 0, 0f, 0f);
                return new WorldFields { publications = publications.ToArray() };
            }

            // -----------------------------------------------------------------
            // Rasterise the network onto the COARSE grid: how deep to cut, and a
            // channel strength. Reading a coarse field onto the chunk (below) is the
            // established seam-free pattern; a per-chunk trace would restart at
            // every border.
            //
            // Depth is computed PER CELL from that cell's own accumulated area, not
            // from the reach outlet, because downstream hydraulic geometry is the
            // whole point: a channel grows as its catchment grows.
            // -----------------------------------------------------------------
            float worldHeightM = wd.height.worldHeight > 1e-3f ? wd.height.worldHeight : 600f;
            float cellArea = cellAreaM2;
            // The SAME coefficient the extractor was given. Reading the raw field here
            // instead would size the trench from Earth's runoff while the network was
            // traced from the world-scaled one - the mask and the cut would disagree.
            float runoff = effectiveRunoff;
            float dScale = Mathf.Max(0f, depthScale);
            int minOrder = Mathf.Max(1, minOrderToCarve);

            Vector2 cpix = wd.height.PixelSize;
            float mppX = Mathf.Max(1e-3f, cpix.x);
            float mppZ = Mathf.Max(1e-3f, cpix.y);
            float mppAvg = (mppX + mppZ) * 0.5f;

            // Normalised depth to cut at each coarse cell, the shallower floodplain
            // bench, and the channel strength that becomes the River Mask. All zero
            // away from the network.
            float[] cutNorm = new float[count];
            float[] plainNorm = new float[count];
            float[] strength = new float[count];
            float[] pubHalfW = new float[count];   // published to RiverChannelRegistry (metres)
            float[] pubDepth = new float[count];
            int[] pubDownstream = new int[count]; // UC-T03-09: final profiles use the same directed stations as the carve.
            string[] pubReachIds = new string[count];
            float[] pubSurface = new float[count]; // UC-T03-09: source-lake levels are captured, never reconstructed from routing epsilon.
            for (int c = 0; c < count; c++) pubDownstream[c] = -1;
            for (int c = 0; c < count; c++) pubSurface[c] = float.NaN;
            foreach (var lake in lakeOutlets.Lakes)
                if (lake.Selected && lake.SourceCell >= 0) pubSurface[lake.SourceCell] = lake.SurfaceMetres;

            // UC-T04-06: only true headwaters taper; confluence/lake-fed sections retain clearance.
            var hasIncoming = new bool[net.reaches.Count];
            foreach (var link in net.reaches)
                if (link.downstream >= 0 && link.downstream < hasIncoming.Length) hasIncoming[link.downstream] = true;
            int carvedReaches = 0; // 2026-12-04 audit: counted for the per-generation report.
            for (int r = 0; r < net.reaches.Count; r++)
            {
                if (stop != null && stop.StopRequested) return null;

                RiverReach reach = net.reaches[r];
                if (reach.order < minOrder) continue;
                carvedReaches++;

                float sourceArcM = 0;
                bool spring = !hasIncoming[r] && !reach.distributary && reach.cells.Count > 0 &&
                    reach.cells[0] >= 0 && reach.cells[0] < count && float.IsNaN(pubSurface[reach.cells[0]]);
                string reachId = reach.cells.Count > 0 ? id + ":reach:" + reach.cells[0] : null; // UC memory repair: one shared immutable identity per reach.

                for (int k = 0; k < reach.cells.Count; k++)
                {
                    int c = reach.cells[k];
                    if (c < 0 || c >= count) continue;
                    if (water[c]) continue;        // inside a lake/sea: its own bed owns it

                    // Area -> discharge -> Leopold width/depth with the Shields floor.
                    // D39: a delta distributary is credited with the share of its trunk it carries.
                    float areaM2 = reach.distributary && reach.creditAreaM2 > 0f ? reach.creditAreaM2 : wd.accum[c] * cellArea;
                    float q = runoff * areaM2;

                    // Along-flow slope from the filled surface, in metres per metre: the
                    // slope the hydraulic geometry is written against.
                    float s = 0f;
                    // `wd.dir` is a D8 direction CODE 0..7, not a cell index - resolve it
                    // through Hydrology, never by indexing `filled` with it directly.
                    int d = Hydrology.DownstreamCell(wd.dir, c, resX, resZ);
                    pubDownstream[c] = d; // UC-T03-09: shared junction identity follows its downstream reach.
                    if (reach.distributary) pubDownstream[c] = k + 1 < reach.cells.Count ? reach.cells[k + 1] : -1; // D39: delta branch follows its own path
                    pubReachIds[c] = reachId;
                    if (d >= 0)
                    {
                        float dz = wd.filled[c] - wd.filled[d];
                        if (dz < 0f) dz = 0f;
                        float rx = ((d % resX) - (c % resX)) * mppX;
                        float rz = ((d / resX) - (c / resX)) * mppZ;
                        float run = Mathf.Sqrt(rx * rx + rz * rz);
                        if (run > 1e-4f) s = (dz * worldHeightM) / run;
                    }

                    float halfW, depthM;
                    RiverCourseSolver.HydraulicGeometry(q, s, out halfW, out depthM);

                    // Depth floor: a reach must be deep enough to SEE. Scaled with the width so a
                    // trunk is still deeper than a brook, but never below the floor.
                    // Floor proportional to width: a 1.5 m stream gets ~0.6 m, never a 1.2 m slot; only a real river reaches the full floor.
                    float depthWithFloor = Mathf.Max(depthM * dScale, Mathf.Min(Mathf.Max(0f, minTrenchDepthMetres), 0.4f * halfW * 2f));
                    // D39: a stray river's trench fades into the ground over its last few cells,
                    // as if it sinks underground, instead of stopping with a blunt wall.
                    if (reach.end == RiverReachEnd.Sink && reach.stray)
                    {
                        int tail = Mathf.Min(8, Mathf.Max(1, reach.cells.Count / 3));
                        int fromEnd = reach.cells.Count - 1 - k;
                        if (fromEnd < tail)
                        {
                            float fade = Mathf.SmoothStep(0.12f, 1f, (fromEnd + 1f) / (tail + 1f));
                            depthWithFloor *= fade;
                            halfW *= fade;
                        }
                    }
                    if (spring)
                    {
                        if (k > 0)
                        {
                            int previous = reach.cells[k - 1];
                            float dx = (c % resX - previous % resX) * mppX, dz = (c / resX - previous / resX) * mppZ;
                            sourceArcM += Mathf.Sqrt(dx * dx + dz * dz);
                        }
                        float onset = Mathf.SmoothStep(0, 1, sourceArcM / Mathf.Max(2 * mppAvg, halfW * 4));
                        depthWithFloor = Mathf.Lerp(Mathf.Min(0.02f, depthWithFloor), depthWithFloor, onset);
                        halfW = Mathf.Lerp(Mathf.Min(halfW, mppAvg * 0.5f), halfW, onset);
                    }
                    float dNorm = depthWithFloor / worldHeightM;
                    if (dNorm > cutNorm[c]) cutNorm[c] = dNorm;
                    if (halfW > pubHalfW[c]) pubHalfW[c] = halfW;
                    if (depthWithFloor > pubDepth[c]) pubDepth[c] = depthWithFloor;

                    // Channel strength: 1 where the channel is at least a cell wide, and
                    // proportional below that, so a stream narrower than the solve grid
                    // reads as a partial channel instead of vanishing or over-claiming.
                    float occupancy = Mathf.Clamp01((halfW * 2f) / mppAvg);
                    if (occupancy > strength[c]) strength[c] = occupancy;

                    // Floodplain: a shallow bench beside the channel. Recorded as a much
                    // smaller cut so it eases the valley rather than trenching it.
                    float plain = dNorm * Mathf.Clamp01(floodplainDepthFraction);
                    if (plain > plainNorm[c]) plainNorm[c] = plain;
                }
            }
            if (stop != null && stop.StopRequested) return null;

            // D40: widen the coarse cut + wetted strength from the single centreline cell to the
            // hydraulic bankfull cross-section (a smooth U across pubHalfW), so a 100 m river on
            // a 20 km world carves a ~100 m valley floor instead of a 1-cell slot. Lower-only and
            // seam-free: the profile is a pure function of distance to the nearest channel cell.
            if (trenchBankMultiple > 0f)
            {
                float[] wideCut = (float[])cutNorm.Clone();
                float[] wideStrength = (float[])strength.Clone();
                float bankMul = Mathf.Max(0f, trenchBankMultiple);
                for (int c = 0; c < count; c++)
                {
                    if ((c & 8191) == 0 && stop != null && stop.StopRequested) return null;
                    float cutC = cutNorm[c];
                    if (cutC <= 0f) continue;
                    float halfCells = Mathf.Max(0f, pubHalfW[c] / mppAvg) * bankMul;
                    if (halfCells <= 0.25f) continue;
                    int r = Mathf.Clamp(Mathf.CeilToInt(halfCells * 1.35f), 1, 12);
                    int x0 = c % resX, z0 = c / resX;
                    float centreStrength = strength[c];
                    float bench = plainNorm[c];
                    for (int dz = -r; dz <= r; dz++)
                    {
                        int z = z0 + dz;
                        if (z < 0 || z >= resZ) continue;
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int x = x0 + dx;
                            if (x < 0 || x >= resX) continue;
                            float d = Mathf.Sqrt(dx * dx + dz * dz);
                            float t = d / halfCells;                    // 0 centre .. 1 at the bankfull edge
                            if (t > 1.35f) continue;
                            float cutProf, strProf;
                            if (t <= 0.62f)
                            {
                                // D45 (owner): flat river bed across the channel floor - a real river
                                // channel, not a V/cone that spikes up to the bank at the centre line.
                                cutProf = cutC;
                                strProf = 1f;
                            }
                            else if (t <= 1f)
                            {
                                float s = (t - 0.62f) / 0.38f;
                                float bankCut = Mathf.Max(bench, cutC * 0.22f);
                                cutProf = Mathf.Lerp(cutC, bankCut, Mathf.SmoothStep(0f, 1f, s)); // gentle bank slope
                                strProf = 1f;
                            }
                            else
                            {
                                float e = Mathf.Clamp01((1.35f - t) / 0.35f);
                                cutProf = Mathf.Max(bench, cutC * 0.22f) * e;          // feather onto the bank top
                                strProf = e;
                            }
                            int n = z * resX + x;
                            if (cutProf > wideCut[n]) wideCut[n] = cutProf;
                            float sVal = centreStrength * strProf;
                            if (sVal > wideStrength[n]) wideStrength[n] = sVal;
                        }
                    }
                }
                cutNorm = wideCut;
                strength = wideStrength;
            }

            // Task 37: align coarse hydraulic depths with the ground and floodplain cut at each directed station.
            float enforcedCapNorm = maxEnforcedCutMetres > 0f ? maxEnforcedCutMetres / Mathf.Max(1e-3f, worldHeightM) : float.PositiveInfinity;
            if (!EnforceDownhillTrench(wd.height.arr, cutNorm, plainNorm, pubDownstream, stop, null, enforcedCapNorm)) return null;
            // 2026-12-04 audit: the final cut is what the chunk reads, so report the cells it
            // actually lowers and how deep/far - the numbers a "no trench" question needs.
            int carvedCells = 0;
            float maxCutM = 0f, maxHalfWM = 0f;
            int deepestCell = -1;
            for (int c = 0; c < count; c++)
            {
                pubDepth[c] = cutNorm[c] * worldHeightM;
                if (cutNorm[c] > 0f)
                {
                    carvedCells++;
                    if (pubDepth[c] > maxCutM) { maxCutM = pubDepth[c]; deepestCell = c; }
                }
                if (pubHalfW[c] > maxHalfWM) maxHalfWM = pubHalfW[c];
            }
            // 2026-12-05 audit: the deepest carved cell in world space, for the locator.
            Vector3 deepestCutWorld = default;
            if (deepestCell >= 0)
                deepestCutWorld = wd.height.PixelToWorld(wd.height.rect.offset.x + deepestCell % resX,
                                                       wd.height.rect.offset.z + deepestCell / resX);

            // UC-T02-07: workers return channel metadata with their field; only the accepted terrain commit publishes it.
            // UC-T03-06: lake/sea identity and directed junctions use that same captured product and commit owner.
            RiverOutletTopology outlets = RiverNetworkExtractor.BuildOutlets(wd, net, outletWater, tile.RunId.WorldId, id,
                pubHalfW, pubDepth, minOrder, stop);
            if (stop != null && stop.StopRequested) return null;
            publications.Add(new ChannelGraphPublication(id + ":channels", pubHalfW, pubDepth, resX, resZ,
                wd.height.worldPos.x, wd.height.worldPos.z, mppX, mppZ, outlets, lakeOutlets,
                pubDownstream, pubReachIds, wd.height.arr, wd.height.worldPos.y, wd.height.worldHeight, pubSurface)); // UC-T03-09.

            float[] waterCoarse = new float[count];
            for (int i = 0; i < count; i++)
                waterCoarse[i] = water[i] ? 1f : 0f;
            // 2026-12-04 audit: one console block per bake states exactly what this node
            // carved, so a "the trenches did not appear" report can be checked against the
            // generator itself instead of guessed at.
            ReportNetwork(tile, "carved", wd, water, effectiveMinAreaM2, effectiveRunoff,
                placedLakes != null ? placedLakes.Count : 0, net, carvedReaches, carvedCells,
                maxCutM, maxHalfWM, deepestCutWorld, oceanCellCount, lakeCellCount, pubHalfW, pubDepth, cutNorm);
            return new WorldFields { drainage = readLattice, cut = cutNorm, plain = plainNorm, strength = strength,
                water = waterCoarse, publications = publications.ToArray(),
                halfWidth = pubHalfW, downstream = pubDownstream, ground = readLattice.height.arr,
                originX = readLattice.height.worldPos.x, originZ = readLattice.height.worldPos.z,
                mppX = mppX, mppZ = mppZ, resX = resX };
        }

        /// <summary>
        /// 2026-12-04 audit: a single console block per generation stating what the
        /// whole-world solve produced - solve lattice, effective initiation area, the
        /// world's own largest catchment, how many land cells clear the area floor,
        /// traced reaches/orders and the cells the final cut actually lowers. Emission
        /// site: <see cref="BuildWorldFields"/>, which the shared drainage cache runs
        /// once per bake for every chunk (its key is chunk-independent); test/authoring
        /// nodes without a content hash stay silent so the suite log stays clean.
        /// </summary>
        private void ReportNetwork(TileData tile, string outcome, WorldDrainage wd, bool[] water,
                                   float minAreaM2, float runoff, int placedLakeCount, RiverNetwork net,
                                   int carvedReaches, int carvedCells, float maxCutM, float maxHalfWM,
                                   Vector3 deepestCutWorld = default, int oceanCells = -1, int lakeCells = -1,
                                   float[] stationHalfW = null, float[] stationDepth = null, float[] stationCut = null)
        {
            if (tile == null || tile.Graph == null || contentHash == 0) return;

            System.Text.StringBuilder b = new System.Text.StringBuilder(640);
            b.Append("[UC River Network] node ").Append(id).Append(": ").Append(outcome).Append('\n');

            float cellArea = wd != null && wd.cellArea > 1e-6f ? wd.cellArea : 0f;
            if (wd != null && wd.height != null)
            {
                float mpp = (wd.height.PixelSize.x + wd.height.PixelSize.y) * 0.5f;
                b.Append("  solve      : ").Append(wd.resX).Append('x').Append(wd.resZ)
                 .Append(", ").Append(mpp.ToString("0.###")).Append(" m/cell");
                if (cellArea > 0f)
                    b.Append(", ").Append((cellArea * wd.resX * wd.resZ / 1e6f).ToString("0.##")).Append(" km2 world");
                b.Append('\n');
            }

            if (cellArea > 0f && minAreaM2 > 0f && wd.accum != null)
            {
                int landCells = 0, qualifying = 0, waterCells = 0;
                float maxAccum = 0f;
                for (int i = 0; i < wd.accum.Length; i++)
                {
                    if (water != null && i < water.Length && water[i]) { waterCells++; continue; }
                    landCells++;
                    if (wd.accum[i] > maxAccum) maxAccum = wd.accum[i];
                    if (wd.accum[i] * cellArea >= minAreaM2) qualifying++;
                }
                b.Append("  initiation : area ").Append((minAreaM2 / 1e6f).ToString("0.####"))
                 .Append(" km2 (fraction ").Append(channelInitiationFraction.ToString("0.####"))
                 .Append(", scale ").Append(scaleToWorld ? "on" : "off")
                 .Append("), runoff ").Append(runoff.ToString("0.###E+0")).Append(" m/s")
                 .Append('\n');
                b.Append("  catchment  : max ").Append(maxAccum.ToString("0")).Append(" cells (")
                 .Append((maxAccum * cellArea / 1e6f).ToString("0.####")).Append(" km2), ")
                 .Append(qualifying).Append(" of ").Append(landCells)
                 .Append(" land cells at or above the area floor")
                 .Append('\n');
                b.Append("  water      : ").Append(waterCells).Append(" cell(s) flagged as sea/lake");
                if (oceanCells >= 0 || lakeCells >= 0)
                    b.Append(" (ocean ").Append(oceanCells).Append(", lake ").Append(lakeCells).Append(')');
                b.Append(", ").Append(placedLakeCount).Append(" placed lake footprint(s)")
                 .Append('\n');
            }

            int reaches = net != null ? net.reaches.Count : 0;
            b.Append("  network    : ").Append(reaches).Append(" reach(es), max order ")
             .Append(net != null ? net.MaxOrder() : 0).Append(", ")
             .Append(net != null ? net.channelCellCount : 0).Append(" channel cell(s) in the mask, ")
             .Append(carvedReaches).Append(" carved at order >= ").Append(Mathf.Max(1, minOrderToCarve))
             .Append('\n');
            if (net != null && net.rawReachCount > 0)
                b.Append("  raw        : ").Append(net.rawReachCount).Append(" reach(es) before selection, max order ")
                 .Append(net.rawMaxOrder).Append(", ").Append(net.rawWaterTerminals).Append(" water mouth(s), ")
                 .Append(net.rawSinkTerminals).Append(" sink/edge terminal(s), ")
                 .Append(net.rawLinkedLakeMouths).Append(" lake mouth(s) linked through spill, ")
                 .Append(net.rawSpillTrees).Append(" lake-source tree(s)")
                 .Append('\n');
            if (net != null && net.familyTrunks > 0)
                b.Append("  families   : ").Append(net.familyTrunks).Append(" trunk(s) (")
                 .Append(net.familyLakeTrunks).Append(" lake, ").Append(net.familyOceanTrunks).Append(" sea, ")
                 .Append(net.familyStrays).Append(" stray), ")
                 .Append(net.familyRivers).Append(" side river(s), ")
                 .Append(net.familyStreams).Append(" stream(s), ")
                 .Append(net.familyDistributaries).Append(" delta distributary(ies) kept")
                 .Append('\n');            if (net != null && (net.familyLongTrunks > 0 || net.rawLongestStemM > 0f))
            {
                // D41: "longest selected" is the WHOLE main stem of a long river (the chain of
                // role-2 / role-6 reaches linked by downstream), not the longest single reach.
                float longestM = 0f;
                int nr = net.reaches.Count;
                int[] upRev = new int[nr];
                for (int r = 0; r < nr; r++) upRev[r] = -1;
                for (int r = 0; r < nr; r++)
                {
                    RiverReach rr0 = net.reaches[r];
                    int role0 = rr0.familyRole;
                    if (rr0.distributary || (role0 != 2 && role0 != 6)) continue;
                    int d0 = rr0.downstream;
                    if (d0 >= 0 && d0 < nr && net.reaches[d0].familyRole == role0 && !net.reaches[d0].distributary) upRev[d0] = r;
                }
                float mppAvgSel = (wd.height.PixelSize.x + wd.height.PixelSize.y) * 0.5f;
                for (int r = 0; r < nr; r++)
                {
                    RiverReach rr0 = net.reaches[r];
                    if (rr0.distributary || (rr0.familyRole != 2 && rr0.familyRole != 6)) continue;
                    int len = 0, cur = r, guard = 0;
                    while (cur >= 0 && guard++ <= nr) { len += net.reaches[cur].cells.Count; cur = upRev[cur]; }
                    float lenM = len * mppAvgSel;
                    if (lenM > longestM) longestM = lenM;
                }
                b.Append("  long rivers: ").Append(net.familyLongTrunks).Append(" long main river(s) (")
                 .Append(net.familyLongLake).Append(" lake (").Append(net.familyLongLakeSource)
                 .Append(" lake-source), ").Append(net.familyLongSea).Append(" sea-mouth, ")
                 .Append(net.familyLongStray).Append(" stray), target ")
                 .Append((net.familyLongTargetM / 1000f).ToString("0.0")).Append(" km (min ")
                 .Append((net.familyLongMinM / 1000f).ToString("0.0")).Append(" km), longest selected ")
                 .Append((longestM / 1000f).ToString("0.0")).Append(" km, raw longest stem ")
                 .Append((net.rawLongestStemM / 1000f).ToString("0.0")).Append(" km")
                 .Append('\n');
            }
            // 2026-12-05 audit: "no downhill exit" is the fragmentation fingerprint. Every
            // such land cell ends a flow path, so the accumulation (and the channel mask)
            // breaks there no matter how low the initiation floor is.
            if (wd != null && wd.dir != null && water != null && wd.dir.Length >= water.Length)
            {
                int pits = 0;
                int n = Mathf.Min(wd.dir.Length, water.Length);
                for (int i = 0; i < n; i++)
                    if (!water[i] && wd.dir[i] < 0) pits++;
                int longest = 0;
                if (net != null)
                    for (int r = 0; r < net.reaches.Count; r++)
                        if (net.reaches[r].cells.Count > longest) longest = net.reaches[r].cells.Count;
                b.Append("  flow       : ").Append(pits).Append(" land cell(s) with no downhill exit, longest reach ")
                 .Append(longest).Append(" cell(s)")
                 .Append('\n');
            }
            b.Append("  trench     : ").Append(carvedCells).Append(" cell(s) lowered, deepest ")
             .Append(maxCutM.ToString("0.##")).Append(" m, widest ")
             .Append((maxHalfWM * 2f).ToString("0.##")).Append(" m (floor ")
             .Append(Mathf.Max(0f, minTrenchDepthMetres).ToString("0.##")).Append(" m)")
             .Append('\n');
            if (reaches == 0)
                b.Append("  consequence: no reach exists, so the Height output passes through untouched and ")
                 .Append("no trench can appear in any chunk.")
                 .Append('\n');
            // 2026-12-05 owner request: the console cannot fly the camera by itself, so the
            // line carries a clickable link into the locator tool window. The Console renders
            // rich text; the link is clicked in the message's detail pane (select the entry
            // first). Same window is reachable from Tools > Universe Creator.
            if (UnityEngine.Application.isEditor)
                b.Append("  locate     : <a data=\"uc-river-frame\">[frame the river network in the Scene view]</a>")
                 .Append("  (select this message first, then click the link; menu: Tools > Universe Creator > River Network Overlay)")
                 .Append('\n');
            else
                b.Append("  locate     : Editor only - Tools > Universe Creator > River Network Overlay")
                 .Append('\n');

            StoreLocatorSnapshot(wd, net, carvedReaches, carvedCells, maxCutM, maxHalfWM, deepestCutWorld, stationHalfW, stationDepth, stationCut);
            Debug.Log(b.ToString());
        }

        /// <summary>2026-12-05: keep the last mask in world space for the Editor locator
        /// window. Bounded by the solve lattice (one point per mask cell), so a huge future
        /// mask is still a few MB at most; nothing is drawn from a Player build.</summary>
        private void StoreLocatorSnapshot(WorldDrainage wd, RiverNetwork net, int carvedReaches,
                                          int carvedCells, float maxCutM, float maxHalfWM,
                                          Vector3 deepestCutWorld, float[] stationHalfW = null,
                                          float[] stationDepth = null, float[] stationCut = null)
        {
            var snap = new RiverNetworkDiagnostics.Snapshot
            {
                nodeId = id,
                utc = System.DateTime.UtcNow,
                resX = wd != null ? wd.resX : 0,
                resZ = wd != null ? wd.resZ : 0,
                cellSize = wd != null && wd.height != null
                    ? (wd.height.PixelSize.x + wd.height.PixelSize.y) * 0.5f : 0f,
                reachCount = net != null ? net.reaches.Count : 0,
                maxOrder = net != null ? net.MaxOrder() : 0,
                maskCells = net != null ? net.channelCellCount : 0,
                carvedCells = carvedCells,
                carvedReaches = carvedReaches,
                deepestCutM = maxCutM,
                widestM = maxHalfWM * 2f,
                deepestCut = deepestCutWorld
            };

            if (wd != null && wd.height != null && net != null &&
                net.channelCellList != null && net.channelCellList.Length > 0)
            {
                int[] list = net.channelCellList;
                float[] pts = new float[list.Length * 3];
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int k = 0; k < list.Length; k++)
                {
                    int cell = list[k];
                    int x = cell % wd.resX, z = cell / wd.resX;
                    Vector3 w = wd.height.PixelToWorld(wd.height.rect.offset.x + x, wd.height.rect.offset.z + z);
                    pts[k * 3] = w.x; pts[k * 3 + 1] = w.y; pts[k * 3 + 2] = w.z;
                    min = Vector3.Min(min, w); max = Vector3.Max(max, w);
                }
                snap.channelWorld = pts;
                snap.maskBounds = new Bounds((min + max) * 0.5f, max - min);
            }
            else
            {
                snap.maskBounds = new Bounds(deepestCutWorld, Vector3.one);
            }

            // D20 (2026-12-19): keep the solved ground (the node's Height input) for Editor tools that
            // author courses against the real terrain. Editor diagnostics only; a bounded copy of the
            // solve lattice (about 4 MB at 1024x1024).
            if (wd != null && wd.height != null && wd.height.arr != null && wd.resX > 0 && wd.resZ > 0 &&
                wd.height.arr.Length >= wd.resX * wd.resZ)
            {
                float[] g = new float[wd.resX * wd.resZ];
                System.Array.Copy(wd.height.arr, g, g.Length);
                Vector3 go = wd.height.PixelToWorld(wd.height.rect.offset.x, wd.height.rect.offset.z);
                snap.ground = g;
                snap.groundOriginX = go.x; snap.groundOriginY = go.y; snap.groundOriginZ = go.z;
                snap.groundWorldHeight = wd.height.worldHeight > 1e-3f ? wd.height.worldHeight : 600f;
                snap.groundCellX = wd.height.PixelSize.x; snap.groundCellZ = wd.height.PixelSize.y;
            }

            // D41: continuous trench courses for the overlay: every carved reach as a world-space
            // polyline with its width, depth and role (2 long main river, 3 side, 4 stream, 5 delta, 6 stray).
            if (wd != null && wd.height != null && net != null && net.reaches != null && net.reaches.Count > 0)
            {
                int rc = net.reaches.Count;
                int totalPts = 0;
                for (int r = 0; r < rc; r++)
                {
                    RiverReach rr = net.reaches[r];
                    if (rr.order >= Mathf.Max(1, minOrderToCarve) && rr.cells != null && rr.cells.Count >= 2) totalPts += rr.cells.Count;
                }
                if (totalPts > 0)
                {
                    float[] rw = new float[totalPts * 3];
                    float[] rhw = new float[totalPts];
                    float[] rdp = new float[totalPts];
                    int[] starts = new int[rc + 1];
                    int[] roles = new int[rc];
                    int[] lengths = new int[rc];
                    int w = 0;
                    Vector2 pix = wd.height.PixelSize;
                    float ox = wd.height.worldPos.x, oy = wd.height.worldPos.y, oz = wd.height.worldPos.z;
                    float wh = wd.height.worldHeight > 1e-3f ? wd.height.worldHeight : 600f;
                    for (int r = 0; r < rc; r++)
                    {
                        starts[r] = w;
                        RiverReach rr = net.reaches[r];
                        roles[r] = rr.familyRole;
                        if (rr.order < Mathf.Max(1, minOrderToCarve) || rr.cells == null || rr.cells.Count < 2) { starts[r + 1] = w; continue; }
                        for (int k = 0; k < rr.cells.Count; k++)
                        {
                            int cell = rr.cells[k];
                            if (cell < 0 || cell >= wd.resX * wd.resZ) continue;
                            int x = cell % wd.resX, z = cell / wd.resX;
                            float cutN = stationCut != null && cell < stationCut.Length ? stationCut[cell] : 0f;
                            rw[w * 3] = ox + x * pix.x;
                            rw[w * 3 + 1] = oy + (wd.height.arr[cell] - cutN) * wh;
                            rw[w * 3 + 2] = oz + z * pix.y;
                            rhw[w] = stationHalfW != null && cell < stationHalfW.Length ? stationHalfW[cell] : 0f;
                            rdp[w] = stationDepth != null && cell < stationDepth.Length ? stationDepth[cell] : 0f;
                            w++;
                        }
                        starts[r + 1] = w;
                        lengths[r] = w - starts[r];
                    }
                    snap.reachWorld = rw;
                    snap.reachHalfWidth = rhw;
                    snap.reachDepth = rdp;
                    snap.reachStarts = starts;
                    snap.reachRoles = roles;
                    snap.reachLengths = lengths;
                    int nLong = 0, nStray = 0, nSide = 0, nStream = 0, nDelta = 0;
                    for (int r = 0; r < rc; r++)
                    {
                        if (roles[r] == 2) nLong++; else if (roles[r] == 6) nStray++; else if (roles[r] == 3) nSide++;
                        else if (roles[r] == 4) nStream++; else if (roles[r] == 5) nDelta++;
                    }
                    snap.longRivers = nLong; snap.strayRivers = nStray; snap.sideRivers = nSide;
                    snap.streamCount = nStream; snap.deltaCount = nDelta;
                    snap.longTargetM = net.familyLongTargetM;
                }
            }
            RiverNetworkDiagnostics.Last = snap;
            RiverNetworkDiagnostics.Persist(snap);
        }

        // Topological order handles confluences before either downstream station is finalized.
        // Standing water and filtered reaches own their terrain, so only active channel cuts are deepened.
        internal static bool EnforceDownhillTrench(float[] ground, float[] cut, float[] plain, int[] downstream,
            StopToken stop, float[] stations = null, float maxEnforcedCutNorm = float.PositiveInfinity)
        {
            int count = cut.Length;
            float[] active = stations ?? cut;
            var incoming = new byte[count]; // The D8 stencil has at most eight incoming stations.
            var ready = new int[count];
            int head = 0, tail = 0;
            for (int c = 0; c < count; c++)
            {
                if ((c & 8191) == 0 && stop != null && stop.StopRequested) return false;
                int next = downstream[c];
                if (active[c] > 0 && next >= 0 && active[next] > 0) incoming[next]++;
            }
            for (int c = 0; c < count; c++)
                if (active[c] > 0 && incoming[c] == 0) ready[tail++] = c;
            while (head < tail)
            {
                if ((head & 8191) == 0 && stop != null && stop.StopRequested) return false;
                int c = ready[head++], next = downstream[c];
                if (next < 0 || active[next] <= 0) continue;
                float bed = ground[c] - (cut[c] + (plain == null ? 0f : plain[c]));
                float shoulder = plain == null ? 0f : plain[next];
                float want = ground[next] - shoulder - bed;
                // D41: cap the enforced deepening so a routed path over rising ground cannot dig a canyon.
                if (want > maxEnforcedCutNorm) want = Mathf.Max(cut[next], maxEnforcedCutNorm);
                cut[next] = Mathf.Max(cut[next], want);
                if (--incoming[next] == 0) ready[tail++] = next;
            }
            return true;
        }

        /// <summary>Narrowest half width drawn, so a channel always spans several height samples.</summary>
        private const float MinimumHalfWidthMetres = 8f;

        private Matrix ReadWorldFields(int outputIndex, Matrix src, WorldFields fields, StopToken stop)
        {
            WorldDrainage wd = fields.drainage;
            // Channels are drawn as continuous segments at chunk resolution. Stretching the coarse
            // per-cell cut onto the chunk gave a row of pointed pits ("teeth") along diagonal runs.
            int n = src.arr.Length;
            float[] chunkCut = new float[n];
            float[] channel = new float[n];
            if (fields.halfWidth != null)
            {
                Vector2 step = src.PixelSize;
                RiverChannelStamp.Stamp(fields.cut, fields.halfWidth, fields.downstream, fields.ground,
                    fields.resX, fields.originX, fields.originZ, fields.mppX, fields.mppZ,
                    src.arr, src.rect.size.x, src.rect.size.z, src.worldPos.x, src.worldPos.z, step.x, step.y,
                    MinimumHalfWidthMetres, Mathf.Max(0f, naturalRuggedness), naturalSeed * 0.713f,
                    chunkCut, channel, stop == null ? (System.Func<bool>)null : () => stop.StopRequested);
            }
            if (stop != null && stop.StopRequested) return null;

            if (outputIndex == 1)
            {
                Matrix mask = src.Blank();
                System.Array.Copy(channel, mask.arr, n);
                return mask;
            }

            float[] chunkPlain = wd.ReadAtChunk(fields.plain, src, WorldRead.Bilinear, stop);
            if (stop != null && stop.StopRequested) return null;

            // Where the coarse grid says WATER (sea, a basin lake, a placed lake), read it onto the chunk and
            // switch the cut off there: a trench runs DOWN TO a shore and stops, never through the water. The
            // bilinear read is what makes the stop line smooth rather than cell-stepped.
            float[] chunkWater = wd.ReadAtChunk(fields.water, src, WorldRead.Bilinear, stop);
            if (stop != null && stop.StopRequested) return null;

            Matrix dst = new Matrix(src);
            // UC-T03-02: retain pre-trench ground for terminal guards; published inputs stay immutable.
            dst.trenchReference = src.trenchReference ?? src;

            // Natural variation is evaluated at CHUNK resolution from WORLD coordinates, so it is
            // identical on both sides of a chunk border (no seams) and far finer than the coarse grid
            // the network is solved on. It scales the cut (never adds ground) and is zero where
            // there is no river, so nothing appears away from the channel.
            Vector2 px = dst.PixelSize;
            float ox = dst.worldPos.x, oz = dst.worldPos.z;
            int sx = Mathf.Max(1, dst.rect.size.x);
            float rug = Mathf.Max(0f, naturalRuggedness);
            float sd = naturalSeed * 0.713f;

            for (int i = 0; i < n && i < chunkCut.Length; i++)
            {
                if (stop != null && (i & 8191) == 0 && stop.StopRequested) return null;

                float chan  = chunkCut[i];
                float plain = i < chunkPlain.Length ? chunkPlain[i] : 0f;
                if (chan <= 0f && plain <= 0f) continue;

                if (chunkWater != null && i < chunkWater.Length && chunkWater[i] > 0.02f)
                {
                    float keep = 1f - Mathf.SmoothStep(0.02f, 0.45f, chunkWater[i]);
                    chan *= keep; plain *= keep;
                    if (chan <= 0f && plain <= 0f) continue;
                }

                if (rug > 0f)
                {
                    float wx = ox + (i % sx) * px.x;
                    float wz = oz + (i / sx) * px.y;

                    // Floodplain variation only; the channel's own is applied when it is drawn.
                    float pool   = Mathf.PerlinNoise(wx * 0.020f + sd, wz * 0.020f - sd) - 0.5f;
                    // Bank wander: medium scale, moves where the trench wall falls off.
                    float wander = Mathf.PerlinNoise(wx * 0.060f - sd, wz * 0.060f + sd + 17f) - 0.5f;
                    // The flood plain is looser: benches and low spots at a different scale.
                    float plainScale = 1f + rug * (wander * 0.90f + pool * 0.50f);

                    plain *= Mathf.Max(0.20f, plainScale);
                }

                // The floodplain bench must not add a second dip inside the channel.
                if (chan > 0f) plain *= 1f - channel[i];

                // DEEPENING ONLY: the bed is a Min against the ground. Cutting below the
                // existing surface can only remove material, so the trench cannot build a
                // levee wall and cannot raise a valley floor.
                dst.arr[i] = dst.arr[i] - (chan + plain);
            }

            return dst;
        }
    }

    /// <summary>
    /// Shapes the BANKS of a river and reports the riparian bands beside it. Second half
    /// of the procedural river pair: River Network routes and trenches, this dresses the
    /// edges so a trench reads as a river valley instead of a slot cut in the ground.
    /// </summary>
    /// <remarks>
    /// WHY A SEPARATE NODE, AND WHY IT TAKES THE MASK RATHER THAN RE-SOLVING
    /// The bank bands are tens of metres wide. The network is solved on a whole-world
    /// coarse grid (one cell can be 100 m+ on a large world), which physically cannot
    /// resolve a 20 m bank - so banks must be computed at CHUNK resolution. Feeding this
    /// node the network's River Mask output does exactly that: the mask arrives already
    /// sampled onto the chunk lattice, and the lateral distance is then solved here at
    /// full fidelity. It also means the author can see and re-use the mask.
    ///
    /// The lateral distance comes from MatrixOperations.SpreadLinear - the SAME routine
    /// LakeBasinNode uses for its shore-to-deep field - rather than a new distance
    /// transform. Band classification is RiverBankZones.Classify, already the single
    /// definition of Channel / Waterline / Bank / Floodplain / Dry.
    ///
    /// LOWER-ONLY on the height output, like every other water carve in the project: a
    /// bank is eased by removing material, never by raising ground into a levee.
    /// </remarks>
    [System.Serializable]
    public class RiverBanksNode : Generator
    {
        public override string NodeName { get { return "River Banks"; } }
        public override NodeCategory Category { get { return NodeCategory.Modifier; } }

        public override string Tooltip
        {
            get
            {
                return "Eases the banks beside a river trench and outputs the riparian " +
                       "bands (waterline, bank, floodplain) for texture and scatter.";
            }
        }

        private static readonly Port[] Ins =
        {
            new Port("Height", PortType.Matrix, PortDirection.Input),
            new Port("River Mask", PortType.Matrix, PortDirection.Input)
        };

        private static readonly Port[] Outs =
        {
            new Port("Height", PortType.Matrix, PortDirection.Output, true),
            new Port("Bank Mask", PortType.Matrix, PortDirection.Output, true)
        };

        public override Port[] GetInputs() { return Ins; }
        public override Port[] GetOutputs() { return Outs; }

        /// <summary>Metres of BANK beyond the water's edge - rock, grass, bank cover.</summary>
        public float bankBandMetres = 12f;

        /// <summary>Metres of FLOODPLAIN beyond the bank - larger riparian plants.</summary>
        public float floodplainMetres = 60f;

        /// <summary>
        /// Representative channel half-width in metres, for band classification. The
        /// network sizes the channel itself; this only tells the band maths where the
        /// water's edge sits relative to the mask it was handed.
        /// </summary>
        public float channelHalfWidthMetres = 8f;

        /// <summary>
        /// How much the bank band is eased DOWN toward the channel, as a fraction of
        /// world height. Small on purpose: a bank is a slope, not a second trench. 0
        /// leaves the terrain alone and outputs only the mask.
        /// </summary>
        public float bankEase = 0.004f;

        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            Matrix src = GetInputMatrix(tile, 0, stop);
            if (src == null) return tile.CreateMatrix();

            Matrix river = GetInputMatrix(tile, 1, stop);
            if (river == null)
                return outputIndex == 1 ? src.Blank() : new Matrix(src);
            if (stop != null && stop.StopRequested) return null;

            Vector2 ps = src.PixelSize;
            float mpp = Mathf.Max(1e-4f, (ps.x + ps.y) * 0.5f);

            float half  = Mathf.Max(0f, channelHalfWidthMetres);
            float bankM = Mathf.Max(0f, bankBandMetres);
            float plainM = Mathf.Max(0f, floodplainMetres);

            // Total metres the river's influence reaches beyond its centreline, converted
            // to the pixel run SpreadLinear works in.
            float reachM = half + bankM + plainM;
            float reachPixels = Mathf.Max(1f, reachM / mpp);

            // Distance outward from the channel: 1 inside the river, falling to 0 at the
            // edge of the river's influence. Same routine, same convention, as the lake
            // shore field in LakeBasinNode.
            Matrix spread = MatrixOperations.SpreadLinear(river, 0.5f, reachPixels);
            if (stop != null && stop.StopRequested) return null;

            Matrix outM = outputIndex == 1 ? src.Blank() : new Matrix(src);
            // UC-T03-02: the bank cut belongs to river relief, including when driven by an authored mask.
            if (outputIndex != 1) outM.trenchReference = src.trenchReference ?? src;
            int n = outM.arr.Length;
            float ease = Mathf.Max(0f, bankEase);
            int limit = Mathf.Min(n, spread.arr.Length);
            int resX = src.rect.size.x;

            // Every sample depends only on its own spread value and ground height, so rows
            // can run side by side in a World First build with the same values.
            System.Func<bool> cancelled = () => stop != null && stop.StopRequested;
            System.Action<int> cell = i =>
            {
                // Spread 1 -> at the channel, 0 -> at the far edge of the influence, so
                // lateral metres from the centreline is the complement scaled by reach.
                float s = Mathf.Clamp01(spread.arr[i]);
                if (s <= 0f) return;                        // beyond the river entirely

                float lateralM = (1f - s) * reachM;

                RiverBankZone zone = RiverBankZones.Classify(lateralM, half, bankM, plainM);

                if (outputIndex == 1)
                {
                    // Riparian influence for texture and scatter. Graded rather than a
                    // hard band id so a shader or a density curve can read it directly:
                    // strongest at the water's edge, fading out across the floodplain.
                    float v;
                    switch (zone)
                    {
                        case RiverBankZone.Channel:    v = 0f;   break;   // open water, not bank
                        case RiverBankZone.Waterline:  v = 1f;   break;
                        case RiverBankZone.Bank:       v = 0.75f; break;
                        case RiverBankZone.Floodplain: v = 0.35f; break;
                        default:                       v = 0f;   break;
                    }

                    // Feather within the band by the same lateral fraction, so the mask has
                    // no stair step where two bands meet.
                    if (v > 0f && reachM > 1e-3f)
                        v *= Mathf.Clamp01(1f - (lateralM - half) / Mathf.Max(1e-3f, bankM + plainM));

                    outM.arr[i] = Mathf.Clamp01(v);
                    return;
                }

                if (ease <= 0f) return;

                // Terrain: ease the BANK band down toward the channel so the trench lip is
                // a slope instead of a wall. Strongest just outside the water, releasing
                // across the floodplain. Lower-only.
                // The channel is lowered with its banks; leaving it out made a ridge down the middle.
                if (zone == RiverBankZone.Channel || zone == RiverBankZone.Bank ||
                    zone == RiverBankZone.Waterline || zone == RiverBankZone.Floodplain)
                {
                    float outside = Mathf.Max(0f, lateralM - half);
                    float span = Mathf.Max(1e-3f, bankM + plainM);
                    float t = Mathf.Clamp01(1f - outside / span);
                    float w = t * t * (3f - 2f * t);            // smoothstep, no crease
                    outM.arr[i] = outM.arr[i] - ease * w;
                }
            };

            if (resX > 0 && limit == n && n % resX == 0)
            {
                int rows = n / resX;
                WorldParallel.Rows(WorldFirstContext.Spacing > 0f, rows, cancelled, z =>
                {
                    int row = z * resX;
                    for (int x = 0; x < resX; x++) cell(row + x);
                });
            }
            else
            {
                for (int i = 0; i < limit; i++)
                {
                    if (stop != null && (i & 8191) == 0 && stop.StopRequested) return null;
                    cell(i);
                }
            }
            if (stop != null && stop.StopRequested) return null;

            return outM;
        }
    }
}
