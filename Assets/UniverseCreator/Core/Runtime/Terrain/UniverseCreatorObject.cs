// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 1: Terrain Core
//
//  File:    UniverseCreatorObject.cs
//  Purpose: Root component of a Universe Creator world. Owns the graph reference,
//           every world-level setting, and the async generation lifecycle.
//
//  THREADING CONTRACT
//  ------------------
//  RegenerateAsync() runs on the main thread. It null-checks the graph, calls
//  PrepareMainThread() on every node, snapshots all settings into a plain struct,
//  then hands that struct to Task.Run. The worker touches no UnityEngine.Object:
//  Graph's == operator and .name both marshal into native code, so they stay on
//  this side of the boundary.
//
//  This file must never reference UnityEditor - it ships in player builds. The
//  progress UI lives in AsyncProgressUI (editor assembly) and polls IsGenerating.
// -----------------------------------------------------------------------------

using System.Threading.Tasks;
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>How much resolution an interactive regeneration uses.</summary>
    public enum PreviewQuality
    {
        Draft = 0,   // quarter resolution - fastest feedback while dragging sliders
        Medium = 1,  // half resolution
        Full = 2     // full resolution
    }

    /// <summary>
    /// Immutable copy of everything the worker thread needs. Built on the main
    /// thread so the background evaluation never reads a live component.
    /// </summary>
    public struct GenerationSettings
    {
        public int seed;
        public int resolution;
        public float maxHeightMeters;
        public Vector3 worldSize;
        public Vector3 worldPos;
        internal Vector3 terrainSamplingAnchor;
        public Coord chunkCoord;
#if UNITY_EDITOR && UNITY_EDITOR_WIN
        internal ThermalErosionNative.Session nativeThermal;
#endif
    }

    // UC-T09-04: cell IDs are measured from the sampling anchor, not from the current outer edge.
    internal readonly struct TerrainGridLayout
    {
        internal readonly CoordRect Cells;
        internal readonly Vector3 Anchor;
        internal readonly float CellSize;

        internal TerrainGridLayout(CoordRect cells, Vector3 anchor, float cellSize)
        {
            Cells = cells;
            Anchor = anchor;
            CellSize = cellSize;
        }

        internal Vector3 MinCorner => Cells.offset == Coord.Zero ? Anchor : CellCorner(Cells.offset);

        internal Vector3 CellCorner(Coord cell) =>
            Anchor + new Vector3(cell.x * CellSize, 0f, cell.z * CellSize);

        internal Coord CellAt(float x, float z, float cellSize) =>
            new Coord(Mathf.FloorToInt((x - Anchor.x) / cellSize),
                Mathf.FloorToInt((z - Anchor.z) / cellSize));

        internal Coord CellAtIndex(int index) =>
            new Coord(Cells.offset.x + index % Cells.size.x, Cells.offset.z + index / Cells.size.x);

        internal int IndexOf(Coord cell) => Cells.Contains(cell)
            ? (cell.z - Cells.offset.z) * Cells.size.x + cell.x - Cells.offset.x
            : -1;
    }

    // UC-T09-04: preview and generation must classify cells on the same fixed lattice.
    internal readonly struct TerrainGrowthPlan
    {
        private readonly CoordRect original;
        internal CoordRect Original => original;
        internal readonly TerrainGridLayout Target;
        internal readonly CoordRect Protected;

        private TerrainGrowthPlan(TerrainGridLayout current, Coord size)
        {
            original = current.Cells;
            // Odd additions go east/north so increasing either target never moves an existing cell.
            Coord added = size - original.size;
            var target = new CoordRect(original.offset - new Coord(added.x / 2, added.z / 2), size);
            Target = new TerrainGridLayout(target, current.Anchor, current.CellSize);
            // Only old edges touched by a new band need to be rebuilt.
            Coord insetMin = new Coord(target.offset.x < original.offset.x ? 1 : 0,
                target.offset.z < original.offset.z ? 1 : 0);
            Coord insetMax = new Coord(target.Max.x > original.Max.x ? 1 : 0,
                target.Max.z > original.Max.z ? 1 : 0);
            Coord extent = original.size - insetMin - insetMax;
            Protected = new CoordRect(original.offset + insetMin,
                new Coord(Mathf.Max(0, extent.x), Mathf.Max(0, extent.z)));
        }

        internal int AddedCount => Target.Cells.Count - original.Count;
        internal int RebuildCount => original.Count - Protected.Count;
        internal bool NeedsGeneration(Coord cell) => Target.Cells.Contains(cell) && !Protected.Contains(cell);

        internal static bool TryCreate(TerrainGridLayout current, float widthMetres, float lengthMetres,
            out TerrainGrowthPlan plan, out string reason)
        {
            plan = default;
            float size = current.CellSize;
            if (float.IsNaN(size) || float.IsInfinity(size) || size <= 0f ||
                float.IsNaN(widthMetres) || float.IsNaN(lengthMetres) ||
                float.IsInfinity(widthMetres) || float.IsInfinity(lengthMetres))
            {
                reason = "Enter finite target dimensions in metres.";
                return false;
            }

            Coord currentSize = current.Cells.size;
            if (currentSize.x < 1 || currentSize.z < 1 ||
                widthMetres < currentSize.x * size || lengthMetres < currentSize.z * size)
            {
                reason = "Expansion requires keeping every existing row and column.";
                return false;
            }

            int limit = UniverseCreatorObject.MaxChunkCountPerSide;
            float maximum = limit * size;
            if (widthMetres > maximum || lengthMetres > maximum)
            {
                reason = "The target exceeds the terrain grid's cell limit per axis.";
                return false;
            }

            var cells = new Coord(CellsForSpan(widthMetres, size, limit), CellsForSpan(lengthMetres, size, limit));
            if (cells == currentSize)
            {
                reason = "Increase at least one dimension to add a row or column.";
                return false;
            }

            plan = new TerrainGrowthPlan(current, cells);
            reason = null;
            return true;
        }

        private static int CellsForSpan(float metres, float cellSize, int limit)
        {
            int cells = Mathf.Clamp(Mathf.FloorToInt(metres / cellSize), 1, limit);
            // Compare the actual float extent so a displayed exact span never rounds up twice.
            return cells < limit && cells * cellSize < metres ? cells + 1 : cells;
        }
    }

    /// <summary>
    /// Root component of a Universe Creator world. Owns the graph reference,
    /// world settings, chunk configuration, and triggers regeneration.
    /// </summary>
    [AddComponentMenu("Universe Creator/Universe Creator World")]
    [DisallowMultipleComponent]
    public class UniverseCreatorObject : MonoBehaviour
    {
        // UC-T06-06: persisted namespace differs from the scheduler's deliberately transient runtime lifetime.
        [SerializeField, HideInInspector] private string vegetationWorldId = System.Guid.NewGuid().ToString("N");
        internal string ReadVegetationIdentity()
        {
            if (string.IsNullOrEmpty(vegetationWorldId))
                throw new System.InvalidOperationException("Initialize this legacy world's vegetation identities explicitly before generation; snapshot capture does not change authoring.");
            // UC-T06-06: cloning a world can copy its namespace; do not silently change keys and lose the clone's saved edits.
            foreach (var candidate in UnityEngine.Object.FindObjectsByType<UniverseCreatorObject>(FindObjectsInactive.Include))
                if (candidate != this && candidate.vegetationWorldId == vegetationWorldId)
                    throw new System.InvalidOperationException("Two loaded worlds share a persistent vegetation namespace. Resolve the copied world identity and its edit migration before generation.");
            return vegetationWorldId;
        }

        // =====================================================================
        //  GRAPH
        // =====================================================================

        [Tooltip("The node graph that defines this world's terrain generation.")]
        public Graph graph;

        // =====================================================================
        //  WORLD SETTINGS
        // =====================================================================

        [Tooltip("Master seed. Every noise node offsets from this, so changing it " +
                 "reshuffles the whole world while keeping its character.")]
        public int seed = 12345;

        [Tooltip("World size in kilometres (per side).")]
        public float worldSizeKm = 4f;

        [Tooltip("Maximum world height in metres. A Matrix value of 1.0 maps to this.")]
        public float maxHeightMeters = 600f;

        [Tooltip("Heightmap resolution per chunk. Must be 2^n+1 for Unity terrain.")]
        public int resolution = 257;

        [Tooltip("Shifts the sampling window across the noise field without moving " +
                 "the world in the scene. Use it to hunt for a landscape you like.")]
        public Vector2 worldOriginOffset = Vector2.zero;

        // UC-T09-04: zero-size marks legacy worlds. The reference span fixes the
        // original square's cell-zero corner independently of the current bounds.
        [SerializeField, HideInInspector] private CoordRect savedTerrainCells;
        [SerializeField, HideInInspector] private float terrainGridReferenceSpanMetres;
        [SerializeField, HideInInspector] private float terrainGridCellSize;

        private bool HasSavedTerrainGrid => savedTerrainCells.size.x > 0 && savedTerrainCells.size.z > 0;

        // =====================================================================
        //  CTL-2: WORLD PRESET
        // =====================================================================

        [Tooltip("Optional World Preset asset. Fields whose override toggle is on are driven by " +
                 "the preset; clear the slot and your own values come back exactly as they were.")]
        public UCWorldPreset worldPreset;

        // The author's OWN values, captured the moment a preset takes over and restored the moment
        // it is cleared. Serialized so the restore survives a domain reload, a scene save and a
        // project close - a backup held only in memory would strand the author's numbers the first
        // time Unity recompiled while a preset was assigned.
        //
        // WHY APPLY-AND-BACKUP RATHER THAN READ-THROUGH. worldSizeKm and maxHeightMeters are read
        // in about forty places across the runtime and the inspectors. Routing all of them through
        // an Effective* property would mean editing ~25 runtime call sites (a real chance of
        // missing one) AND would leave the inspector showing an authored number while generation
        // used a different one. Writing the live fields instead keeps every existing reader
        // correct, untouched, and means the inspector shows the value actually in use.
        [SerializeField, HideInInspector] private bool presetBackupValid;
        [SerializeField, HideInInspector] private int presetBackupSeed;
        [SerializeField, HideInInspector] private float presetBackupWorldSizeKm;
        [SerializeField, HideInInspector] private float presetBackupMaxHeightMeters;
        [SerializeField, HideInInspector] private int presetBackupResolution;

        /// <summary>True while a preset is assigned and holding the author's values in reserve.</summary>
        public bool PresetIsDriving { get { return worldPreset != null && presetBackupValid; } }

        /// <summary>
        /// CTL-5. The world facts a node reads but never serializes, as one value, for the
        /// cross-bake product cache's key.
        ///
        /// A node's JSON does not contain the seed, the world size, the world height or the
        /// resolution - they live here. So changing one of them (by hand, or by swapping a
        /// World Preset) leaves every node's content hash untouched, and the retained cache
        /// would forward products solved under the old numbers. Folding this into the hash is
        /// what makes "I changed the world height" actually re-solve the graph.
        ///
        /// PURE READ: no side effects, so it is safe to call anywhere. It reads the LIVE
        /// fields, which means <see cref="ApplyWorldPreset"/> must have run first for a
        /// driven world - the bake does that explicitly before hashing.
        /// </summary>
        public ulong ComputeWorldFactsHash()
        {
            ulong salt = GraphContentHasher.WorldSalt(seed, resolution, maxHeightMeters, worldSizeKm);
#if UNITY_EDITOR
            if (pendingTerrainGrowth is TerrainGrowthPlan growth)
                return GraphContentHasher.AddTerrainGrid(salt, growth.Target.Cells, growth.Target.CellSize,
                    HasSavedTerrainGrid ? terrainGridReferenceSpanMetres : worldSizeKm * 1000f, worldOriginOffset);
#endif
            return HasSavedTerrainGrid
                ? GraphContentHasher.AddTerrainGrid(salt, savedTerrainCells, terrainGridCellSize,
                    terrainGridReferenceSpanMetres, worldOriginOffset)
                : salt;
        }

        /// <summary>
        /// CTL-2. Folds an assigned World Preset into the live world fields, and restores the
        /// author's own values when the slot is cleared. Called from <see cref="BuildSettings"/> -
        /// the one main-thread funnel every generation path runs through - and from OnValidate so
        /// the inspector reflects it immediately.
        /// </summary>
        /// <remarks>
        /// The backup is captured on the TRANSITION into "driven", not on every call, so applying
        /// twice cannot overwrite the reserve with already-driven values. That one detail is what
        /// makes "clearing it restores the component values" true rather than nearly true.
        ///
        /// Idempotent and allocation-free, so calling it per chunk costs nothing measurable.
        /// </remarks>
        public void ApplyWorldPreset()
        {
            if (worldPreset == null)
            {
                // Cleared: hand the author's own numbers back, once.
                if (presetBackupValid)
                {
                    seed = presetBackupSeed;
                    worldSizeKm = presetBackupWorldSizeKm;
                    maxHeightMeters = presetBackupMaxHeightMeters;
                    resolution = presetBackupResolution;
                    presetBackupValid = false;
                }
                return;
            }

            // Capture ONLY on the way in, or a second apply would back up the preset's own values
            // and the author's would be lost for good.
            if (!presetBackupValid)
            {
                presetBackupSeed = seed;
                presetBackupWorldSizeKm = worldSizeKm;
                presetBackupMaxHeightMeters = maxHeightMeters;
                presetBackupResolution = resolution;
                presetBackupValid = true;
            }

            // Every field is independently opted in, so a preset that only carries a world size
            // leaves the seed exactly as the author set it.
            if (worldPreset.overrideSeed) seed = worldPreset.seed;
            if (worldPreset.overrideWorldSizeKm) worldSizeKm = worldPreset.worldSizeKm;
            if (worldPreset.overrideMaxHeightMeters) maxHeightMeters = worldPreset.maxHeightMeters;
            if (worldPreset.overrideResolution) resolution = worldPreset.resolution;
        }

        // =====================================================================
        //  CHUNK SETTINGS (25+1 Virtual System)
        //
        //  Two numbers, deliberately separate, that a previous design fused into one:
        //
        //   - chunkSizeMeters is the AUTHORED source of truth: how big one tile is.
        //     The world is cut into as many tiles as it takes to cover it, so the tile
        //     stays the size the developer asked for whatever the world size. Setting
        //     it to 1000 gives 1 km tiles - a 9 km world is 9x9, a 5 km world is 5x5.
        //
        //   - chunkCountPerSide is DERIVED from the two above and cached here for the
        //     many consumers that read it. It is not authored any more; ValidateSettings
        //     overwrites it. This is "the +1": the whole-world subdivision, present in
        //     full only while authoring.
        //
        //   - residentWindowPerSide is "the 25": how many tiles stay loaded around the
        //     player at runtime. Fixed, NOT tied to world size, so a 40 km world streams
        //     the same small window a 5 km world does and never holds the whole world
        //     resident on a phone. The tiles outside it are parked (skeleton recycled),
        //     not destroyed, so walking back re-enables a surface with no re-bake.
        // =====================================================================

        [Tooltip("Metres per chunk - the authored source of truth. The chunk COUNT is " +
                 "derived from this and the world size, so a tile stays this size " +
                 "whatever the world size. 1000 = 1 km tiles.")]
        public float chunkSizeMeters = 1000f;

        [Tooltip("Derived: chunks per side = worldSize / chunkSize. Set by " +
                 "ValidateSettings, not authored. Read-only in the inspector.")]
        public int chunkCountPerSide = 5;

        [Tooltip("Resident streaming window per side at runtime - 'the 25'. Fixed, not " +
                 "tied to world size. 5 keeps a 5x5 window (radius 2) around the player. " +
                 "Odd only, so there is a single centre tile to keep the player in.")]
        public int residentWindowPerSide = 5;

#if UNITY_EDITOR && UNITY_EDITOR_WIN
        /// <summary>Use the Windows Editor thermal erosion kernel on the next rebuild. Unavailable kernels fall back to managed erosion.</summary>
        [SerializeField, HideInInspector] internal bool useNativeThermalErosion = true;
#endif

        [Tooltip("Stream a window around the player at runtime instead of holding the whole " +
                 "world. On by default. It only ever engages when the world is bigger than " +
                 "the resident window (a world that already fits stays whole either way), so " +
                 "small worlds pay nothing and only a large world streams. Untick to force a " +
                 "world to stay whole in play mode - only safe when it fits in memory.")]
        public bool streamingEnabled = true;

        // UC-T09-04: separate presentation/collision bounds; -1 retains the existing authored streaming policy.
        /// <summary>Visible cell radius inside runtime residency, -1 for the legacy window/buffer policy or 0–12 cells; landing and Visible region requests can extend it. Does not alter terrain generation resolution.</summary>
        [Tooltip("Visible cell radius inside the resident window. -1 retains the resident/buffer radius. Additional Visible region demands and landing requests can extend it.")]
        public int visibilityRadiusCells = -1;

        /// <summary>Collision radius inside runtime residency, -1 for legacy visual-LOD collision or 0–12 cells; landing/Collision requests can extend it. Host movement must await readiness before entering undemanded terrain.</summary>
        [Tooltip("Collision cell radius inside the resident window. -1 retains visible-LOD collision. Host movement must await accepted landing/collision demand before entering an unready cell.")]
        public int collisionRadiusCells = -1;

        /// <summary>Opt-in native TerrainData retirement outside runtime residency. Default false retains native parking; authored payloads restore through the existing commit pump.</summary>
        [Tooltip("Retire owned native terrain outside residency after capturing exact painting, holes and foliage. Imported TerrainData stays borrowed. Revisit requires native uploads; the host must await readiness.")]
        public bool retireDormantTerrain;

        /// <summary>Maximum dormant capture reservations in MiB per world, 8 to 256, also subject to ProductMemory. At most 64 payloads; refused cells retain native content.</summary>
        [Tooltip("Per-world dormant capture cap in MiB, including readback scratch. At most 64 holders. A full cache retains the native cell and reports a diagnostic rather than losing content.")]
        public int dormantTerrainBudgetMiB = 64;

        /// <summary>Opt-in distant terrain radius in cells, 0 disables and 1 to 32 draws accepted dormant terrain beyond residency. No collision or foliage is provided.</summary>
        [Tooltip("Distant display from saved dormant terrain; requires Retire Dormant Terrain. Keeps the full height/hole grid, with a 128-texel area-filtered paint map and no collider or foliage. Zero disables. Refused views report their memory cap.")]
        public int farTerrainRadiusCells;

        /// <summary>Per-world distant native terrain payload cap in MiB, 8 to 128; also bounded by shared ProductMemory and 16 views. Near terrain quality remains authored.</summary>
        [Tooltip("Native payload cap for at most 16 distant terrain views. Shared ProductMemory still applies. This is a distant display tier; near terrain, painting and foliage are restored unchanged.")]
        public int farTerrainBudgetMiB = 32;

        [Tooltip("High-LOD ring size (centre square). 3 gives 9 high-fidelity chunks.")]
        public int highLODRingSize = 3;

        [Tooltip("Buffer ring width. 1 precomputes one extra ring so streaming in " +
                 "never shows a seam or lets the player fall through.")]
        public int bufferRingWidth = 1;

        [Tooltip("Metres of player travel toward a chunk edge before the grid recentres.")]
        public float recenterThreshold = 0.5f;

        // =====================================================================
        //  TERRAIN SETTINGS
        // =====================================================================

        [Tooltip("Material applied to every generated terrain chunk. Leave null for Unity's default.")]
        public Material terrainMaterial;

        // ---------------------------------------------------------------
        //  ANGULAR-ERROR DENSITY (visual acuity, L-49 / Nyquist, L-50)
        //
        //  These replace an authored LOD curve. The terrain's heightmap pixel error
        //  is derived from the live camera and screen through Geometry/AngularError
        //  rather than read off a hand-tuned ramp, so the on-screen silhouette error
        //  it permits is the same on a phone and a monitor. See Geometry/AngularError
        //  and Geometry/TerrainDensityController.
        // ---------------------------------------------------------------

        [Tooltip("How many pixels of terrain silhouette error is acceptable. This is the one honest " +
                 "density dial: resolution- and FOV-independent. Lower = more triangles.")]
        [Range(0.25f, 8f)]
        public float acuityPixels = 1f;

        [Tooltip("Hard floor on the derived pixel error, in pixels. The derived value is never allowed " +
                 "below this even when the source heightmap could carry finer detail.")]
        [Range(0.25f, 20f)]
        public float pixelErrorFloor = 1f;

        [Tooltip("Only re-write the terrain pixel error when it moves more than this many pixels. " +
                 "Writing it rebuilds the patch LOD tree, so a still camera should write it zero times.")]
        [Range(0f, 4f)]
        public float densityHysteresis = 0.75f;

        [Tooltip("Metres from the world origin past which the world root is clamped back. A root far " +
                 "from the origin degrades float precision into jitter, z-fighting and cracks.")]
        public float maxWorldOriginDistance = 20000f;

        // ---------------------------------------------------------------
        //  DERIVED DRAW DISTANCES
        //
        //  basemapDistance, detailObjectDistance, treeDistance and treeBillboardDistance
        //  are NOT authored. Each is the range at which its own real-world feature drops
        //  below the shared acuityPixels budget, resolved once against the reference view
        //  in Geometry/AngularError. One dial - acuityPixels - therefore moves the whole
        //  level-of-detail envelope together, instead of four hand-tuned magic numbers
        //  drifting apart. RecomputeDerivedDistances() applies the model and
        //  ValidateSettings() calls it on every change. The sizes below are the finest
        //  detail each system is responsible for keeping resolvable; calibrated so the
        //  desktop default (acuityPixels = 1) reproduces the long-standing distances.
        // ---------------------------------------------------------------

        // ~1 m of ground-texture detail: past where a metre of splat detail falls under the
        // pixel budget, the composited layers are indistinguishable from the baked basemap.
        private const float BasemapDetailMetres = 1.07f;
        // A grass clump, ~8.5 cm across.
        private const float DetailFeatureMetres = 0.085f;
        // ~1 m of tree silhouette: below the budget the whole tree reads as a smudge, so cull it.
        private const float TreeSilhouetteMetres = 0.96f;
        // ~5 cm of tree depth relief - the parallax that separates a 3D mesh from a flat card.
        private const float TreeReliefMetres = 0.053f;


        [Tooltip("Derived (read-only): range past which the composited splat layers fall below the " +
                 "acuity budget and the low-res basemap takes over. Moves with Acuity Budget.")]
        public float basemapDistance = 1000f;

        [Tooltip("Terrain casts shadows. Disable on mobile for a large fill-rate win.")]
        public bool castShadows = true;

        [Tooltip("Render terrain via instancing. Requires a material that supports it.")]
        public bool drawInstanced = true;

        [Tooltip("Build a collider for generated chunks. Off = visual-only preview.")]
        public bool generateCollider = true;

        // ---------------------------------------------------------------
        //  NATIVE UNITY TERRAIN SETTINGS
        //
        //  These map one-to-one onto properties of the Terrain component and its
        //  TerrainData. They live here rather than being left at Unity's defaults
        //  because a chunk is created from script: nobody ever opens the terrain
        //  inspector to set them, so if this system does not drive them, they are
        //  silently whatever Unity happened to construct.
        //
        //  TerrainBuilder.ConfigureTerrain applies every one of them on each chunk
        //  after generation, so a change here reaches all 25 chunks at once.
        // ---------------------------------------------------------------

        [Tooltip("Physics material for the terrain collider — controls friction and bounce. Leave empty for Unity's default.")]
        public PhysicsMaterial terrainPhysicsMaterial;

        [Tooltip("Draw terrain detail meshes and trees. Off strips all foliage.")]
        public bool drawTreesAndFoliage = true;

        [Tooltip("Derived (read-only): range past which a grass clump falls below the acuity budget " +
                 "and detail meshes stop drawing. Moves with Acuity Budget.")]
        public float detailObjectDistance = 80f;

        [Tooltip("Fraction of authored detail density actually drawn. Lower is the single " +
                 "cheapest grass optimisation.")]
        [Range(0f, 1f)]
        public float detailObjectDensity = 1f;

        [Tooltip("Derived (read-only): range past which a tree's silhouette falls below the acuity " +
                 "budget and it stops drawing entirely. Moves with Acuity Budget.")]
        public float treeDistance = 900f;

        [Tooltip("Derived (read-only): range past which a tree's depth relief falls below the acuity " +
                 "budget and the mesh is swapped for a billboard. Moves with Acuity Budget.")]
        public float treeBillboardDistance = 50f;

        [Tooltip("Metres over which the mesh-to-billboard swap is blended. 0 pops visibly.")]
        public float treeCrossFadeLength = 5f;

        [Tooltip("How many trees stay full-mesh near the camera before billboarding.")]
        [Range(0, 500)]
        public int treeMaximumFullLODCount = 50;

        [Tooltip("Grass sway strength.")]
        [Range(0f, 1f)]
        public float wavingGrassStrength = 0.5f;

        [Tooltip("How much of the grass bends per gust.")]
        [Range(0f, 1f)]
        public float wavingGrassAmount = 0.5f;

        [Tooltip("Gust speed.")]
        [Range(0f, 1f)]
        public float wavingGrassSpeed = 0.5f;

        [Tooltip("Colour multiplied into grass as it waves.")]
        public Color wavingGrassTint = new Color(0.7f, 0.6f, 0.5f, 1f);

        [Tooltip("How generated chunks take reflection probes.")]
        public UnityEngine.Rendering.ReflectionProbeUsage reflectionProbeUsage =
            UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;

        [Tooltip("Terrain layers painted by Texture Output nodes, in splatmap channel order.")]
        public TerrainLayer[] terrainLayers;

        // =====================================================================
        //  SCATTER PROTOTYPES
        // =====================================================================

        [Tooltip("What the prototypeIndex on a scattered instance means. Scatter nodes " +
                 "run off-thread and cannot touch a prefab, so they emit an index and " +
                 "this resolves it into trees, detail meshes and props.")]
        public TerrainSystem.ScatterPrototypeLibrary scatterLibrary =
            new TerrainSystem.ScatterPrototypeLibrary();

        // =====================================================================
        //  WATER
        // =====================================================================

        [Tooltip("Layer the generated water surfaces are put on. Water usually gets " +
                 "its own layer so a camera can exclude it, an underwater volume can " +
                 "find it, and character raycasts can pass through it.")]
        public int waterLayer;

        // =====================================================================
        //  PERFORMANCE
        // =====================================================================

        [Tooltip("Enable GPU instancing for scattered vegetation and objects.")]
        public bool enableGPUInstancing = true;

        [Tooltip("Maximum draw distance in metres.")]
        public float drawDistance = 1500f;

        [Tooltip("Lower transitions to low-poly sooner (mobile); higher delays it (desktop).")]
        [Range(0.5f, 2f)]
        public float lodBias = 1f;

        [Tooltip("How many chunks may generate concurrently. Keep below core count " +
                 "so the editor stays responsive.")]
        [Range(1, 16)]
        public int maxConcurrentChunks = 2; // World Build recipe value; the memory budget now queues heavy solves instead of failing.

        [Tooltip("Opt-in. Build pending chunks the camera can actually SEE first: inside the " +
                 "frustum and within draw distance, then inside the frustum but farther, then " +
                 "along the predicted travel path, then everything else - and nearer first " +
                 "within each band. OFF (default) keeps the pure nearest-first ring order, so " +
                 "an existing world's build sequence is unchanged. Turning it on stops the " +
                 "build budget being spent behind the camera, and re-prioritises on a turn.")]
        public bool frustumFirstBuildOrder = false;

        [Tooltip("Opt-in. Add a load/unload dead band to the streaming ring so a camera parked on " +
                 "the window boundary stops thrashing the same chunk (load at the window, unload only " +
                 "one dead-band further out, hold between). OFF (default) keeps the single-threshold " +
                 "residency exactly as it was. It only ever holds a chunk slightly longer, never sheds " +
                 "one early, so it cannot raise peak memory beyond one extra ring near a boundary.")]
        public bool loadUnloadHysteresis = false;

        [Tooltip("Resolution used for interactive regeneration. Draft is fastest.")]
        public PreviewQuality previewQuality = PreviewQuality.Full;

        [Tooltip("Milliseconds to leave between writing one finished chunk to its " +
                 "terrain and the next. Raise it if the editor stutters while a large " +
                 "world bakes; lower it to fill the world in faster.")]
        [Range(0f, 500f)]
        [SerializeField] private float chunkYieldDelayMs = 100f;

        // UC-T02-04: retain the serialized legacy delay for scene compatibility; the pump now measures actual work.
        [Tooltip("Soft time budget per terrain commit pump in milliseconds. Indivisible native operations can exceed it and are reported in commit metrics.")]
        [Range(0.1f, 16f)]
        [SerializeField] private float chunkCommitBudgetMs = 4f;

        /// <summary>Soft main-thread commit budget in milliseconds, clamped to 0.1–16; nonfinite authored values use 4 ms.</summary>
        public float ChunkCommitBudgetMilliseconds => float.IsNaN(chunkCommitBudgetMs) || float.IsInfinity(chunkCommitBudgetMs)
            ? 4f : Mathf.Clamp(chunkCommitBudgetMs, 0.1f, 16f);

        /// <summary>
        /// Legacy authored gap in seconds, retained for compatibility; UC-T02-04 uses ChunkCommitBudgetMilliseconds instead.
        ///
        /// Generation is off-thread, but applying a finished chunk is not and cannot be:
        /// the height write, the splatmap write and the collider rebuild are all
        /// main-thread Unity calls. Landing them back to back is what turned an
        /// asynchronous bake into a frozen editor - the work was spread out, the
        /// consequences were not. Spacing the applies gives the editor whole frames
        /// between stalls, so a 56 km world fills in visibly while the UI stays live.
        /// </summary>
        public float ChunkYieldDelaySeconds
        {
            get { return Mathf.Max(0f, chunkYieldDelayMs) / 1000f; }
        }

        // =====================================================================
        //  GENERATION BEHAVIOUR
        // =====================================================================

        [Tooltip("Regenerate automatically when a setting is committed. Off means " +
                 "changes only apply when you press Regenerate.")]
        public bool autoRegenerate = true;

        [Tooltip("Show a low-poly wireframe stand-in while the real chunk generates.")]
        public bool showWireframePreview = true;

        // =====================================================================
        //  MANUAL SCULPTING
        // =====================================================================

        /// <summary>
        /// Sparse, world-space record of every manual height edit. Re-applied after
        /// each regeneration so hand-sculpted detail survives an arbitrary number of
        /// graph re-runs. Storing it here means edits belong to the world, not to a
        /// particular chunk — the world can recentre and the edits stay put.
        /// </summary>
        [SerializeReference] public TerrainOverrideLayer overrideLayer = new TerrainOverrideLayer();

        /// <summary>
        /// Capture hand sculpts into the override layer before each regeneration.
        ///
        /// DEF-1: THIS SHIPS OFF, AND THE REASONING THAT MADE IT ON HAS CHANGED.
        /// It was on because "losing sculpting work to a background regeneration is the
        /// worse failure", which is true while a HUMAN is the only thing that writes the
        /// heightfield. A second writer breaks it. Capture diffs the live terrain against
        /// the baseline this object last wrote, so it cannot tell a brush stroke from a
        /// road's cut - both are simply "the terrain differs from what we wrote". Once an
        /// external system flattens ground, the first regeneration records that flatten as
        /// an author sculpt and every regeneration afterwards faithfully re-applies it. The
        /// terrain then stops tracking the graph, the original can never be recovered, and
        /// nobody ever pressed Capture. That is a far worse failure than losing a sculpt,
        /// because it is silent and permanent.
        ///
        /// So Regenerate means regenerate. Capturing a sculpt is now an explicit act: the
        /// "Capture Manual Edits" button, which is unchanged and still does exactly this.
        /// Turn this back on only for a world where nothing but a human touches the
        /// heightfield.
        /// </summary>
        [Tooltip("Capture hand-sculpted height changes before regenerating, so they "
               + "survive the graph re-run. OFF by default: it cannot tell a hand sculpt "
               + "from a road or plugin writing the terrain, so leaving it on lets an "
               + "external cut be recorded as your edit and re-applied for ever. Use the "
               + "Capture Manual Edits button when you do want a sculpt kept.")]
        public bool captureManualEditsOnRegenerate = false;

        /// <summary>
        /// DEF-2. The widest band of FLATTENED ground an external system (a road, a rail
        /// corridor, a plugin) may ask this world to cut, measured each side of the centre
        /// line. A road owns the ground it sits on, not the landscape.
        ///
        /// This exists because an unlimited contract is not a contract. Road &amp; City
        /// Master ships an upstream default `matchHeightsDistance = 50f` and buffers it
        /// by 1.65x, so one road reaches roughly 165 m of terrain - invisible on a large
        /// open landscape, and on a 4 km world it flattens the world.
        /// </summary>
        [Tooltip("Widest band of flattened ground an external system (road, rail, plugin) "
               + "may cut, each side of its centre line. A six-lane carriageway with "
               + "shoulders fits in 24 m. Over-wide requests are NARROWED and reported, "
               + "never dropped - a dropped request leaves the road floating.")]
        [Min(0.5f)]
        public float maxPluginFlattenHalfWidthM = TerrainShapeGuard.DefaultMaxFlattenHalfWidthM;

        /// <summary>
        /// DEF-2. How far past the flattened edge an external system may blend out. This is
        /// the short pull of dirt that stops a cut ending in a step - metres, not hundreds.
        /// </summary>
        [Tooltip("How far past the flattened edge an external system may blend the ground "
               + "out. This is the pull of dirt past the shoulder, so it is metres.")]
        [Min(0f)]
        public float maxPluginBlendBeyondFlattenM = TerrainShapeGuard.DefaultMaxBlendBeyondFlattenM;

        // =====================================================================
        //  GENERATION STATE
        // =====================================================================

        private volatile bool isGenerating;
        private StopToken currentStopToken;
        private Task currentTask;
        private TileData lastTile;
        // UC-T01-06: cancellation and publication share a gate so disabling cannot receive a late tile lease.
        private readonly object generationPublicationLock = new object();
        // UC-T02-01: all graph domains on this component share one runtime world/revision authority.
        private readonly WorldGenerationScheduler generationScheduler = new WorldGenerationScheduler();

        // UC-T02-06: a world shares admission across its workers, retained fields and generated terrain reservations.
        [SerializeField, Min(16), Tooltip("Generated payload budget in MiB. Applied live. Active consumers are protected. See the planning estimate for accepted terrain and working headroom. Excludes imported content and driver overhead.")]
        private int productMemoryBudgetMiB = 1024;
        // UC repair 37: the optional automatic floor covers retained terrain and graph work.
        [SerializeField, Tooltip("Use the planning estimate as an automatic minimum, capped at half of known system RAM. The entered MiB value still applies as a lower bound.")]
        private bool productMemoryAuto = false;
        private ProductMemoryBudget productMemory;
        private long productMemoryAutoFloorBytes; // written on the main thread, read by workers through Interlocked

        /// <summary>World's generated-payload budget. UC fix: the authored MiB value is now applied LIVE; before this a budget raised after the first job started was silently ignored until the world reloaded.</summary>
        /// <remarks>Safe from any thread: reads plain fields only. Estimates exclude imported assets, GC heap and graphics-driver overhead.
        /// Admission fails promptly when active consumers cannot fit; it never blocks the main thread waiting for memory.</remarks>
        public ProductMemoryBudget ProductMemory
        {
            get
            {
                long wanted = System.Math.Max(16L, productMemoryBudgetMiB) * 1024 * 1024;
                if (productMemoryAuto) wanted = System.Math.Max(wanted, System.Threading.Interlocked.Read(ref productMemoryAutoFloorBytes));
                if (productMemory == null) System.Threading.Interlocked.CompareExchange(ref productMemory, new ProductMemoryBudget(wanted), null);
                ProductMemoryBudget budget = productMemory;
                if (budget.LimitBytes != wanted) budget.Resize(wanted);
                return budget;
            }
        }

        /// <summary>Estimates a payload budget in MiB for native terrain in the resident scope and graph working headroom. Main thread only.</summary>
        public int RecommendedProductMemoryMiB()
        {
            long cells = BudgetsArchiveWindow ? BufferedArchiveWindowCells : TerrainCells.Count;
            long res = GetChunkResolution();
            long layers = terrainLayers != null ? System.Math.Max(1, terrainLayers.Length) : 1;
            long perCell = res * res * 8 + (res - 1) * (res - 1) * 2 + 512L * 512L * layers * 8 + res * res * 4 + 64;
            long bytes = cells * perCell * 5 / 4 + 512L * 1024 * 1024;
            return (int)System.Math.Min(int.MaxValue, bytes / (1024 * 1024) + 1);
        }

        /// <summary>UC fix: re-evaluates the budget from the authored settings. Main thread only; called before every full rebuild and on inspector edits.</summary>
        public void RefreshProductMemoryLimit()
        {
            long floor = 0;
            if (productMemoryAuto)
            {
                long ram = (long)SystemInfo.systemMemorySize * 1024L * 1024L;
                floor = (long)RecommendedProductMemoryMiB() * 1024L * 1024L;
                if (ram > 0) floor = System.Math.Min(floor, ram / 2);
            }
            System.Threading.Interlocked.Exchange(ref productMemoryAutoFloorBytes, floor);
            if (productMemory != null) { ProductMemoryBudget applied = ProductMemory; } // applies the new limit to a live budget
        }

        /// <summary>Shows each accepted ground chunk during an explicit editor rebuild. Water and dependent work still wait for settlement.</summary>
        [Tooltip("Show each accepted ground chunk during an editor rebuild. Water and dependent content still wait for settlement.")]
        public bool progressiveChunkReveal = true;

        // UC repair 37: opt in on graph worlds larger than the whole-world resolution clamp.
        [SerializeField, Tooltip("Keep the selected height resolution on large graph worlds. Editor rebuilds save all cells to disk and retain native terrain around the focus.")]
        private bool fullDetailLargeWorld;

        internal bool UsesFullDetailArchive => fullDetailLargeWorld && graph != null &&
            TerrainGridLongestSide > WholeWorldClampGridSide;

        private bool BudgetsArchiveWindow => UsesFullDetailArchive && (!Application.isPlaying || streamingEnabled);

        private int BufferedArchiveWindowCells
        {
            get
            {
                Coord cells = TerrainCells.size;
                int side = 2 * GetStreamRadius() + 1;
                return Mathf.Min(cells.x, side) * Mathf.Min(cells.z, side);
            }
        }

        /// <summary>Publication authority shared by terrain, material, vegetation and environment work for this world.</summary>
        public WorldGenerationScheduler GenerationScheduler => generationScheduler;

        /// <summary>True while a background generation is running.</summary>
        public bool IsGenerating { get { return isGenerating; } }

        /// <summary>The current background task, or null if none is running.</summary>
        public Task CurrentTask { get { return currentTask; } }

        /// <summary>
        /// The tile the last completed generation filled in. The chunking system
        /// reads TileData.outputs from here on the main thread.
        /// </summary>
        public TileData LastTile { get { return lastTile; } }

        // =====================================================================
        //  CHUNKING
        // =====================================================================

        // Cached so we do not GetComponentInChildren every regeneration.
        private ChunkManager chunkManager;

        /// <summary>
        /// The chunk manager driving this world's virtual grid, or null if the
        /// hierarchy was built without one.
        /// </summary>
        public ChunkManager Chunks
        {
            get
            {
                if (chunkManager == null) chunkManager = GetComponentInChildren<ChunkManager>();
                return chunkManager;
            }
        }

        /// <summary>
        /// Regenerates the world through the chunking system: every cell of the
        /// virtual grid, each at its own LOD, recycling the pooled TerrainData.
        /// This is what the inspector's Regenerate button and any committed setting
        /// route to. UC-T01-09: rejects invalid graphs before terrain/resource changes.
        /// </summary>
        /// <returns>True when generation is requested; false for absent/invalid graphs or no available generation path.</returns>
        public bool RebuildChunks()
#if UNITY_EDITOR
            => RebuildChunks(null, null);

        // UC repair 37: archive generation uses the same sculpt and water settlement as the Inspector.
        internal bool RebuildChunks(string candidateArchiveRoot, TerrainGrowthPlan? growth = null)
#endif
        {
            ChunkManager cm = Chunks;
            // UC-T01-09: reject before initialization, sculpt capture, water hooks or terrain allocation.
            if (graph != null && !ValidateGenerationGraph()) return false;
#if UNITY_EDITOR
            if (growth.HasValue)
            {
                if (cm == null) return false;
                if (!cm.TryValidateTerrainGrowth(this, growth.Value, out string reason))
                {
                    Debug.LogWarning("[Universe Creator] " + reason, this);
                    return false;
                }
            }
            cm?.CancelPendingTerrainGrowth();
#endif
            // UC-T02-01: arm deferred environment hooks against the same revision the chunk rebuild will use.
            GenerationRunId run = cm != null ? GenerationScheduler.BeginRun() : default;

            // No graph is a legitimate state, not an error: it is what a world looks
            // like before one is connected. Lay the cells out flat so the terrain is
            // present and Unity's own sculpting tools work, and say nothing - a warning
            // here fired on every new world and made an empty world look broken - C-03.
            if (graph == null)
            {
                if (cm == null) return false;

                cm.Initialize(this);

                // GAP-1. The graphless path is a regeneration path too, so it has to
                // lift a hand sculpt out before RebuildLayout can discard it - otherwise
                // the C-04 promise below ("the one place... every regeneration path
                // funnels through here") was quietly false for a graphless world. This
                // MUST run before RebuildLayout: a committed resolution or preview-quality
                // change makes EnsureFlatDataAsync drop the mismatched heightfield and
                // re-seed flat, nulling appliedHeights - and CaptureManualEdits skips any
                // cell whose live resolution no longer matches its baseline, so a capture
                // afterwards would find nothing to lift. Taken here, the delta lands in
                // the override layer at the old sample scale and is rescaled back on the
                // next apply, so a graphless resolution change preserves the sculpt rather
                // than erasing it. Same single flag as the graphed path below, so the
                // capture policy stays one policy. Preservation, not on-screen restore:
                // a still-graphless surface stays flat until the next bake re-applies the
                // layer - exactly the C-04 contract ("survives connecting a graph").
                if (captureManualEditsOnRegenerate) cm.CaptureManualEdits();

                cm.RebuildLayout(run);
                return false;
            }

            if (cm == null)
            {
                // No chunk manager in the hierarchy: fall back to the single-tile
                // path so a bare root still previews something.
                return RegenerateAsync();
            }

            cm.Initialize(this);

            // C-04. Pull any hand sculpting out of the live terrains before the graph
            // overwrites them. Every regeneration path funnels through here - the
            // Regenerate button, a committed setting, a graph edit, world creation - so
            // this is the one place that can guarantee a sculpt is never silently lost.
            // The captured deltas are re-applied per cell in ChunkManager.ApplyChunk,
            // so the edit rides on top of the new surface instead of under it.
            // Safe when nothing has ever been generated: CaptureManualEdits skips any
            // cell whose appliedHeights baseline is null.
#if UNITY_EDITOR
            if (!growth.HasValue)
#endif
                if (captureManualEditsOnRegenerate) cm.CaptureManualEdits();

            // Evaluate graph for HydrologyNodes and auto-place missing rivers/lakes
            // Only generate if the creator node is actually connected to the output!
            if (graph != null)
            {
                // Water is procedural ONLY where the graph asks for it - but the graph
                // can ask for it in more than one way. A Hydrology Spawner wired
                // through to an Output settles the counts outright. Failing that, a
                // water node that reaches an Output - a River Network Trace, a River
                // Fill, a Lake Fill, an Ocean Level - has plainly asked for water too,
                // and gets it with the counts derived from the world's own size. Only
                // when the graph contains neither does the world stay dry. That split
                // is the user's rule: the spawner's numbers when it is connected,
                // native math when it is not. ResolveHydrology holds both halves, so
                // there is one answer to "does this world generate water".
                //
                // The reach-an-Output walk lives on the water manager rather than being
                // written out here, because UCWaterBody.IsGraphLinked asks the same
                // question and two copies of "is it connected" would eventually give
                // two answers. Switching the manager's Source away from the graph is a
                // deliberate no as well: no spawn, and the sweep below takes down what
                // a previous run left standing.
                UCWaterSystemManager water =
                    GetComponentInChildren<UCWaterSystemManager>(true);
                bool spawnAllowed = water == null || water.NodeWaterEnabled;

                // GWTS 2026-12-23: pin the ocean/lakes already standing so this rebuild can
                // neither sweep them (RemoveAllGenerated) nor cull them as excess. Water is
                // never lost across a regenerate or a close/reopen.
                if (spawnAllowed)
                {
                    int pinnedBodies = UniverseCreator.TerrainSystem.HydrologyGenerator.PinExistingLevelSurfaces(this);
                    if (pinnedBodies > 0) Debug.Log("[UC Water] pinned " + pinnedBodies + " existing ocean/lake body(ies) before rebuild - they are kept.");
                }

                UniverseCreator.Nodes.Creators.HydrologyNode connectedHydrology =
                    spawnAllowed ? UCWaterSystemManager.ResolveHydrology(graph, this) : null;

                // Task 37: the terrain graph excavates during the chunk build.
                // Lake and ocean surfaces read that committed ground at settlement.
                if (connectedHydrology != null)
                {
                    UniverseCreator.Nodes.Creators.HydrologyNode hydrologyToRun = connectedHydrology;

                    // SEA LEVEL RECONCILED BEFORE THE BAKE, NOT ONLY AFTER IT.
                    // The post-settle SyncSeaLevelFromOcean (armed as step 3 below) locks the
                    // manager's nodeSeaLevel onto the ocean's real surface and, when that moved
                    // the number, fires a full second RebuildAll to repaint the beach. That
                    // re-bake was firing on nearly every Generate: the manager began at its 0.35
                    // default while the graph placed the ocean at the Hydrology node's own
                    // fraction, so the two always disagreed - the "it regenerates again the
                    // moment it finishes" report. Reconcile them HERE so the FIRST bake already
                    // paints the true waterline and the post-settle sync moves nothing. If an
                    // ocean already stands (kept or hand-dragged) lock onto its surface; if not,
                    // adopt the fraction this spawn is about to place the fresh ocean at and push
                    // it to the shoreline readers. A genuinely dragged ocean is still reconciled -
                    // now on the first bake instead of a redundant second one.
#if UNITY_EDITOR
                    if (!growth.HasValue)
#endif
                    if (water != null && !water.SyncSeaLevelFromOcean(this))
                        water.AdoptNodeSeaLevel(hydrologyToRun.seaLevel, graph);

                    // The generator yields between lake meshes. Its continuation
                    // syncs the reported sea level after the final surface is ready.
                    ChunkManager cmFinish = cm;
                    cm.RunAfterSettle(
                        () => UniverseCreator.TerrainSystem.HydrologyGenerator.GenerateFromNode(
                            this, hydrologyToRun, cmFinish.GraphLakeReport(hydrologyToRun.id),
                            () => cmFinish.EnqueueAfterSettle(() =>
                            {
                                UniverseCreator.TerrainSystem.UCWaterSystemManager manager =
                                        GetComponentInChildren<UniverseCreator.TerrainSystem.UCWaterSystemManager>(true);
                                if (manager != null) manager.SyncSeaLevelFromOcean(this);
                            })));
                }
                else
                {
                    // WHY NOTHING WAS PRODUCED, SAID OUT LOUD
                    // Two quite different situations arrive here and both look identical
                    // from the scene - an empty water system. Either the graph genuinely
                    // asks for no water, which is the ordinary case and rightly says
                    // nothing, or the graph DOES hold a wired Hydrology Spawner and the
                    // water manager's Source field is refusing it, and then the sweep
                    // below takes down every river and lake a previous run made with no
                    // explanation anywhere. The second case is a setting rather than a
                    // fault, so it is reported and not overridden: the field is the
                    // user's to set, and the one thing it must not do is this silently.
                    if (!spawnAllowed
                        && UCWaterSystemManager.ConnectedHydrology(graph).Count > 0)
                    {
                        Debug.LogWarning("[UC Water] a Hydrology Spawner is wired in the graph, but the "
                                         + "Water System Manager's Source is set to " + water.source
                                         + ", which disables automatic lake and ocean surfaces. "
                                         + "Set Source to Node Graph or Both to enable placement.",
                                         water);
                    }

                    // Destruction runs on an editor update tick outside OnValidate.
                    cm.RunAfterSettle(() => UniverseCreator.TerrainSystem.HydrologyGenerator.RemoveAllGenerated(this));
                }
            }

            cm.RebuildAll(run
#if UNITY_EDITOR
                , candidateArchiveRoot, growth: growth
#endif
                );
            return true;
        }

        /// <summary>
        /// Applies any finished chunk generations to their TerrainData. Play mode
        /// pumps this from ChunkManager.Update; edit mode has no play loop, so the
        /// editor preview driver calls this from EditorApplication.update.
        /// </summary>
        /// <returns>True if a finished chunk was written to its TerrainData this pump,
        /// so the caller can repaint the Scene view - C-14.</returns>
        public bool PumpChunks()
        {
            ChunkManager cm = Chunks;
            return cm != null && cm.PumpCompleted();
        }

        /// <summary>
        /// The inspector vegetation path (T-VEGLAW). A vegetation-library edit must NOT
        /// regenerate the terrain: no height, texture or hydrology rebuild of any chunk.
        /// It re-applies the scatter prototypes over the EXISTING surface, reading that
        /// surface rather than rewriting it - "inspector alone does not cause the terrain
        /// chunk regeneration, it just reads it." Only the procedural graph path is
        /// allowed to regenerate terrain products.
        /// </summary>
        /// <remarks>
        /// Falls back to a full <see cref="RebuildChunks"/> in exactly one case: nothing
        /// has been baked yet, so there is no existing terrain for a read-only re-scatter
        /// to stand on. That first bake is the procedural path doing its one legitimate
        /// regen; every edit after it re-scatters in place.
        /// </remarks>
        /// <returns>True if a re-scatter (or the first-build fallback) was started.</returns>
        public bool RescatterVegetation()
        {
            ChunkManager cm = Chunks;

            // No chunk system in the hierarchy: the single-tile fallback is the only
            // surface there is, and it has no read-only scatter path, so a bare root
            // still previews through the full regenerate.
            if (cm == null) return RegenerateAsync();

            cm.Initialize(this);

            // The read-only pass over the terrain that already exists. Only when there is
            // nothing baked to re-dress does this hand off to a full build.
            if (cm.RescatterAll()) return true;
            return RebuildChunks();
        }

        // =====================================================================
        //  PUBLIC API
        // =====================================================================

        // UC-T01-09: shared admission for full rebuild and direct ChunkManager callers; preserves the last accepted world.
        internal bool ValidateGenerationGraph()
        {
            try { GraphValidationReport.Analyze(graph, NodeExecutionDomain.Worker).ThrowIfInvalid(); }
            catch (System.InvalidOperationException ex)
            {
                Debug.LogError("Universe Creator: " + ex.Message, this);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Kicks off async terrain regeneration. Called by the inspector when the
        /// user commits an input field (Enter or focus-out) or changes the graph.
        /// UC-T01-09: invalid topology/domains are rejected before a new worker or publication is created.
        /// </summary>
        /// <returns>True when a worker starts; false for absent/empty graphs or failed input capture. Rejection is logged.</returns>
        public bool RegenerateAsync()
        {
            // Real Unity null check, on the main thread where it is legal. This also
            // catches a graph asset that was deleted out from under us.
            if (graph == null)
            {
                Debug.LogWarning("Universe Creator: cannot regenerate, no graph assigned.", this);
                return false;
            }

            if (graph.nodes == null || graph.nodes.Count == 0)
            {
                Debug.LogWarning("Universe Creator: graph '" + graph.name + "' has no nodes.", this);
                return false;
            }

            // Build-currency guard: prints which compiled assembly is actually
            // running this regeneration, so a stale editor compile is visible at
            // a glance instead of being mistaken for a code change that "did nothing".
            UCBuildStamp.LogOnce();

            // Supersede any run already in flight. The old worker sees the flag on
            // its next ThrowIfStopRequested and unwinds.
            CancelGeneration();

            // UC-T01-06: clone first, then prepare and hash the copied graph with this world's inputs.
            GenerationSnapshot snapshot;
            // UC-T01-09: whole-world generation requires an enabled output and worker-safe topology.
            try { snapshot = GenerationSnapshot.Capture(graph, this, requireOutput: true); }
            catch (System.Exception ex)
            {
                Debug.LogError("Universe Creator: generation input capture failed - " + ex, this);
                return false;
            }
            GenerationRunId run = GenerationScheduler.BeginRun(); // UC-T02-01: supersedes every domain in this world only.
            StopToken stop = GenerationScheduler.CreateStopToken(run);
            currentStopToken = stop;
            isGenerating = true;

            GenerationSnapshot.Lease workerLease = snapshot.Acquire();
            try
            {
                // UC-T02-02: cancelled predecessors still count; queued replacements consume no waiting thread.
                currentTask = GenerationScheduler.RunWorkerAsync(run, Mathf.Max(1, maxConcurrentChunks), stop,
                    () => GenerateOnWorkerThread(snapshot, stop, run),
                    () =>
                    {
                        workerLease.Dispose();
                        if (ReferenceEquals(currentStopToken, stop)) isGenerating = false;
                    });
            }
            catch
            {
                workerLease.Dispose();
                isGenerating = false;
                throw;
            }
            finally { snapshot.Release(); }
            return true;
        }

        /// <summary>UC-T02-01: cancels the current world revision across graph domains, preserving already accepted output.</summary>
        public void CancelGeneration()
        {
            GenerationScheduler.Cancel(GenerationScheduler.CurrentRun);
            lock (generationPublicationLock)
                if (currentStopToken != null) currentStopToken.RequestStop();
#if UNITY_EDITOR
            chunkManager?.CancelPendingTerrainGrowth();
#endif
        }

        /// <summary>
        /// Snapshots the settings the worker needs. Public so the chunking system can
        /// build a per-chunk variant without duplicating the maths.
        /// </summary>
        public GenerationSettings BuildSettings()
        {
            // CTL-2: the ONE main-thread funnel every generation path goes through (the whole-world
            // regenerate above and the chunking system's per-chunk variant both call this), so it
            // is the single place a preset needs to be folded in. Doing it here rather than in
            // ~40 call sites is what keeps every existing reader of worldSizeKm /
            // maxHeightMeters correct without being touched.
            ApplyWorldPreset();

            Vector3 worldSize = GetWorldSize();

            GenerationSettings s = new GenerationSettings();
            s.seed = seed;
            s.resolution = GetEffectiveResolution();
            s.maxHeightMeters = maxHeightMeters;
            s.worldSize = worldSize;
#if UNITY_EDITOR && UNITY_EDITOR_WIN
            if (useNativeThermalErosion)
                s.nativeThermal = ThermalErosionNative.Prepare();
#endif

            TerrainGridLayout grid = GetTerrainGrid();
            s.worldPos = grid.MinCorner;
            s.terrainSamplingAnchor = grid.Anchor;

            s.chunkCoord = new Coord(0, 0);
            return s;
        }

        // =====================================================================
        //  WORKER THREAD
        // =====================================================================

        /// <summary>
        /// The north fraction of a bake that covers the whole world in one tile: its
        /// centre, because a single tile spanning every latitude has no one edge to
        /// belong to. Named rather than written as a bare 0.5 so the reason travels
        /// with it. (W-05)
        /// </summary>
        private const float WholeWorldNorthFraction = 0.5f;

        // Static-in-spirit: takes everything by parameter and touches no Unity API
        // beyond Debug.Log, which is thread-safe.
        private void GenerateOnWorkerThread(GenerationSnapshot snapshot, StopToken stop, GenerationRunId run)
        {
            GenerationSettings s = snapshot.Settings;
            Graph g = snapshot.Graph;
            Ecology.EcoScatterContext ecology = snapshot.Ecology;
            TileData tile = null;
            bool published = false;
            try
            {
                CoordRect rect = new CoordRect(new Coord(0, 0), new Coord(s.resolution, s.resolution));
                tile = new TileData(s.chunkCoord, rect, s.worldPos, s.worldSize, s.maxHeightMeters);
                tile.AttachMemory(ProductMemory); // UC-T02-06: whole-world evaluation shares the same budget as chunk workers.
                tile.AssignRun(run); // UC-T02-01: carry identity all the way to the applying consumer.
                tile.metrics = GenerationScheduler.Metrics.Capture(run, g, s, s.resolution); // UC-T02-09: captured content and effective quality identify matched measurements.
                tile.drainageCache = new WorldDrainageCache(GenerationScheduler.CreateStopToken(run), ProductMemory); // UC-T02-03/06: shared, budgeted solve owner.
                tile.ownsDrainageMemory = true;
                tile.RetainGenerationInputs(snapshot);

                // ForChunk rather than the context itself, so this tile gets its own
                // sampler. There is only one tile on this path today, and taking the
                // shortcut is what would break the day there are two.
                //
                // W-05: 0.5 because this path bakes the world as a single tile, so it
                // spans the whole latitude range and its one latitude can only be the
                // centre one. Chunked bakes go through ChunkManager, which knows where
                // each cell sits and passes its real fraction.
                tile.ecology = ecology != null ? ecology.ForChunk(WholeWorldNorthFraction) : null;

                GraphEvaluator evaluator = new GraphEvaluator(g);
                evaluator.Evaluate(tile, stop);

                if (stop.StopRequested) return;

                // Hand the filled tile to the main thread. The chunking system reads
                // tile.outputs and calls TerrainData.SetHeights from there.
                // UC-T01-06: the accepted tile owns a lease; cancellation cannot publish behind OnDisable.
                // UC-T02-01: revision replacement and managed publication are atomic across every domain.
                GenerationScheduler.TryPublish(run, () =>
                {
                    lock (generationPublicationLock)
                    {
                        if (stop.StopRequested || !ReferenceEquals(currentStopToken, stop)) return;
                        TileData previous = lastTile;
                        lastTile = tile;
                        published = true;
                        if (previous != null) previous.ReleaseProductMemory(); // UC-T02-06: retire the superseded tile's graph payload pins.
                    }
                });
            }
            catch (System.OperationCanceledException)
            {
                // Normal path when the user supersedes a run. Not an error.
            }
            catch (System.Exception ex)
            {
                Debug.LogError("Universe Creator: generation failed - " + ex);
            }
            finally
            {
                if (!published && tile != null) tile.ReleaseProductMemory(); // UC-T02-06: failed/cancelled workers cannot strand transient pins.
                // Only the newest run owns the flag. An older, superseded worker
                // finishing late must not report the current one as idle.
                if (ReferenceEquals(currentStopToken, stop)) isGenerating = false;
            }
        }

        // =====================================================================
        //  DERIVED VALUES  (the maths the inspector displays back to the user)
        // =====================================================================

        /// <summary>Width, height and length in metres, using the saved cell bounds when present.</summary>
        public Vector3 GetWorldSize()
        {
#if UNITY_EDITOR
            if (pendingTerrainGrowth is TerrainGrowthPlan growth)
                return new Vector3(growth.Target.Cells.size.x * growth.Target.CellSize, maxHeightMeters,
                    growth.Target.Cells.size.z * growth.Target.CellSize);
#endif
            if (HasSavedTerrainGrid)
                return new Vector3(savedTerrainCells.size.x * terrainGridCellSize, maxHeightMeters,
                    savedTerrainCells.size.z * terrainGridCellSize);
            float sizeMeters = worldSizeKm * 1000f;
            return new Vector3(sizeMeters, maxHeightMeters, sizeMeters);
        }

        /// <summary>Size of one chunk in metres, fixed to the original lattice for a saved rectangular grid.</summary>
        public float GetChunkSize()
        {
            if (HasSavedTerrainGrid) return terrainGridCellSize;
            if (chunkCountPerSide < 1) return worldSizeKm * 1000f;
            return (worldSizeKm * 1000f) / chunkCountPerSide;
        }

        internal CoordRect TerrainCells
        {
            get
            {
#if UNITY_EDITOR
                if (pendingTerrainGrowth is TerrainGrowthPlan growth) return growth.Target.Cells;
#endif
                if (HasSavedTerrainGrid) return savedTerrainCells;
                int side = Mathf.Max(1, chunkCountPerSide);
                return new CoordRect(0, 0, side, side);
            }
        }

        private int TerrainGridLongestSide => Mathf.Max(TerrainCells.size.x, TerrainCells.size.z);

        internal TerrainGridLayout GetTerrainGrid()
        {
#if UNITY_EDITOR
            if (pendingTerrainGrowth is TerrainGrowthPlan growth) return growth.Target;
#endif
            Vector3 position = transform.position;
            float span = HasSavedTerrainGrid ? terrainGridReferenceSpanMetres : worldSizeKm * 1000f;
            var anchor = new Vector3(position.x - span * 0.5f + worldOriginOffset.x, position.y,
                position.z - span * 0.5f + worldOriginOffset.y);
            return new TerrainGridLayout(TerrainCells, anchor, GetChunkSize());
        }

#if UNITY_EDITOR
        // UC-T09-04: the working lattice is visible to generation without changing saved bounds.
        private TerrainGrowthPlan? pendingTerrainGrowth;

        internal void SetPendingTerrainGrowth(TerrainGrowthPlan? growth) => pendingTerrainGrowth = growth;
#endif

        // UC-T09-04: store signed membership while retaining the cell-zero corner
        // and pitch. Call on the main thread before restoring or scheduling these cells.
        internal void SetTerrainGridBounds(CoordRect cells)
        {
            if (cells.size.x < 1 || cells.size.x > MaxChunkCountPerSide ||
                cells.size.z < 1 || cells.size.z > MaxChunkCountPerSide || cells.offset.x > 0 ||
                cells.offset.z > 0 || cells.offset.x <= -cells.size.x || cells.offset.z <= -cells.size.z)
                throw new System.ArgumentOutOfRangeException(nameof(cells), "The terrain bounds must contain cell zero and fit the supported grid.");
            if (!HasSavedTerrainGrid)
            {
                terrainGridCellSize = GetChunkSize();
                terrainGridReferenceSpanMetres = worldSizeKm * 1000f;
            }
            savedTerrainCells = cells;
        }

        /// <summary>Metres covered by one heightmap sample. Drives erosion step size.</summary>
        public float GetMetersPerPixel()
        {
            // GetChunkResolution, because this must describe the heightfield the cells
            // actually allocate. On a grid past the clamp the two differ, and this value
            // maps world-space sculpt deltas onto sample indices - reading the unclamped
            // number would land every manual edit at the wrong sample.
            int res = GetChunkResolution();
            if (res < 2) return GetChunkSize();
            return GetChunkSize() / (res - 1);
        }

        /// <summary>Chunks held at full fidelity: the centre square of the grid.</summary>
        public int GetHighLODChunkCount()
        {
            return highLODRingSize * highLODRingSize;
        }

        /// <summary>Chunks held at low fidelity: everything in the grid that is not high-LOD.</summary>
        public int GetLowLODChunkCount()
        {
            int total = TerrainCells.Count;
            return Mathf.Max(0, total - GetHighLODChunkCount());
        }

        /// <summary>Chunks in the precomputed buffer ring beyond the visible grid.</summary>
        public int GetBufferChunkCount()
        {
            Coord cells = TerrainCells.size;
            int buffer = bufferRingWidth * 2;
            return Mathf.Max(0, (cells.x + buffer) * (cells.z + buffer) - TerrainCells.Count);
        }

        /// <summary>Resolution actually used, after the preview-quality divisor.</summary>
        public int GetEffectiveResolution()
        {
            int divisor = 1;
            if (previewQuality == PreviewQuality.Draft) divisor = 4;
            else if (previewQuality == PreviewQuality.Medium) divisor = 2;

            // Keep the 2^n+1 shape: divide the span, not the sample count.
            int span = Mathf.Max(1, (resolution - 1) / divisor);
            return span + 1;
        }

        /// <summary>Estimated heightmap samples in the buffered grid or the bounded archive window.</summary>
        public long GetEstimatedSampleCount()
        {
            long perChunk = (long)GetChunkResolution() * GetChunkResolution();
            int chunks = GetBudgetedHeightmapCellCount();
            return perChunk * chunks;
        }

        /// <summary>Rough heightmap memory footprint in megabytes (4 bytes per sample).</summary>
        public float GetEstimatedMemoryMB()
        {
            return GetEstimatedSampleCount() * 4f / (1024f * 1024f);
        }

        // =====================================================================
        //  RESOURCE PROTECTION
        //
        //  A 56 km world is the stress ceiling, and the grid maths lets the two
        //  worst inputs multiply: 15x15 cells at 4097 resolution is 225 heightfields
        //  of 16.8 M samples each - about 15 GB of managed float plus a native
        //  TerrainData and its GPU heightmap texture per cell. Unity does not refuse
        //  that, it allocates until the machine dies, and on a phone it dies early.
        //
        //  So resolution is treated as the give. Cell count is a design decision the
        //  user made (it sets streaming granularity and collider layout); resolution
        //  is a quality dial that can drop to the next 2^n+1 step down without
        //  changing the shape of the world.
        // =====================================================================

        /// <summary>
        /// Heightmap megabytes the world is allowed to hold resident across every cell.
        /// Deliberately a plain constant rather than a setting: it exists to stop the
        /// grid maths from producing an allocation that takes the editor down, and a
        /// budget the user can raise to any number would not do that.
        /// </summary>
        public const float HeightmapBudgetMB = 512f;

        /// <summary>
        /// Same budget, scaled for the device actually running. Mobile GPUs hold the
        /// heightmap as a render texture per cell and have far less headroom, so they
        /// get a quarter of the desktop allowance.
        /// </summary>
        public static float PlatformHeightmapBudgetMB
        {
            get
            {
                if (Application.isMobilePlatform) return HeightmapBudgetMB * 0.25f;
                return HeightmapBudgetMB;
            }
        }

        /// <summary>
        /// Radius, in cells, of the window kept loaded around the player at runtime.
        ///
        /// Derived from residentWindowPerSide - 'the 25' - NOT from the world subdivision.
        /// This is the fix for the crash the old design courted: when the radius followed
        /// the world count, a large world's window grew to cover the whole world, so a
        /// 40 km world at 1 km tiles tried to hold ~1600 heightmaps resident and took a
        /// phone out of memory. Pinning it to the resident window means the window is the
        /// same small 5x5 (radius 2) on a 5 km world and a 40 km one; the difference is
        /// only how many tiles it slides across. The buffer ring beyond it is
        /// pre-generated so the edge never streams in visibly.
        ///
        /// Edit mode does not use this: the whole world stays resident there, which is
        /// what makes global placement of cities, roads and foliage possible.
        /// </summary>
        /// <returns>Nonnegative Chebyshev radius, including the buffer. A one-cell window with no buffer has radius zero.</returns>
        public int GetStreamRadius()
        {
            int window = Mathf.Max(1, residentWindowPerSide);
            int radius = (window - 1) / 2;
            return radius + Mathf.Max(0, bufferRingWidth); // UC Scene/Play repair: honor an authored one-cell window.
        }

        /// <summary>
        /// Resolution every cell in this world allocates. One number for the whole grid,
        /// deliberately: Terrain.SetNeighbors refuses to stitch two cells whose
        /// heightmapResolution differs, so anything that varies it per cell, per ring, or
        /// per mode reintroduces the seam warnings and the cracks that come with them.
        ///
        /// It is mode-independent for that reason. Clamping only in edit mode would mean
        /// a large world allocated 257 while authoring and a finer resolution on entering
        /// play, and the already-adopted cells would not match the newly baked ones -
        /// the same mismatch in a new costume.
        /// </summary>
        public int GetChunkResolution()
        {
            int res = GetEffectiveResolution();
            // UC-T09-04: the original square decides the resolution clamp. Adding
            // bands must keep the accepted lattice's sample spacing.
            if (chunkCountPerSide <= WholeWorldClampGridSide || UsesFullDetailArchive) return res;

            // 257 is the working floor for an authoring surface: coarse enough that a
            // large grid fits in memory, fine enough that terrain still reads as terrain.
            // What is given up here is bought back by heightmapPixelError at view time,
            // which costs no memory at all.
            return Mathf.Min(res, 257);
        }

        /// <summary>
        /// Whether the world should hold every cell resident instead of streaming a
        /// window. This is the hybrid gate.
        ///
        /// The two modes want opposite things and cannot share one policy. Authoring
        /// needs the whole 10-40 km world on screen at once, because a road or a city
        /// placed against a cell that is not loaded has nothing to sit on. Runtime needs
        /// the opposite: the same world resident in full is thousands of heightmaps, and
        /// on a phone that is an out-of-memory kill rather than a slow frame.
        ///
        /// So the whole world stays resident when ANY of these hold:
        ///   - the editor is not playing (authoring always sees everything);
        ///   - the developer unticked streamingEnabled (an explicit "keep it whole");
        ///   - the world already FITS in the resident window - no cell would ever fall
        ///     outside it, so streaming would slide a window that never has an edge to
        ///     stream and would only spend the LOD sweep to discover nothing changed.
        ///     This is the "small world does not stream" rule: streaming engages only
        ///     when the world is bigger than the window, exactly the auto-activation the
        ///     25+1 needs. Compare complete side lengths, including even world grids;
        ///     truncating the world's radius admitted one extra row and column.
        /// </summary>
        /// <returns>True for authoring, disabled streaming or a finite world that fits the buffered runtime window.</returns>
        public bool ShouldRenderWholeWorld()
        {
            if (!Application.isPlaying) return true;
            if (!streamingEnabled) return true;

            return FitsStreamWindow();
        }

        // UC Scene/Play repair: shared runtime decision, independently checkable without entering the host game's Play loop.
        private bool FitsStreamWindow() => TerrainGridLongestSide <= 2 * GetStreamRadius() + 1;

        /// <summary>
        /// Grid side length past which per-cell resolution gives way to keep the whole
        /// world affordable. Sample count scales with the square of the grid side, so
        /// doubling the side quadruples the bill.
        /// </summary>
        public const int WholeWorldClampGridSide = 16;

        /// <summary>
        /// Ceiling on the derived chunk count per side. The 56 km stress world at the
        /// smallest sensible tile (about 900 m) lands near this; past it the tile size
        /// is raised for the developer rather than instantiating thousands of Terrains.
        /// The resolution clamp above keeps the heightmap memory affordable well before
        /// this; this bound is about GameObject/TerrainData count, not samples.
        /// </summary>
        public const int MaxChunkCountPerSide = 63;

        /// <summary>
        /// Ceiling on the resident streaming window per side - 'the 25' can be widened
        /// (a fast-vehicle world may want 7x7) but not without bound: the resident set is
        /// window^2 heightmaps held on the device at once, and a phone cannot hold many.
        /// </summary>
        public const int MaxResidentWindowPerSide = 9;

        /// <summary>
        /// Highest 2^n+1 resolution whose buffered grid or archive window fits the platform budget.
        /// Never returns below 33: past that the terrain stops being a surface, and a
        /// world that is coarse is still better than a world that will not load.
        /// </summary>
        public int GetBudgetedResolution()
        {
            int chunks = GetBudgetedHeightmapCellCount();
            if (chunks < 1) return resolution;

            float budgetBytes = PlatformHeightmapBudgetMB * 1024f * 1024f;
            float bytesPerCell = budgetBytes / chunks;

            // 4 bytes per float sample, and a cell is res*res samples.
            float maxSamples = bytesPerCell / 4f;
            if (maxSamples < 4f) return 33;

            int maxRes = Mathf.FloorToInt(Mathf.Sqrt(maxSamples));

            // Snap DOWN to 2^n+1. SnapToPowerOfTwoPlusOne rounds to nearest, which can
            // round up and put us straight back over budget.
            int span = Mathf.Max(1, maxRes - 1);
            int power = Mathf.FloorToInt(Mathf.Log(span, 2f));
            int snapped = (int)Mathf.Pow(2f, power) + 1;

            return Mathf.Clamp(snapped, 33, 4097);
        }

        // UC repair 37: archived cells outside the window are stored on disk and do not own resident heightmaps.
        private int GetBudgetedHeightmapCellCount() => BudgetsArchiveWindow
            ? BufferedArchiveWindowCells
            : TerrainCells.Count + GetBufferChunkCount();

        /// <summary>
        /// True when the current settings would allocate more than the platform budget.
        /// The inspector surfaces this so the user sees why the resolution moved.
        /// </summary>
        public bool ExceedsResourceBudget()
        {
            return GetEstimatedMemoryMB() > PlatformHeightmapBudgetMB;
        }

        // =====================================================================
        //  VALIDATION
        // =====================================================================

        // Clamps everything the maths cannot survive being fed. Unity calls this
        // after any inspector edit and after deserialisation.
        private void OnValidate()
        {
            ValidateSettings();
        }

        /// <summary>
        /// Clamps every setting into a range the maths can survive. Public because
        /// the custom inspector writes fields directly (it has to, for focus-out
        /// commit semantics) and OnValidate does not fire for those writes.
        /// </summary>
        public void ValidateSettings()
        {
            // CTL-2: fold the preset in BEFORE clamping, so a preset's values are validated by
            // exactly the same rules a typed value is. A preset therefore cannot smuggle in a
            // world size or resolution the maths could not survive.
            ApplyWorldPreset();

            // 1 km to 56 km. The ceiling is the stress target the resource guard below
            // is sized against, not an arbitrary cap.
            worldSizeKm = Mathf.Clamp(worldSizeKm, 1f, 56f);
            maxHeightMeters = Mathf.Clamp(maxHeightMeters, 1f, 10000f);
            resolution = SnapToPowerOfTwoPlusOne(resolution, 33, 4097);

            // CHUNK COUNT IS DERIVED, NOT AUTHORED. The tile size is what the developer
            // sets; the count is however many tiles it takes to cover the world. This is
            // the inversion the old design had backwards - it pinned the count and let
            // the tile size float, so asking for 1000 m tiles on a 4 km world gave 800 m
            // (round(4000/1000)=4, forced odd to 5, 4000/5=800). No odd-forcing here:
            // the odd-centre requirement belongs to the resident WINDOW below, not the
            // world subdivision, and forcing it is exactly what mangled the tile size.
            chunkSizeMeters = Mathf.Clamp(chunkSizeMeters, 50f, worldSizeKm * 1000f);
            int derived = Mathf.RoundToInt((worldSizeKm * 1000f) / chunkSizeMeters);
            chunkCountPerSide = Mathf.Clamp(derived, 1, MaxChunkCountPerSide);

            // Resident window - 'the 25'. Odd only: an even window has no single centre
            // tile to keep the player in, which the recentring depends on. Never larger
            // than the world, and never larger than the runtime cap that keeps the
            // resident set affordable on a phone.
            int windowLimit = Mathf.Min(chunkCountPerSide, MaxResidentWindowPerSide);
            residentWindowPerSide = Mathf.Clamp(residentWindowPerSide, 1, windowLimit);
            if (residentWindowPerSide % 2 == 0)
                residentWindowPerSide += residentWindowPerSide < windowLimit ? 1 : -1; // UC Scene/Play repair: keep a single centre even when capped by an even world.

            // High-LOD ring is measured against the resident window, not the world: it is
            // the sharp centre of what is streamed, so it can never exceed the window.
            highLODRingSize = Mathf.Clamp(highLODRingSize, 1, residentWindowPerSide);
            if (highLODRingSize % 2 == 0) highLODRingSize++;
            highLODRingSize = Mathf.Min(highLODRingSize, residentWindowPerSide);

            bufferRingWidth = Mathf.Clamp(bufferRingWidth, 0, 3);
            visibilityRadiusCells = Mathf.Clamp(visibilityRadiusCells, -1, MaxResidentWindowPerSide + 3);
            collisionRadiusCells = Mathf.Clamp(collisionRadiusCells, -1, MaxResidentWindowPerSide + 3);
            dormantTerrainBudgetMiB = Mathf.Clamp(dormantTerrainBudgetMiB, 8, 256); // UC-T09-04: independent cache cap supplements the shared world budget.
            farTerrainRadiusCells = Mathf.Clamp(farTerrainRadiusCells, 0, 32);
            farTerrainBudgetMiB = Mathf.Clamp(farTerrainBudgetMiB, 8, 128);
            recenterThreshold = Mathf.Clamp01(recenterThreshold);

            acuityPixels = Mathf.Clamp(acuityPixels, 0.25f, 8f);
            pixelErrorFloor = Mathf.Clamp(pixelErrorFloor, 0.25f, 20f);
            densityHysteresis = Mathf.Clamp(densityHysteresis, 0f, 4f);
            maxWorldOriginDistance = Mathf.Clamp(maxWorldOriginDistance, 1000f, 1000000f);

            // basemap/detail/tree/billboard distances are not clamped here: they are not
            // authored. RecomputeDerivedDistances resolves all four from the (now clamped)
            // acuity budget, so a change to acuityPixels moves the whole LOD envelope.
            RecomputeDerivedDistances();

            drawDistance = Mathf.Clamp(drawDistance, 50f, 20000f);
            lodBias = Mathf.Clamp(lodBias, 0.5f, 2f);
            maxConcurrentChunks = Mathf.Clamp(maxConcurrentChunks, 1, 16);
            // Resource guard, last so it sees the clamped grid. A 56 km world at a large
            // cell count multiplies into an allocation Unity will attempt and the machine
            // will not survive, so resolution gives way. Only ever lowers: raising the
            // user's setting to fill the budget would be this system overriding a choice
            // it was not asked to make.
            int budgeted = GetBudgetedResolution();
            if (budgeted < resolution) resolution = budgeted;
            RefreshProductMemoryLimit(); // UC fix: apply Inspector edits using the validated settings.
        }

        /// <summary>
        /// Resolves the four native draw distances from the shared acuity budget. Each
        /// feature (a metre of splat detail, a grass clump, a tree silhouette, a tree's
        /// depth relief) drops below <see cref="acuityPixels"/> pixels at its own range,
        /// computed against the reference view in Geometry/AngularError - so raising the
        /// one budget pulls all four distances in together. This is the whole point: one
        /// dial for the level-of-detail envelope, not four numbers that drift apart.
        /// </summary>
        public void RecomputeDerivedDistances()
        {
            basemapDistance       = Geometry.AngularError.FeatureCullDistanceReference(BasemapDetailMetres, acuityPixels);
            detailObjectDistance  = Geometry.AngularError.FeatureCullDistanceReference(DetailFeatureMetres, acuityPixels);
            treeDistance          = Geometry.AngularError.FeatureCullDistanceReference(TreeSilhouetteMetres, acuityPixels);
            treeBillboardDistance = Geometry.AngularError.FeatureCullDistanceReference(TreeReliefMetres, acuityPixels);
        }

        /// <summary>
        /// Sets the acuity budget from the product quality tier (Mobile Low 4, Mobile
        /// High 2, Desktop 1, flagship 1) and re-derives the four draw distances, so
        /// choosing a device class moves the whole level-of-detail envelope through the
        /// one dial rather than through a second, per-class distance ladder. A one-shot
        /// author or boot action - never per-frame, so it is safe in edit mode.
        /// </summary>
        public void ApplyAcuityTier(UniverseCreator.Optimization.AdaptiveQuality.QualityTier tier)
        {
            acuityPixels = Geometry.AcuityTier.Resolve(tier);
            RecomputeDerivedDistances();
        }

        /// <summary>
        /// Horizontal distance in metres from the world origin to this root. Height is
        /// deliberately ignored: lifting a world on the Y axis keeps full float precision,
        /// because it is the horizontal spread of the heightfield samples that pushes them
        /// into the coarse part of the float range where the surface jitters, z-fights and
        /// cracks between cells. This is the one number the origin clamp compares and the
        /// inspector reports, so both read the same value instead of each rolling its own.
        /// </summary>
        public float OriginDistanceMetres()
        {
            Vector3 p = transform.position;
            return new Vector2(p.x, p.z).magnitude;
        }

        /// <summary>
        /// True when the root sits farther from the origin than <see cref="maxWorldOriginDistance"/>,
        /// i.e. far enough that float precision visibly degrades across the terrain. Pure and
        /// side-effect-free so the self-test and the inspector agree on the threshold.
        /// </summary>
        public bool IsFarFromOrigin()
        {
            return OriginDistanceMetres() > Mathf.Max(0f, maxWorldOriginDistance);
        }

        /// <summary>
        /// Snaps a resolution to the nearest 2^n+1 inside [min,max]. Unity's
        /// TerrainData rejects anything else, and the mipped Matrix downsampling in
        /// the LOD system assumes the same shape.
        /// </summary>
        public static int SnapToPowerOfTwoPlusOne(int value, int min, int max)
        {
            value = Mathf.Clamp(value, min, max);

            int span = Mathf.Max(1, value - 1);
            int power = Mathf.RoundToInt(Mathf.Log(span, 2f));
            int snapped = (int)Mathf.Pow(2f, power) + 1;

            return Mathf.Clamp(snapped, min, max);
        }

        private void OnDisable()
        {
            // A domain reload or scene close must not leave a worker running against
            // a graph that is about to be unloaded.
            CancelGeneration();
            lock (generationPublicationLock)
            {
                if (lastTile != null) lastTile.ReleaseProductMemory(); // UC-T02-06: release the world-owned tile before clearing retention.
                lastTile = null;
            }

            ChunkManager cm = Chunks;
            if (cm != null) cm.CancelAll();
            ProductMemory.ClearRetained(); // UC-T02-06: still-running consumers retain pins until their finally blocks retire.
        }

        private void OnDestroy()
        {
            // UC-T02-07: a deleted/replaced world cannot remain a channel source for later consumers.
            RiverChannelRegistry.Withdraw(GenerationScheduler.CurrentRun.WorldId);
        }
    }
}
