// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 1: Terrain Core
//
//  File:    ChunkManager.cs
//  Purpose: Virtual chunking controller. The world is one finite continent of
//           chunkCountPerSide^2 cells. In the editor every cell is present, so the
//           terrain reads as a single surface. In play the cells stay put (a finite
//           world has no edge to fall off) but LOD follows the player: the centre
//           square is high-resolution with colliders, the outer ring is low-poly,
//           and one buffer ring is precomputed.
//
//  RECYCLING
//  ---------
//  A cell's GameObject + Terrain + TerrainData are pooled and reused for the life
//  of the world. When a cell's LOD changes we regenerate its heights into the same
//  TerrainData (resolution changed in place) - nothing is ever Destroyed. That is
//  what keeps play stable: no per-frame alloc/free of terrain meshes, so no GC
//  spikes and no hitch when the player crosses a cell boundary.
//
//  THREADING
//  ---------
//  Generation runs on Task.Run (worker). This class only ever touches Unity API on
//  the main thread: it snapshots settings + calls PrepareMainThread before dispatch,
//  and applies the finished OutputBag to TerrainData in PumpCompleted (main thread).
//  It never reads a live component or a UnityEngine.Object off-thread.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UniverseCreator.Integration;
using UniverseCreator.Nodes;
// Aliases, not a namespace import: these are the only types this file needs from the geometry
// helpers, and pulling in the whole namespace could shadow a name in a file this long.
using ChunkBuildPriority = UniverseCreator.TerrainSystem.Geometry.ChunkBuildPriority;
using LoadHysteresis = UniverseCreator.TerrainSystem.Geometry.LoadHysteresis;
using ResidencyAction = UniverseCreator.TerrainSystem.Geometry.ResidencyAction;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>
    /// Virtual chunking controller. Owns the pool of Terrain cells that make up one
    /// world, drives per-cell async generation, and reassigns LOD as the player moves.
    /// </summary>
    // UC-T02-06: editor generation owns native data too; teardown callbacks must run outside Play mode.
    // Update remains explicitly Play-only, and the Editor driver still owns generation pumping.
    [ExecuteAlways, DisallowMultipleComponent]
    public partial class ChunkManager : MonoBehaviour, UniverseCreator.Integration.IPCGDataProvider
    {
        // One pooled terrain cell. Reused for the world's whole lifetime.
        private class Chunk
        {
            public GameObject go;
            public Terrain terrain;
            public TerrainData data;
            public Coord cell;            // which virtual grid cell this represents
            public LODLevel lod;
            public int resolution;

            // Whether this cell counted as resident on the LAST residency sweep. Only read when
            // the opt-in load/unload hysteresis is on, where it is the "currently resident" input
            // LoadHysteresis.Decide needs to hold a cell in the dead band instead of thrashing it.
            public bool resident;

            // Worker handoff. Generate fills tile off-thread; PumpCompleted applies it.
            public StopToken stop;
            public Task task;
            public TileData tile;
            public volatile bool workerDone;
            public bool applied;
            // UC-T02-04: detached native preparation survives pump yields, but never cancellation/replacement.
            public IEnumerator<ChunkCommitStep> commit;
#if UNITY_EDITOR
            public Task commitPrerequisite; // UC-T09-04: archive reads do not block the commit pump.
#endif
            public TerrainData stagedData;
            public bool ownsCommittedData;
            // UC-T02-06: accepted terrain/outputs remain pinned while a replacement is prepared.
            public ProductMemoryBudget.Lease committedOutputMemory, committedHeightsMemory, committedPristineMemory, committedNativeMemory;
            public ProductMemoryBudget.Lease flatHeightsMemory;
            public GenerationRunId publicationRun; // UC-T02-07: metadata belongs to the last accepted surface, not a pending worker.
            public string publicationOwner;
            public bool publicationInProgress; // UC-T09-03: uploaded heights are private until dependent native publication succeeds.
            public TerrainCollider readinessCollider; // UC-T09-03: reuse native collision observations outside frame allocations.
            public bool presentationPending, presentationParked; // UC-T09-03: native ground/collision stay active while dependent presentation is withheld.
            public bool savedDrawHeightmap, savedDrawFoliage;
            public string generationFailure; // UC-T09-03: a failed current capture/worker/commit cannot certify old ground as a completed replacement.

            // UC-T09-04: this existing holder owns serialized recovery, budget leases and staged restoration on the main thread.
            public UCTerrainDormantState dormantTerrain;
            public bool dormantChecked;
            public ProductMemoryBudget.Lease dormantMemory;
            public long dormantBytes, residencyFailureHeadroom, farFailureHeadroom;
            public int residencyAttemptEpoch, farAttemptEpoch;
            public string residencyFailure;
            public IEnumerator<ChunkCommitStep> residencyCommit;

            // T1 incremental-invalidation cache: this cell's retained node products from
            // the last bake, keyed "nodeId:port" → (content hash, product). A re-bake
            // forwards an entry whose hash still matches the node's current content hash
            // and recomputes the rest, so an edit only re-runs the subtree it touched.
            // UC-T02-06: byte-budget tokens release eligible payloads under pressure or when parked;
            // accepted native/output ownership remains pinned separately. Each bake works on its OWN copy
            // and promotes it only when it is the winning run, so a superseded worker can
            // never race it.
            public System.Collections.Generic.Dictionary<string, UniverseCreator.Nodes.RetainedProduct> retained;

            // Which dispatch a worker belongs to, and whether this cell currently owns a
            // worker slot. Both exist because a cell can be re-queued while its previous
            // run is still on the thread pool - QueueGenerate supersedes it, but the
            // thread does not stop instantly.
            //
            // Without runId the superseded worker still sets workerDone on its way out,
            // so the pump reclaims the slot and stamps applied=true while the REAL run is
            // mid-flight. The real run then finishes into a cell the pump will never look
            // at again (applied is already true), so its heights are never written and
            // its slot is never given back: activeWorkers sits one above the truth for
            // the rest of the session.
            //
            // That single stuck unit is the "chunk 16 of 16" freeze. drained never turns
            // true, so settlePhase is forced back to 0 on every pump and the settle never
            // begins - and every water body is placed in SettlePhaseAfter. The terrain
            // finishes and shows; the ocean and the lakes never arrive.
            //
            // So: a worker only reports if it is still the current run, and a re-dispatch
            // inherits the slot it is replacing instead of taking a second one.
            public volatile int runId;
            public bool inFlight;
            public long queuedAt; // UC-T02-08: retained while pending across camera turns and priority refreshes.
            public GenerationDemand demand;

            // Set when this cell was recovered from the scene by its Terrain_x_z name
            // rather than freshly created, so EnsurePool can put it back on the index it
            // already holds terrain for instead of assigning it a new one.
            public bool adopted;

            // True when this chunk's holes map currently has carved quads, so a
            // chunk that never had a tunnel skips the refill work entirely.
            public bool hasCarves;

            // The heightfield exactly as last written to TerrainData. CaptureManualEdits
            // diffs against this to find what the user sculpted. It is the array the
            // graph already allocated, held by reference rather than copied, so the only
            // cost is keeping it from being collected.
            public float[,] appliedHeights;

            // UC Scene/Play repair: only this exact, nonempty adopted native surface is accepted after reload.
            // It may already contain river carving, so acceptance never marks it as pristine current-session ground.
            public TerrainData restoredAcceptedData;

            // The graph's own output for this cell, BEFORE any water dig was cut into
            // it. This is the only surviving record of where the ground was, and a
            // re-fit needs it for two things: to re-cut a moved channel without
            // deepening the one it cut last time, and to fill a channel back in when
            // the body that made it is deleted or moves away.
            //
            // Held only while a carver actually reaches this cell, and dropped the
            // moment none does - see ReapplyCarves. A world with no water pays nothing,
            // and a world with a river pays for the cells the river crosses rather than
            // for all 25. That gating is the difference between a quarter of a megabyte
            // and six and a half.
            //
            // NOT merged into appliedHeights: they are different questions. This one is
            // "where was the ground", that one is "what is on screen now", and the whole
            // job here is telling those two apart.
            public float[,] graphHeights;
#if UNITY_EDITOR
            // UC repair 37: archived pristine heights are kept even for dry ground.
            // Native rounding and seam edits alone do not mean a cut needs filling.
            public bool archiveCarveOrShape;
#endif

            // True once ApplyChunk has written this cell in THIS session, which is the
            // only condition under which the live surface can be trusted to be undug
            // ground when no snapshot exists.
            //
            // A reload wipes graphHeights but leaves the terrain standing, and
            // RestoreSurfaces seeds appliedHeights by reading that terrain back - so on
            // a reloaded river cell the live surface already HAS the channel in it.
            // Adopting it as pristine would make the next re-fit cut a channel into the
            // channel, then into that one, deepening the river every time the spline was
            // touched. This flag is what refuses that, at the cost of a re-fit doing
            // nothing on a reloaded cell until it has been baked once more.
            public bool bakedThisSession;

            // This cell's four boundary rows as last baked. A neighbour welds against
            // these rather than reading heights back out of TerrainData, and `ready`
            // stays false until a real bake has filled them - which is the guard that
            // stops a flat placeholder from dragging a real edge down into a trench.
            public EdgeSet edges = new EdgeSet();

            public MeshFilter wireframeFilter;
            public MeshRenderer wireframeRenderer;
#if UNITY_EDITOR
            public Vector3[] wireframeVertices;
#endif

            // Object-class scatter this cell spawned into the scene. Trees and
            // details are not listed: the TerrainData owns those and overwriting it
            // releases them, while these are real GameObjects that leak otherwise.
            public List<GameObject> scatterObjects = new List<GameObject>();
            public int scatterResourceOwner; // UC-T06-12: collision-free process token; world/region/revision stay on the owning chunk/publication.
            public ScatterApplier.Replacement pendingScatterCommit; // UC-T06-12: accepted resources survive until terrain publication succeeds.
            public GraphVegetationResult pendingGraphScatter; // UC-T06-12: admitted outputs/memory are separate from accepted native placement.
            public readonly Dictionary<GameObject, bool> scatterParkedStates = new Dictionary<GameObject, bool>(); // UC-T06-12: preserve authored inactive states during parking/revisit.
            public readonly Dictionary<GameObject, UCScatterRegionResource> scatterOwnership = new Dictionary<GameObject, UCScatterRegionResource>(); // UC-T06-12: cache tags outside Update/streaming submission.

            // T-VEGLAW. The scatter-only slice of this cell's last bake, kept alive
            // AFTER the pump nulls c.tile so an inspector vegetation-library edit can
            // re-apply scatter over the EXISTING terrain without re-running the graph.
            // It holds ONLY the three fields ScatterApplier.Apply reads - the placed
            // instances (scatter), the detail density grids (detailLayers) and the
            // ecology zone tally (zoneHistogram) - as reference copies, so the far
            // larger heightmap / splatmap / mask arrays in the full OutputBag are still
            // freed when c.tile is dropped. Null until a cell has baked once this
            // session; a re-scatter with a null payload is impossible and falls back to
            // a full build. The height a re-scatter needs is read live off the terrain
            // (ScatterApplier samples terrain.SampleHeight), never from here.
            public OutputBag retainedScatter;
            public bool scatterGroundDirty; // UC-T06-07: only changed native ground re-seats retained legacy placement.
            public long scatterAppearanceRevision, appearanceUpdateRevision; // UC-T06-09: appearance work never replaces the accepted scatter payload.
            public ScatterApplier.AppearanceUpdate appearanceUpdate;
            public TerrainData appearanceData;
            public int appearanceObjectCursor; // UC-T06-09: bounded cached-material refresh, including large authored object lists.
            public ProductMemoryBudget.Lease graphScatterMemory; // UC-T05-03: accepted companion placements remain pinned until replacement/unload.
        }

        // Signature of the world's Terrain Settings as last mirrored onto the cells.
        // Serialized so a domain reload does not look like a settings change and
        // re-push over hand edits made in the native inspector. 0 means never pushed.
        [SerializeField, HideInInspector] private int pushedRenderSignature;

        [Tooltip("What the LOD grid centres on. Defaults to the main camera if unset.")]
        public Transform focus;

        // UC Scene/Play repair: cache both a camera component and its absence until focus ownership changes.
        private Transform densityFocus;
        private Camera densityFocusCamera;
        private bool densityFocusResolved;

        [Tooltip("Material for tunnel walls and floors. Falls back to the terrain material.")]
        public Material tunnelShellMaterial;

        [Tooltip("Colour of the wireframe stand-in drawn while a chunk generates.")]
        public Color wireframePreviewColour = new Color(0.35f, 0.85f, 1f, 1f);

        // ------------------------------------------------------------------
        //  Slice map - the permanent mapping child
        // ------------------------------------------------------------------

        [Tooltip("Draw the virtual chunk boundaries over the whole terrain.")]
        public bool showSliceMap = false;

        [SerializeField] private bool showWireframeGrid = false;

        private void OnDrawGizmos()
        {
            if (showWireframeGrid)
            {
                Gizmos.color = sliceMapColour;
                UniverseCreatorObject uo = Owner;
                if (uo != null && centreCell != null)
                {
                    float size = uo.GetChunkSize();
                    Vector3 center = WorldMinCorner(uo) + new Vector3(centreCell.x * size + size/2f, uo.maxHeightMeters/2f, centreCell.z * size + size/2f);
                    Gizmos.DrawWireCube(center, new Vector3(size, uo.maxHeightMeters, size));
                }
            }
        }

        [Tooltip("Colour of the slice map lines.")]
        public Color sliceMapColour = new Color(0.15f, 1f, 0.25f, 1f);

        [Tooltip("Metres the map floats above the surface so it is not z-fighting the terrain.")]
        public float sliceMapHeightOffset = 2f;

        [Tooltip("Samples along each cell edge. Higher follows the surface more closely.")]
        [Range(1, 32)] public int sliceMapSamplesPerCell = ChunkSliceMap.DefaultSamplesPerCell;

        [Tooltip("Follow the generated surface. Off draws the map flat at the world base.")]
        public bool sliceMapFollowsSurface = true;

        // The one permanent mapping child. Serialized, so it is found again after a
        // domain reload rather than being respawned - it is never created or destroyed
        // in play mode.
        [SerializeField, HideInInspector] private GameObject sliceMapObject;
        [SerializeField, HideInInspector] private MeshFilter sliceMapFilter;
        [SerializeField, HideInInspector] private MeshRenderer sliceMapRenderer;
        private Material sliceMapMaterial;

        // Shared across every chunk: one material for all previews, built lazily because
        // which unlit shader exists depends on the render pipeline in use.
        private Material wireframeMaterial;
#if UNITY_EDITOR
        private readonly List<Chunk> sceneWireframes = new List<Chunk>();
#endif

        // Speed-adaptive streaming: scale vegetation density and boost LOD ring when moving fast.
        private float currentVegetationDensityMultiplier = 1f;
        private int lodRingBoost = 0;

        // The boost that the current LOD assignment was actually built with. Compared
        // against lodRingBoost so a band change re-classifies even when the focus has
        // not crossed into a new cell.
        private int appliedRingBoost = 0;

        // Horizontal travel direction, normalised, in world XZ. Zero when near-stationary.
        // Fast movers prefetch AHEAD along this rather than growing the window in every
        // direction, so a jet's resident set does not balloon behind it where it will
        // never look - the memory spike that would take a phone out. See UpdateSpeedAdaptive.
        private Vector3 streamForward = Vector3.zero;

        // Cells to keep resident ahead of the mover, along streamForward, on top of the
        // base window. Set from speed in UpdateSpeedAdaptive; the applied copy lets a
        // change re-classify without a cell crossing, exactly like appliedRingBoost.
        private int prefetchAheadCells = 0;
        private int appliedPrefetchAhead = 0;

        // Last focus position, for measuring speed when the mover has no physics body.
        private Vector3 lastFocusPos;
        private bool hasLastFocusPos;
        private float measuredSpeedKmh;

        private UniverseCreatorObject owner;
        private readonly List<Chunk> pool = new List<Chunk>();
        private readonly Dictionary<Coord, Chunk> byCell = new Dictionary<Coord, Chunk>();

        private Coord centreCell;
        private bool built;
        private int activeWorkers;

        // UC-T02-04: measured deadlines replace the fixed inter-chunk sleep; native overruns remain visible.
        private double commitPumpStarted;
        private int commitPumpSteps;
        private readonly ChunkCommitMetrics commitMetrics = new ChunkCommitMetrics();
        /// <summary>Measured native stage costs, payload bounds and soft-budget overruns for this manager's lifetime.</summary>
        public ChunkCommitMetrics CommitMetrics => commitMetrics;

        // Cells waiting for a free worker slot, highest priority (nearest player) first.
        private readonly List<Chunk> pending = new List<Chunk>();

        // UC-T02-04: each final publication stitches its own neighbourhood before returning.

        // T-VEGLAW. Cells queued for a read-only re-scatter - an inspector
        // vegetation-library edit re-applying its prototypes over the EXISTING terrain
        // with NO worker, NO graph eval and NO height/splat/hydrology change. Drained
        // one cell per pump on the same yield clock as an apply, so a full re-scatter
        // fills in visibly and never freezes the editor (the P-HANG invariant). A full
        // RebuildAll clears this: a rebuild re-applies scatter itself, so a pending
        // re-scatter behind it would be redundant work on ground about to be replaced.
        private readonly List<Chunk> rescatterQueue = new List<Chunk>();
        private GenerationRunId rescatterRun; // UC-T02-01: queued vegetation work belongs to one world revision.

        // Set whenever something invalidates the welded state - a queued bake, a
        // resolution change, a world-size change - and cleared by the settle stitch
        // PumpCompleted runs once the queue drains. Without it a run whose last cell
        // was superseded would retire with nothing written and never re-weld.
        private bool settleStitchPending;

        // Which step of the end-of-world settle we are on, advanced ONE per pump so no
        // single pump runs the whole finishing pass on the main thread. 0 = not settling.
        //
        // WHY THIS EXISTS (the 96% hang)
        // ------------------------------
        // The settle used to run every step - stitch, slice map, carver re-fit (which
        // re-solves every river), hydrology spawn - in the one pump where the queue
        // drained. GetProgress reads done/pool.Count, so on 25 tiles the bar reached
        // 24/25 = 96% and then FROZE there: the main thread was inside that one blocking
        // pump doing all the end-of-world work with no repaint and no progress report, so
        // the whole finishing pass was billed invisibly to "the last chunk". Splitting it
        // one phase per pump lets the view repaint and the bar advance 96 -> 100 between
        // steps, and bounds each pump's main-thread cost to a single phase.
        private int settlePhase;
        private UCWaterBody[] settleWaterOrder; // UC-T04-07: one revision-owned surface refresh per pump, after final terrain/hydrology.
        private int settleWaterIndex;
        private const int SettlePhaseStitch     = 1;   // weld the final grid
        private const int SettlePhaseSliceMap   = 2;   // refresh the slice/section map
        private const int SettlePhaseCarvers    = 3;   // re-fit water to settled ground
        private const int SettlePhaseAfter      = 4;   // fire the armed one-shot (hydrology)
        private const int SettlePhaseCount      = 4;

        // A one-shot fired the moment the world next settles (see the drain block in
        // PumpCompleted). The regenerate path arms it via RunAfterSettle so the
        // hydrology spawn reads the FINAL surface instead of the flat baseline the
        // async bake starts from - rivers can only trace a real downhill, and lakes
        // can only find the real low ground, once the heights actually exist.
        //
        // A QUEUE, not a single action (freeze Fix A). The finishing pass used to run
        // the whole hydrology spawn + carve fold-in + sea-level re-bake in ONE pump, so
        // the Scene view froze for the entire finish (the ~30 s modal). The regenerate
        // path now arms the finish as SEVERAL ordered steps and SettlePhaseAfter runs
        // exactly ONE per pump, so the view repaints and the progress bar advances
        // between each heavy step. A fresh arming clears the queue, so a burst of
        // regenerates still finishes once, from the last one.
        private readonly Queue<System.Action> pendingAfterSettle = new Queue<System.Action>();

        // The per-cell hysteresis gate on the heightmap pixel error (L-49/L-50). Owns
        // the decision of WHEN to write Terrain.heightmapPixelError - the maths of the
        // value itself lives in Geometry.AngularError. Assigning that property rebuilds
        // the patch LOD tree, so the gate skips writes that have not crossed the
        // hysteresis band, which is what lets a still view settle to zero writes.
        private readonly Geometry.TerrainDensityController _density = new Geometry.TerrainDensityController();

        // ---- ECOLOGY SNAPSHOT -------------------------------------------------
        //
        //  The species tables and sample settings every cell of the current rebuild
        //  scores its vegetation against. Resolved once and then shared, for two
        //  separate reasons.
        //
        //  Cost is the lesser one: BuildFor walks the hierarchy for the vegetation
        //  manager and asks it to resolve its settings, and a 15x15 world would pay
        //  that 225 times over for an answer that cannot differ between cells.
        //
        //  Agreement is the real one. ResolveSettings reads the season phase live, so
        //  resolving per cell would let the tables shift mid-bake if the clock moved
        //  between two dispatches - the far side of the world scored against a later
        //  season than the near side, with a species boundary running down the middle.
        //  Species identity is not a seasonal property: a spruce does not become a
        //  birch in autumn. One snapshot per rebuild is what makes the whole world
        //  agree about what grows where.
        //
        //  Null after resolution is the ordinary answer - the world has not switched
        //  ecology on - which is why the flag is separate: without it that null would
        //  be re-derived for every cell.
        //
        //  Dropped when the world is rebuilt or rebound, and at no other time. A
        //  streaming cell that arrives later is deliberately scored against the same
        //  snapshot its neighbours were, because that is what stops a cell loaded at
        //  dusk from growing a different forest than the one beside it.
        private Ecology.EcoScatterContext bakeEcology;
        private bool bakeEcologyResolved;

        // Per-bake whole-world drainage memo (Step 42): the sea-level floor and every
        // hydrology node re-solve the SAME chunk-independent whole-world drainage on
        // every chunk. A fresh cache per bake lets the first chunk's solve serve the
        // rest byte-for-byte. Same lifecycle as bakeEcology - dropped when the world is
        // rebuilt or rebound (a graph edit funnels through RebuildAll), never mid-bake.
        private WorldDrainageCache bakeDrainage = new WorldDrainageCache();

        internal LakeDistributionReport GraphLakeReport(string nodeId) => bakeDrainage.LakeReport(nodeId);

        // Per-bake node priming (Step 42): PrepareMainThread copies each node's authored
        // data (curve samples, imported texture pixels) to plain arrays for the worker,
        // which is CONSTANT across a bake. Primed once per bake instead of once per
        // dispatch, so a 900-chunk world does not GetPixels() a texture 900 times on the
        // main thread. Reset beside bakeEcologyResolved.
        private bool bakeNodesPrimed;
        // UC-T01-06: copied inputs are shared across this bake; workers and applying tiles hold leases.
        private GenerationSnapshot bakeSnapshot;
        private System.Threading.Tasks.Task<bool> bakeClimatePreparation;
        private string bakeInputFailure;
        // UC-T02-01: unlike each cell's local runId, this identity also covers setup, materials and environment hooks.
        private GenerationRunId bakeRun;
        private WorldGenerationScheduler bakeScheduler;

        private void RetireBakeSnapshot()
        {
            bakeDrainage?.Dispose(); // UC-T02-06: cancelled workers retain tile pins, but retired coarse cache residency is released.
            GenerationSnapshot previous = bakeSnapshot;
            bakeSnapshot = null;
            bakeNodesPrimed = false;
            bakeClimatePreparation = null; bakeInputFailure = null;
            if (previous != null) previous.Release();
        }

        // PLG-4: plugin bake integration, primed on the main thread beside bakeNodesPrimed.
        // bakePluginShapes holds the terrain shapes enabled IUCTerrainShapeProviders contributed
        // for this bake (folded into ShapeRequests); bakeEndHooksFired latches the end-of-bake
        // hooks to one firing per bake. Both are inert when no plugin is enabled.
        private UniverseCreator.PluginContract.UCPluginContext bakePluginCtx;
        private System.Collections.Generic.List<TerrainShapeRequest> bakePluginShapes;
        private bool bakeEndHooksFired;

        // ENG-1a: the live node-id set for THIS bake, snapshotted on the main thread beside the
        // content hashes. Each cell's cross-bake retained cache (Chunk.retained) is pruned to it
        // in the worker, so a node that was deleted stops having its heightmap-sized product
        // copied forward on every bake. Bounds the store to (live nodes x ports) per cell. Null
        // until the first prime of a bake; read-only once set, so a worker Task may read it.
        private System.Collections.Generic.HashSet<string> bakeLiveNodeIds;

        public bool IsGenerating
        { 
            get 
            { 
                if (activeWorkers > 0 || pending.Count > 0 || setupDepth > 0 || IsRebuildingAll)
                    return true;

                // A staged settle is still work: the phases run across pumps after the
                // queue drains, so without this the driver would stop ticking mid-settle
                // and the finishing phases (stitch/slice/carvers/hydrology) would stall
                // until some unrelated event pumped again.
                if (settlePhase > 0) return true;

                for (int i = 0; i < pool.Count; i++)
                    if (pool[i].workerDone && !pool[i].applied) return true;

                return false;
            } 
        }
        public bool IsRebuildingAll { get; private set; }

        /// <summary>
        /// Terrain pixel-error writes performed in the last density pass (G-04 done-when):
        /// a camera holding still crosses no hysteresis band and so reads zero here. Exposed
        /// for the debug HUD to prove the still-camera guarantee rather than assert it.
        /// </summary>
        public int DensityWritesThisFrame => _density.WritesThisFrame;

        /// <summary>Terrain pixel-error writes over this manager's lifetime.</summary>
        public int DensityWritesTotal => _density.WritesTotal;

        /// <summary>
        /// Whether this world owes the main thread anything at all. False means the pump
        /// has nothing to do and can be skipped outright.
        /// </summary>
        /// <remarks>
        /// The reason this is a property and not just "IsGenerating" is the handoff gap:
        /// a worker can be finished (workerDone) while its heights are still waiting for
        /// a pump to write them, and at that moment activeWorkers has already been
        /// decremented. Pumping only while IsGenerating would strand exactly those cells.
        ///
        /// It exists because an idle editor was not idle. The edit-mode driver ran a full
        /// pump on every EditorApplication.update tick, and that tick fires far more often
        /// while the mouse is moving - so the world appeared to be recomputing itself in
        /// response to the cursor. Nothing was actually regenerating, but the cost was
        /// real and so was the impression. One boolean in front of the pump is what makes
        /// an idle world free, which is the only acceptable resting state for a tool that
        /// sits in the editor all day.
        /// </remarks>
        public bool HasWork
        {
            get
            {
                // A queued re-scatter is real main-thread work even though no chunk is
                // "generating" - the edit-mode driver gates its pump on HasWork, so
                // without this the re-scatter queue would sit undrained until some
                // unrelated event ticked the pump. It is deliberately NOT folded into
                // IsGenerating: a re-scatter shows no "Generating chunks" progress item
                // and arms no settle (it changes no heights), and IsGenerating drives
                // both of those.
                return IsGenerating || rescatterQueue.Count > 0 || appearanceWorkPending || readinessRefreshPending || HasTerrainResidencyWork;
            }
        }

        /// <summary>
        /// Non-zero while a rebuild is still laying out cells and allocating heightfields,
        /// before it has queued anything.
        /// </summary>
        /// <remarks>
        /// RebuildAll can yield during climate preparation, and RebuildLayout yields
        /// between flat terrain uploads. The editor pump runs inside those yields, and until this existed it
        /// saw an empty queue with no active workers, concluded the world had settled, and
        /// cleared IsRebuildingAll - retiring the progress item before the first chunk was
        /// even queued. That is why committing a field showed no background task: the only
        /// window in which the work was advertised was the one the pump kept closing.
        ///
        /// A depth rather than a bool because a second commit can arrive while the first
        /// is still awaiting, and the inner one finishing must not declare the outer done.
        /// </remarks>
        private int setupDepth;

        /// <summary>
        /// Fraction of the world's cells that are not waiting on a bake, 0-1.
        /// </summary>
        /// <remarks>
        /// Reports a definite fraction during setup rather than 1: the queue is empty
        /// while cells are still being allocated, and a full bar that then jumps back to
        /// zero reads as a finished job restarting. Progress.Report treats a negative
        /// value as indeterminate, which is exactly what that phase is.
        /// </remarks>
        public float GetProgress()
        {
            if (setupDepth > 0) return -1f;
            if (pool.Count == 0) return 1f;

            int busy = activeWorkers + pending.Count;
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].workerDone && !pool[i].applied) busy++;

            int done = pool.Count - busy;
            if (done < 0) done = 0;
            float baked = (float)done / pool.Count;

            // The finishing settle is real work the bar must not skip. Every chunk being
            // baked used to read as 100% while the settle (stitch/slice/carvers/hydrology)
            // still ran synchronously - the frozen "96%" the user saw was actually the bar
            // parked at the last pre-settle value while that pass blocked the thread. Now
            // the settle is staged one phase per pump, so map the phases onto the top slice
            // of the bar: it keeps advancing 96 -> 100 as each phase completes, and never
            // shows a full bar over a world that is still finishing.
            if (settlePhase > 0)
            {
                float phaseFrac = (float)(settlePhase - 1) / SettlePhaseCount;   // 0..1 across phases
                return Mathf.Lerp(0.96f, 1f, phaseFrac);
            }

            // No settle owed (settlePhase == 0): the fraction is honest as-is. Fully baked
            // with no settle pending is a genuinely finished world, so 1f is correct here.
            return baked;
        }

        /// <summary>
        /// One line describing what the world is doing, for the editor's background
        /// task area. Names the phase and counts the cells, because the whole point of
        /// the indicator is to answer "did my edit actually take effect".
        /// </summary>
        public string GetProgressLabel()
        {
            if (setupDepth > 0) return "Preparing terrain cells...";

            // Name the finishing phase so the top of the bar reads as real work rather than
            // a stall. This is the "96% hang" made legible: the user now sees welding /
            // mapping / water-fitting / hydrology instead of a frozen number.
            switch (settlePhase)
            {
                case SettlePhaseStitch:   return "Finishing - welding chunk seams...";
                case SettlePhaseSliceMap: return "Finishing - mapping terrain sections...";
                case SettlePhaseCarvers:  return "Finishing - fitting water to terrain...";
                case SettlePhaseAfter:    return "Finishing - water surfaces and world data...";
            }

            int outstanding = activeWorkers + pending.Count;
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].workerDone && !pool[i].applied) outstanding++;

            if (outstanding <= 0) return "Finishing terrain...";

            int total = pool.Count > 0 ? pool.Count : outstanding;
            int done = Mathf.Max(0, total - outstanding);
            return "Generating terrain - chunk " + (done + 1) + " of " + total;
        }

        // =====================================================================
        //  CARVES
        //
        //  A carve is a tunnel opening: a world-space box where terrain surface is
        //  removed and replaced with a shell (walls + floor). Both halves live here,
        //  OUTSIDE the graph, on purpose - a graph re-run rebuilds heights from
        //  scratch, and a tunnel must not vanish when a noise slider moves.
        //  ApplyChunk re-stamps them after every generation.
        // =====================================================================

        private class Carve
        {
            public int id;
            public Bounds bounds;
            public TunnelShellSettings settings;

            // The shell that seals the cut. Without it the hole is see-through and,
            // worse, collider-free - anything standing there falls out of the world.
            public GameObject shell;
            public Mesh mesh;
            public MeshCollider collider;

            // Shell geometry follows the terrain surface, so it is stale whenever the
            // heightfield under it changes and must be rebuilt after a regeneration.
            public bool shellDirty;
        }

        private readonly List<Carve> carves = new List<Carve>();

        // Handles are ids, not list indices: releasing one tunnel would otherwise
        // shift every later index and silently repoint the caller's handle at
        // someone else's tunnel.
        private int nextCarveId = 1;

        // U-3: the tunnel/metro-portal holes this manager is holding open on behalf of a path tool's CutOpening
        // requests, keyed by the request's sourceId so a withdrawn or moved request can find and fill its own hole.
        // NOT serialised, and it lives and dies with `carves` above -- both are empty after a domain reload, so the
        // next settle re-cuts every still-held opening straight from the request set, the same reversible-sync
        // discipline the dam governance follows rather than persisting an edit. The value is the CarveTunnel handle;
        // the box it was cut with is read back off the carve itself, so a moved mouth is caught without storing bounds
        // twice.
        private readonly Dictionary<string, int> openingCarves = new Dictionary<string, int>();

        // Key snapshot reused by the tunnel reconcile, so syncing the holes each settle does not allocate a list just
        // to iterate a dictionary it also edits.
        private readonly List<string> openingReconcileKeys = new List<string>();

        // Parents every shell so the hierarchy stays readable and one SetActive can
        // hide the lot during debugging.
        private Transform shellRoot;

        // =====================================================================
        //  LIFECYCLE
        // =====================================================================

        /// <summary>
        /// Binds this manager to its world component. The manager lives on the
        /// ChunkManager child; owner is the UniverseCreatorObject on the root.
        /// UC-T02-01: cancels the prior binding's work before replacing its world authority.
        /// </summary>
        /// <param name="owner">New world owner; null leaves owner resolution to the hierarchy.</param>
        public void Initialize(UniverseCreatorObject owner)
        {
            CancelAll(); // UC-T02-01: rebinding cannot leave a previous world's workers able to publish.
            if (this.owner != null && !ReferenceEquals(this.owner, owner))
            {
                foreach (var chunk in pool) RetireChunkScatter(chunk); // UC-T06-12: a new world never inherits the former world's vegetation resources.
                vegetationManager = null; instancing = null;
            }
            this.owner = owner;
            densityFocus = null; densityFocusCamera = null; densityFocusResolved = false;
            bakeRun = default;
            bakeScheduler = null;

            // A different world means different species, so the snapshot taken for the
            // previous one is not merely stale - it belongs to another terrain.
            bakeEcology = null;
            bakeEcologyResolved = false;

            // Same lifecycle for the drainage memo and node-priming flag (Step 42): a
            // rebind is a new world/graph, so last world's solves and primed arrays must
            // not carry over.
            bakeDrainage = new WorldDrainageCache();
            bakeNodesPrimed = false;
            bakeEndHooksFired = false;   // PLG-4: re-arm the end-of-bake hooks for the new bake

            // Same for the shaping inbox: a rebind means a different world, whose inbox
            // is a different component (or none). Re-found lazily on the next access.
            shapeInbox = null;
            shapeInboxResolved = false;
        }

        private UniverseCreatorObject Owner
        {
            get
            {
                if (owner == null) owner = GetComponentInParent<UniverseCreatorObject>();
                return owner;
            }
        }

        // The path-tool shaping inbox for this world, found once and cached like Owner.
        // A find, never a create: a world with no path tool must not gain a component
        // from being baked, so this stays null there and the shaping passes no-op.
        private TerrainShapeInbox shapeInbox;
        private bool shapeInboxResolved;

        /// <summary>
        /// The terrain shapings a path tool has left for this world, or null if there
        /// is no inbox. Read by the bake and the re-cut to conform roads and key dams;
        /// re-derived from the request each pass, never a stored edit, so it survives a
        /// regenerate and a withdrawn request heals on the next rebuild. Latched only
        /// once an owner exists to search from, so binding order cannot cache a false
        /// miss before the world is wired up.
        /// </summary>
        private IReadOnlyList<TerrainShapeRequest> ShapeRequests
        {
            get
            {
                if (!shapeInboxResolved)
                {
                    UniverseCreatorObject o = Owner;
                    if (o != null)
                    {
                        shapeInbox = TerrainShapeInbox.FindFor(o.gameObject);
                        shapeInboxResolved = true;
                    }
                }
                IReadOnlyList<TerrainShapeRequest> inbox = shapeInbox != null ? shapeInbox.Requests : null;

                // PLG-4: fold in the shapes enabled plugins contributed for this bake. None ->
                // return the inbox list untouched (zero alloc, byte-identical to pre-plugin UC).
                // Some -> a fresh combined list; the inbox's own list is never mutated.
                if (bakePluginShapes == null || bakePluginShapes.Count == 0) return inbox;

                var merged = new List<TerrainShapeRequest>(
                    (inbox != null ? inbox.Count : 0) + bakePluginShapes.Count);
                if (inbox != null)
                    for (int i = 0; i < inbox.Count; i++) merged.Add(inbox[i]);
                merged.AddRange(bakePluginShapes);
                return merged;
            }
        }

        /// <summary>
        /// PLG-4: builds the read-only context the host hands plugins for this bake - world
        /// bounds, ground sample spacing, sea level (from the water manager if present) and a
        /// height sampler onto the finished surface. Spatial fields are always set; the height
        /// sampler reads whatever is currently applied, so it is meaningful at OnBakeEnd.
        /// </summary>
        private UniverseCreator.PluginContract.UCPluginContext BuildPluginContext(UniverseCreatorObject o)
        {
            Vector3 min = WorldMinCorner(o);
            Vector3 size = o.GetWorldSize();
            var ctx = new UniverseCreator.PluginContract.UCPluginContext
            {
                WorldBounds = new Bounds(min + size * 0.5f, size),
                PixelSizeMetres = o.GetMetersPerPixel(),
                SampleHeightMetres = SampleHeightAt
            };

            UniverseCreator.TerrainSystem.UCWaterSystemManager water =
                o.GetComponentInChildren<UniverseCreator.TerrainSystem.UCWaterSystemManager>(true);
            if (water != null) ctx.SeaLevelMetres = water.nodeSeaLevel * o.maxHeightMeters;

            return ctx;
        }

        private void OnEnable()
        {
            // Editor drives PumpCompleted itself (no play loop), so only hook play.
            if (Application.isPlaying) RestoreSurfaces(); // UC Scene/Play repair: Play entry restores saved sculpt/rivers; regeneration is an explicit world action.

            // The map mesh is DontSave, so it does not survive a scene load or a
            // domain reload. The child does; only its contents need refilling, and
            // that is a refill rather than a spawn.
            RefreshSliceMap();
        }

        // Seconds between streaming evaluations at runtime.
        //
        // The editor runs the graph once per change and is driven by an explicit pump, so
        // this is a runtime-only concern. In play the temptation is to re-evaluate every
        // frame, but the LOD grid only changes when the focus crosses a cell boundary -
        // at walking pace that is seconds apart, so a per-frame HandleStreaming spends a
        // full ring-distance sweep over every cell to discover nothing changed.
        //
        // That matters most on the platform least able to afford it. A phone throttles
        // the CPU under sustained load and suspends background work outright, so a
        // per-frame sweep does not just cost frames, it makes the device hot enough that
        // the OS starts taking them away. Mobile therefore evaluates less often, and the
        // interval is wall-clock rather than a frame count so a throttled device gets the
        // same world-space behaviour as a fast one - it just does fewer redundant checks
        // between boundary crossings.
        private const float StreamIntervalDesktop = 0.1f;
        private const float StreamIntervalMobile = 0.35f;

        private float nextStreamTime;

        private void Update()
        {
            if (!Application.isPlaying) return;

            // The apply pump stays per-frame: it is capped at one chunk and it is what
            // gets finished ground onto the screen, so delaying it would only make the
            // world fill in more slowly for no saving.
            PumpCompleted();

            if (Time.unscaledTime < nextStreamTime) return;

            float interval = Application.isMobilePlatform
                ? StreamIntervalMobile
                : StreamIntervalDesktop;

            // Scheduled from now rather than by advancing the previous deadline, so a
            // device that stalls or a game that was paused does not wake up owing a burst
            // of catch-up evaluations.
            nextStreamTime = Time.unscaledTime + interval;

            HandleStreaming();

            // Per-view density maintenance (L-49/L-50). HandleStreaming re-runs the LOD
            // pass only when the focus cell moves, so on its own a still player who zooms,
            // resizes the window or changes field of view would keep a stale pixel error.
            // This tick re-derives every resident cell's acuity budget against the LIVE
            // view at the stream cadence and lets the hysteresis gate absorb the churn: a
            // genuinely still view crosses no band and writes nothing, so it stays free.
            //
            // Play-mode only by construction - it sits past the isPlaying guard at the top
            // of Update, so the editor never runs whole-world per-frame density math on top
            // of the full edit-mode render. The one-shot writes at the apply/classify sites
            // keep the value fresh the instant a cell changes; this only catches view
            // changes that move no cell.
            if (owner != null)
            {
                _density.BeginFrame();
                foreach (Chunk c in byCell.Values)
                    ApplyDensity(owner, c);
            }
        }

        private void OnDisable()
        {
            CancelAll();
#if UNITY_EDITOR
            ReleaseAcceptedArchiveMemory(); // UC repair 37: release the active ledger while retaining the saved scene reference.
#endif
            RestoreDormantBeforeDisable(); // UC-T09-04: preserve authored native content across disable/domain reload.
            ReleaseAllFarTerrain();

            // The one shared water material is HideFlags.DontSave and owned by nothing,
            // so without this it is a leaked material per domain reload. The bodies
            // themselves are UCWaterBody objects with their own lifetimes; nothing here
            // takes those away.
            UCWaterMaterials.ReleaseShared();
        }

        // =====================================================================
        //  BUILD / REBUILD
        // =====================================================================

        /// <summary>
        /// (Re)generates every cell in the world at its current LOD. Called on first
        /// enable and whenever a world setting that changes the grid is committed.
        /// UC-T01-09: invalid graph topology/domains are logged and return before terrain allocation or bake-state changes.
        /// UC-T02-01: starts a shared world revision; superseded setup continuations and products are rejected.
        /// UC repair 35: logs Generation complete once the current resident scope and dependent work have accepted this revision; failed/cancelled runs never log success.
        /// </summary>
        public void RebuildAll() { RebuildAll(default); }

        // UC-T02-01: the world entry point has already assigned the revision before arming its after-settle hooks.
        internal async void RebuildAll(GenerationRunId requestedRun
#if UNITY_EDITOR
            , string candidateArchiveRoot = null, bool boundArchiveNative = false, TerrainGrowthPlan? growth = null
#endif
            )
        {
            UniverseCreatorObject o = Owner;
            if (o == null || o.graph == null) return;
            // UC-T01-09: direct callers must pass the same gate before EnsurePool/EnsureFlatDataAsync can write terrain.
            if (!o.ValidateGenerationGraph()) return;
#if UNITY_EDITOR
            // UC repair 37: all Editor rebuild callers share the durable world archive.
            if (!Application.isPlaying && (o.UsesFullDetailArchive || growth.HasValue))
            {
                candidateArchiveRoot ??= HasAcceptedTerrainArchive
                    ? ResolveArchiveDirectory(acceptedTerrainArchive.ProjectDirectory)
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), "UCTerrainArchives");
                boundArchiveNative |= o.UsesFullDetailArchive;
            }
#endif
            o.RefreshProductMemoryLimit(); // UC fix: a budget edited after the first job must apply to this rebuild.
            {
                int recommendedMiB = o.RecommendedProductMemoryMiB();
                long limitMiB = o.ProductMemory.LimitBytes / (1024 * 1024);
                Coord cells = o.TerrainCells.size;
                if (limitMiB < recommendedMiB)
                    Debug.LogWarning("[Universe Creator] Generated Payload Budget is " + limitMiB + " MiB but this world (" + cells.x + "x" + cells.z +
                        " cells at " + o.GetChunkResolution() + " samples) has a planning estimate of " + recommendedMiB + " MiB for native terrain plus working headroom. " +
                        "Raise it or enable Auto-fit Budget on the Universe Creator World, otherwise chunk generation can fail with UC-T02-06.", o);
            }
            CancelAll();
            bakeScheduler = o.GenerationScheduler;
            GenerationRunId run = requestedRun.IsAssigned ? requestedRun : bakeScheduler.BeginRun();
            if (!bakeScheduler.IsCurrent(run)) return;
            bakeRun = run;

            generationCompletionPending = true; // UC repair 35: streaming, layout-only and sculpt refreshes do not arm full-build completion.
            IsRebuildingAll = true;
            settleStitchPending = true;
            settlePhase = 0;   // a fresh build must settle from the top, not resume a stale phase
            settleWaterOrder = null; settleWaterIndex = 0; // UC-T04-07: superseded water work cannot carry into the next run.

            // T-VEGLAW. A full rebuild re-applies scatter on every cell as its bake
            // lands, so any read-only re-scatter still queued from a prior inspector
            // edit is now redundant - and worse, it would run against ground the rebuild
            // is about to replace. Drop it here so the rebuild is the single source of
            // this world's scatter for the duration.
            ClearPendingScatter(); // UC-T06-12: a rebuild abandons queued companion memory without changing accepted placements.

            // A rebuild is the moment the world is allowed to change its mind about
            // ecology: a committed inspector edit, a new preset, useEcology being
            // switched on. Dropped rather than re-resolved here, so a world with no
            // ecology never pays for a lookup and the first cell to dispatch is what
            // decides whether one happens at all.
            bakeEcology = null;
            bakeEcologyResolved = false;

            // Drainage memo + node priming reset for the new bake (Step 42). A rebuild is
            // exactly when the graph may have changed, so both are dropped here and only
            // here, in step with the ecology snapshot above.
            bakeDrainage = new WorldDrainageCache();
            bakeNodesPrimed = false;
            bakeEndHooksFired = false;   // PLG-4: re-arm the end-of-bake hooks for the new bake

            // The vegetation registry goes with it (V-58). Every cell that survives this
            // rebuild re-registers as its scatter lands, so emptying the registry here
            // costs nothing and closes the one case per-chunk release cannot: a cell
            // whose apply is cancelled mid-rebuild would otherwise keep reporting the
            // counts it had before the graph changed. The panel reads zero and climbs
            // back, which is what a rebuild actually looks like.
            // Held across the awaits below. The pump ticks inside them, and without this
            // it would see an empty queue, call the world settled, and close the progress
            // item before the first cell was queued.
            setupDepth++;

            try
            {
#if UNITY_EDITOR
                if (growth is TerrainGrowthPlan expansion) BeginTerrainGrowth(o, expansion);
#endif
                // UC climate restore: reject/prepare strict prerequisites before layout or native data can be replaced.
                bakeClimatePreparation = PrepareBakeClimateAsync(o, run);
                if (!await bakeClimatePreparation || !o.GenerationScheduler.IsCurrent(run))
                {
#if UNITY_EDITOR
                    if (growth.HasValue && bakeRun.Equals(run)) CancelPendingTerrainGrowth();
#endif
                    return;
                }
#if UNITY_EDITOR
                if (candidateArchiveRoot != null)
                {
                    try
                    {
                        // UC repair 37: a restarted rebuild shares the writer and scratch limit with the retiring one.
                        await ArchiveCaptureRetirement;
                        if (o == null || !bakeScheduler.IsCurrent(run)) return;
                        BeginArchiveCapture(candidateArchiveRoot, o.TerrainCells, run, boundArchiveNative,
                            FocusCell(o), o.GetStreamRadius(), growth?.Protected ?? default);
                        if (growth.HasValue)
                        {
                            var capture = archiveCapture;
                            capture.GrowthPreparation = PrepareTerrainGrowthAsync(o, growth.Value, capture);
                            await capture.GrowthPreparation;
                            if (!bakeScheduler.IsCurrent(run) || capture != archiveCapture) return;
                        }
                    }
                    catch (System.Exception error)
                    {
                        if (!bakeRun.Equals(run) || !bakeScheduler.IsCurrent(run)) return;
#if UNITY_EDITOR
                        if (growth.HasValue) CancelPendingTerrainGrowth();
#endif
                        FailBakeInputCapture(o, "Terrain archive initialization failed: " + error.Message, error);
                        return;
                    }
                }
#endif
                UCVegetationSystemManager rebuildVeg = EnsureVegetationManager();
                if (rebuildVeg != null
#if UNITY_EDITOR
                    && !growth.HasValue
#endif
                    ) rebuildVeg.ClearRegistry(); // UC climate restore: prerequisite rejection retains accepted scatter too.
                EnsurePool(o);

                // UC repair 37: graph cells get native data at staged commit. Existing
                // accepted/sculptable surfaces stay attached until their replacement accepts.
                centreCell = FocusCell(o);

                // Edit mode holds the entire world; play mode holds a window around the
                // player. Applied before dispatch so the loop below only queues cells that
                // are actually up - a bake into a disabled object is a worker slot spent on
                // terrain nobody can see.
                ApplyStreamWindow(o);

                for (int i = 0; i < pool.Count; i++)
                {
                    Chunk c = pool[i];

                    // Surplus cells from a larger previous grid are parked inactive and still
                    // carry their old coordinates. Baking them would spend worker slots on
                    // terrain nobody can see and write heights into a disabled object.
                    if (c.go == null || !c.resident) continue; // UC-T09-03: hidden initial cells still need a bake.
#if UNITY_EDITOR
                    if (growth is TerrainGrowthPlan plan && !plan.NeedsGeneration(c.cell)) continue;
#endif

                    int ring = DualLODSystem.RingDistance(c.cell.x, c.cell.z, centreCell.x, centreCell.z);
                    c.lod = o.ShouldRenderWholeWorld() ? LODLevel.High : DualLODSystem.Classify(ring, o.highLODRingSize, o.residentWindowPerSide);
                    QueueGenerate(o, c);
                }

                built = true;

                // Each commit links its neighbours; settlement refreshes the final slice.
                RefreshSliceMap();
            }
#if UNITY_EDITOR
            catch (System.Exception error) when (growth.HasValue)
            {
                if (!bakeRun.Equals(run) || !bakeScheduler.IsCurrent(run)) return;
                CancelPendingTerrainGrowth();
                FailBakeInputCapture(o, "Terrain expansion setup failed: " + error.Message, error);
            }
#endif
            finally
            {
                setupDepth = Mathf.Max(0, setupDepth - 1);
            }
        }

        /// <summary>
        /// Runs each non-null action exactly once, on the first pumps after the
        /// world next settles - the queue fully drained and the settle stitch done.
        /// UC-T02-01: actions from a replaced or cancelled world revision are discarded.
        /// </summary>
        /// <remarks>
        /// RebuildAll is async: cells may still hold previous ground or have no native
        /// surface while its bake is in flight, so anything that must read the final surface (the
        /// hydrology spawn) cannot run inline before RebuildAll. Arming it here defers
        /// it to the drain point in PumpCompleted, which is the moment every cell holds
        /// its final heights. A second arming before the first fires replaces it, so a
        /// burst of regenerates spawns water once, from the last one - not once each.
        /// The callback runs after IsRebuildingAll clears and is fed a synchronous
        /// carve path (ReapplyCarves), which cannot re-enter the async bake, so it can
        /// never re-arm itself into a loop.
        /// </remarks>
        public void RunAfterSettle(params System.Action[] steps)
        {
            // A fresh arming replaces whatever a previous regenerate left waiting, so a
            // burst of regenerates finishes once - from the last one - not once each.
            pendingAfterSettle.Clear();
            if (bakeInputFailure != null) return; // UC climate restore: callers cannot arm success after a synchronous prerequisite failure.
            if (steps == null) return;
            WorldGenerationScheduler scheduler = Owner != null ? Owner.GenerationScheduler : null;
            GenerationRunId run = scheduler != null ? scheduler.CurrentRun : default;
            foreach (System.Action step in steps)
                if (step != null) pendingAfterSettle.Enqueue(() =>
                {
                    // UC-T02-01: stale hydrology/environment finishes cannot change a replacement world revision.
                    if (scheduler != null) scheduler.TryPublish(run, step);
                });
        }

        /// <summary>
        /// Appends one more step to the after-settle queue WITHOUT clearing what is
        /// already waiting. Meant to be called from inside a running after-settle step
        /// so a long job can spread itself over several pumps - it spawns one small
        /// batch, then re-arms its own next batch here. The pump's count check runs
        /// after the step returns, so a step that appends keeps the settle in its
        /// one-per-pump phase and the view repaints between batches (§15: ocean and
        /// lakes one at a time, not all in a single freezing tick). Never clears, so it
        /// cannot drop the reapply/sea-level steps still queued behind it.
        /// </summary>
        public void EnqueueAfterSettle(System.Action step)
        {
            if (step == null || Owner == null) return;
            WorldGenerationScheduler scheduler = Owner.GenerationScheduler;
            GenerationRunId run = scheduler.CurrentRun;
            pendingAfterSettle.Enqueue(() => scheduler.TryPublish(run, step)); // UC-T02-01: continuation retains its revision.
        }

        /// <summary>
        /// Rebuilds only the chunk layout - pool placement and the slice map - without
        /// generating anything. This is what a chunk-dimension change in the inspector
        /// needs when the world has no graph to run.
        /// UC-T02-01: supersedes older world work and abandons stale setup after a yield.
        /// </summary>
        public void RebuildLayout() { RebuildLayout(default); }

        // UC-T02-01: graphless layout setup uses the same stale-resume guard as generated terrain.
        internal async void RebuildLayout(GenerationRunId requestedRun)
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return;
            CancelAll();
            bakeScheduler = o.GenerationScheduler;
            GenerationRunId run = requestedRun.IsAssigned ? requestedRun : bakeScheduler.BeginRun();
            if (!bakeScheduler.IsCurrent(run)) return;
            bakeRun = run;

            // Same reason as RebuildAll: EnsureFlatDataAsync yields, the pump ticks in
            // those gaps, and a layout rebuild queues no chunks at all - so without this
            // a graphless world resized its cells with no sign anything was happening.
            setupDepth++;

            try
            {
                EnsurePool(o);
                centreCell = FocusCell(o);
                ApplyStreamWindow(o);
                await EnsureFlatDataAsync(o, run);
                if (!o.GenerationScheduler.IsCurrent(run)) return;

                // Propagates a Terrain Settings edit made on the world root. No-ops when
                // nothing changed, so cells keep any values set by hand in the native
                // Terrain inspector.
                SyncTerrainSettings();

                // The flat cells are a real surface the user can sculpt, so they have to be
                // seamed like any other or hand-sculpting a graphless world shows cracks.
                StitchGrid();

                RefreshSliceMap();
            }
            finally
            {
                setupDepth = Mathf.Max(0, setupDepth - 1);
            }
        }

        /// <summary>
        /// T-VEGLAW. Queues every live, already-baked cell for a read-only re-scatter -
        /// the inspector vegetation path. Places nothing here: it only flags the work,
        /// which PumpCompleted drains one cell per pump so the editor never freezes. Each
        /// cell re-applies the scatter prototypes from <see cref="UniverseCreatorObject.scatterLibrary"/>
        /// over the terrain EXACTLY as it stands - no worker, no graph re-evaluation, and
        /// no change to heights, splatmaps or hydrology.
        /// </summary>
        /// <returns>
        /// True if at least one cell could be re-scattered. False when nothing has been
        /// baked this session yet (no retained scatter payload to re-apply): the caller
        /// then falls back to a full build, because there is no existing terrain to read.
        /// </returns>
        public bool RescatterAll()
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return false;

            // Supersede any re-scatter already mid-drain: a fresh edit's prototypes are
            // what the world should show, and re-queuing from the current pool state
            // cannot leave a cell half-updated between two edits.
            ClearPendingScatter(); // UC-T06-12: superseded authoring requests retire unpublished outputs too.
            rescatterRun = o.GenerationScheduler.CaptureRun(); // UC-T02-01: vegetation publication shares the world authority.

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];

                // Only cells that are actually on screen and have a bake to re-dress.
                // A parked cell will re-scatter when it next streams in; a never-baked
                // cell has no existing surface for a read-only pass to stand on.
                if (c == null || c.go == null || !c.go.activeSelf) continue;
                if (!c.bakedThisSession || c.retainedScatter == null) continue;

                rescatterQueue.Add(c);
            }

            return rescatterQueue.Count > 0;
        }

        /// <summary>
        /// Re-applies one cell's retained scatter over its existing terrain. The scatter
        /// half of <see cref="ApplyChunk"/> and nothing else: release the old props,
        /// re-run <see cref="ScatterApplier.Apply"/> from the retained payload, re-report
        /// the timing and the live flag. Height, splat, edge weld, wind and hydrology are
        /// all untouched - this is the read-only inspector path.
        /// </summary>
        private void RescatterChunk(UniverseCreatorObject o, Chunk c)
        {
            if (o == null || c == null || c.terrain == null || c.data == null) return;
            if (c.retainedScatter == null) return;

            // Owner id derived once, exactly as ApplyChunk does, so the release and the
            // re-apply below name the same instancing/registry owner.
            int scatterOwner = ScatterOwnerOf(c);
            UCVegetationSystemManager veg = EnsureVegetationManager();

            Transform scatterParent = c.go != null ? c.go.transform : null;
            if (veg != null && veg.parentUnderVegetationSystem) scatterParent = veg.transform;

            double scatterT0 = Time.realtimeSinceStartupAsDouble;
            // UC-T06-12: native success is the acceptance boundary; failure/cancellation leaves prior outputs and edits pinned.
            var candidate = c.pendingGraphScatter;
            if (candidate != null && !AreGraphVegetationRegionsCurrent(new[] { candidate }, rescatterRun))
            { candidate.Dispose(); c.pendingGraphScatter = null; return; }
            try
            {
                using (var replacement = ScatterApplier.PrepareReplacement(c.terrain, c.data, candidate?.Outputs ?? c.retainedScatter, o.scatterLibrary,
                                 scatterParent,
                                 o.enableGPUInstancing ? Instancing() : null,
                                 scatterOwner, veg,
                                 c.scatterObjects))
                {
                    if (candidate != null && !o.GenerationScheduler.IsCurrent(rescatterRun)) throw new System.OperationCanceledException("Vegetation replacement belongs to a retired world revision.");
                    replacement.Commit();
                }
            }
            catch
            {
                candidate?.Dispose(); c.pendingGraphScatter = null;
                throw; // UC-T06-12: surface the real failure; the replacement scope retained prior native resources.
            }
            if (candidate != null)
            {
                c.retainedScatter = candidate.Outputs;
                c.graphScatterMemory?.Dispose(); c.graphScatterMemory = candidate.Memory;
                candidate.Outputs = null; candidate.Memory = null; candidate.Dispose(); c.pendingGraphScatter = null;
            }
            c.scatterGroundDirty = false; // UC-T06-07: the retained payload has reached this committed surface.
            c.scatterParkedStates.Clear(); c.scatterOwnership.Clear(); SetChunkLive(c, c.go != null && c.go.activeSelf); // UC-T06-12: new resources inherit region visibility.
            if (veg != null)
            {
                veg.ReportBuildMilliseconds(
                    (float)((Time.realtimeSinceStartupAsDouble - scatterT0) * 1000.0));
            }

#if UNITY_EDITOR
            if (c.terrain != null) UnityEditor.EditorUtility.SetDirty(c.terrain);
            if (c.data != null) UnityEditor.EditorUtility.SetDirty(c.data);
#endif
        }


        /// <summary>
        /// Restores saved native terrain, drawing, residency and neighbours after reload or Play entry.
        /// Queues generation only for resident cells that genuinely have no usable surface.
        /// </summary>
        /// <returns>Number of missing cells queued; zero when no world is bound or no generation is needed or admitted.</returns>
        /// <remarks>
        /// This exists because the pool is plain C# state and the scene is not. A reload
        /// wipes every Chunk while leaving 25 Terrain objects standing, and three
        /// separate pieces of that state do not come back on their own:
        ///
        ///   drawHeightmap. Dispatch switches it off to hide the stale surface behind
        ///   the wireframe stand-in. It is a serialised Terrain field, so a bake that
        ///   was still in flight when the editor closed saved it OFF - and reopening the
        ///   scene showed a world that had disappeared, with the water still floating
        ///   where the ground used to be. That is the bug this method was written for.
        ///
        ///   activeSelf. Play mode parks cells outside the streaming window. Edit mode
        ///   wants the whole world up so a road or a city can be placed anywhere in it.
        ///
        ///   the neighbour links. SetNeighbors is runtime-only state and is dropped by
        ///   every reload, so the seams reopen until it is called again.
        ///
        /// A surviving heightfield retains its native identity, hand sculpting and river
        /// beds. Missing graph-bound surfaces pass graph validation before being queued;
        /// validation failure leaves them hidden and runtime streaming unarmed. In the Editor,
        /// missing cells of a saved archive restore through the residency pump. Successful
        /// restoration arms streaming without rebaking accepted ground. Main thread only.
        /// </remarks>
        public int RestoreSurfaces()
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return 0;

            EnsurePool(o);

#if UNITY_EDITOR
            LoadSceneTerrainArchive(o);
            bool hasArchive = HasAcceptedTerrainArchive;
#else
            const bool hasArchive = false;
#endif

            // Dispatch dereferences o.graph.nodes with no null check, so a world with no
            // graph must never reach QueueGenerate from here. That is not a workaround:
            // for a graphless world flat IS the correct surface, and it is what the
            // graphless layout path produces too. Such a cell gets a TerrainData so it
            // draws and sculpts, and nothing is queued.
            bool canBake = o.graph != null;
            bool generationChecked = false, generationAllowed = false;
            // UC Scene/Play repair: restoring valid saved ground does not need a bake; missing graph-bound cells still pass the generation gate.
            bool CanGenerateMissingSurface()
            {
                if (!generationChecked) { generationAllowed = o.ValidateGenerationGraph(); generationChecked = true; }
                return generationAllowed;
            }

            // Whole world in edit mode, streaming window in play. Re-asserted before the
            // per-cell loop so a cell parked by the last play session is awake again
            // before anything asks whether it needs a bake.
            centreCell = FocusCell(o);
            ApplyStreamWindow(o);

            int queued = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.go == null || !c.resident) continue; // UC-T09-03: restoration cannot depend on unfinished terrain being visible.

                // A stand-in that outlived the run that spawned it. The holder is
                // DontSave so it usually dies with the reload, but entering play mode
                // with scene reload disabled keeps it, and it draws over the surface.
                HideWireframe(c);
                if (c.wireframeFilter == null) DisableOrphanedWireframe(c);

                if (c.terrain == null) continue;
                if (c.data == null) c.data = c.terrain.terrainData;
                // UC repair 37: the accepted revision owns missing ground. Archive errors
                // remain visible without replacing the saved terrain with a graph run.
                if (hasArchive && c.data == null) continue;

                // The one call that turns the surface back on. Cheap and idempotent -
                // it only writes invariants, never a value the user tunes.
                TerrainBuilder.EnsureRenderable(c.terrain, o);
                RevealAcceptedChunk(o, c); // UC-T09-03: stationary graphless setup becomes visible when its native surface exists.

                if (c.data == null)
                {
                    if (canBake)
                    {
                        if (CanGenerateMissingSurface()) { QueueGenerate(o, c); queued++; }
                        continue;
                    }
                    RestoreFlatCell(o, c);
                    continue;
                }

                c.resolution = c.data.heightmapResolution;

                // Read the surface back if the managed baseline is gone. This is both the
                // sculpt-diff baseline and the answer to "does this cell have terrain",
                // and getting it from the live heightfield is the only source that
                // survived the reload.
                if (c.appliedHeights == null && c.resolution > 0)
                    c.appliedHeights = c.data.GetHeights(0, 0, c.resolution, c.resolution);

                if (canBake && !hasArchive && IsEmptySurface(c.appliedHeights))
                {
                    // No heights anywhere in the cell. Either it was never baked or its
                    // TerrainData did not survive, and in both cases a flat placeholder
                    // is not something to preserve.
                    if (CanGenerateMissingSurface()) { QueueGenerate(o, c); queued++; }
                    continue;
                }

                // A real surface, so it counts as landed. Without this the cell stays
                // flagged as an outstanding job and the idle gate never closes.
                c.applied = true;
                c.workerDone = false;
#if UNITY_EDITOR
                if (hasArchive && sceneTerrainArchive != null) c.restoredAcceptedData = c.data;
#endif

                ApplyDensity(o, c);
            }

            // After the window, so every cell that should be up is up: SetNeighbors is
            // rejected for a disabled terrain and would drop that edge silently.
            StitchGrid();

            if (queued > 0) settleStitchPending = true;

            built = !generationChecked || generationAllowed; // UC Scene/Play repair: restored runtime worlds stream without rebaking; invalid missing output cannot bypass its gate.

            return queued;
        }

        // Gives one cell a flat TerrainData, synchronously, for the graphless case in
        // RestoreSurfaces. EnsureFlatDataAsync does the same job for the whole pool but
        // is async and yields, and a restore has to leave the world correct by the time
        // it returns - the caller reports on its result and the pump gate is evaluated
        // immediately afterwards.
        private void RestoreFlatCell(UniverseCreatorObject o, Chunk c)
        {
            if (c.terrain == null) return;

            int res = o.GetChunkResolution();
            Vector3 size = new Vector3(o.GetChunkSize(), o.maxHeightMeters, o.GetChunkSize());

            c.resolution = res;
            EnsureOwnedFlatTerrain(o, c, res, size); // UC-T02-06: track initial generated native data as well as staged replacements.
            c.terrain.terrainData = c.data;

            TerrainCollider col = c.go.GetComponent<TerrainCollider>();
            if (col != null) col.terrainData = c.data;

            TerrainBuilder.ApplyLayers(c.data, o);
            TerrainBuilder.EnsureVisibleLayer(c.data);
            TerrainBuilder.EnsureRenderable(c.terrain, o);

            // Baseline for the sculpt diff, so hand-sculpting a graphless world still
            // survives a reload - CaptureManualEdits skips any cell where this is null.
            SetFlatHeightsMemory(o, c, res); // UC-T02-06: admit placeholder arrays before allocating them.
            RevealAcceptedChunk(o, c); // UC-T09-03: intentional flat terrain has no worker publication callback.
            c.applied = true;
            c.workerDone = false;

            // Flat, and not a bake: it must not be offered to a neighbour as a weld
            // source, or a real edge gets welded down to placeholder height.
            if (c.edges != null) c.edges.ready = false;
        }

        // True when every sample is zero, i.e. the cell is holding a flat placeholder
        // rather than a generated surface.
        //
        // Sampled on a stride rather than exhaustively. This runs on every cell of every
        // world on every scene load, and 25 cells at 257 is 1.6 million samples to
        // establish something a coarse grid answers just as well: any real heightfield
        // has non-zero samples spread all through it, and a graph that legitimately
        // produced dead-flat zero across a whole cell is indistinguishable from an empty
        // one anyway - re-baking it costs one background pass and produces the same
        // surface.
        private static bool IsEmptySurface(float[,] heights)
        {
            if (heights == null) return true;

            int resZ = heights.GetLength(0);
            int resX = heights.GetLength(1);
            if (resZ < 1 || resX < 1) return true;

            int strideZ = Mathf.Max(1, resZ / 16);
            int strideX = Mathf.Max(1, resX / 16);

            for (int z = 0; z < resZ; z += strideZ)
                for (int x = 0; x < resX; x += strideX)
                    if (heights[z, x] > 0.0001f) return false;

            return true;
        }

        // Switches off a stand-in whose Chunk no longer holds a reference to it. The
        // holder is found by name because that reference is exactly what the reload
        // destroyed; it is not destroyed here because this can run during a scene load,
        // where Destroy on a child is not always legal.
        private void DisableOrphanedWireframe(Chunk c)
        {
            if (c.go == null) return;

            Transform t = c.go.transform.Find("WireframePreview");
            if (t == null) return;

            MeshRenderer r = t.GetComponent<MeshRenderer>();
            if (r != null) r.enabled = false;
        }

        /// <summary>
        /// Gives every pooled cell a TerrainData if it has none, leaving the heights at
        /// zero. A Terrain component with a null terrainData draws nothing and offers no
        /// sculpting tools, so a world with no graph would look like the system had
        /// failed rather than like an empty world waiting for one - C-03. Cells that
        /// already carry generated data are left untouched.
        /// </summary>
        private async Task EnsureFlatDataAsync(UniverseCreatorObject o, GenerationRunId run)
        {
            Vector3 size = new Vector3(o.GetChunkSize(), o.maxHeightMeters, o.GetChunkSize());
            int res = o.GetChunkResolution();

            // Live cells only. A shrink parks surplus cells inactive rather than
            // destroying them, and allocating a heightmap for a disabled object is
            // wasted memory.
            int live = Mathf.Min(pool.Count, o.TerrainCells.Count);

            for (int i = 0; i < live; i++)
            {
                if (!o.GenerationScheduler.IsCurrent(run)) return; // UC-T02-01: check after each setup yield, before native writes.
                Chunk c = pool[i];
                if (c.terrain == null) continue;

                // An adopted cell carries whatever resolution it was baked at, which is
                // not necessarily what this world allocates now - the grid may have grown
                // past the whole-world clamp, or preview quality may have moved since.
                // One odd cell is enough to make SetNeighbors reject its whole
                // neighbourhood, so a stale heightfield is dropped and re-baked rather
                // than kept. Its sculpt survives: CaptureManualEdits has already lifted
                // the deltas into the override layer, and ApplyChunk folds them back in.
                if (c.data != null)
                {
                    if (c.data.heightmapResolution != res)
                    {
                        ReleaseAcceptedMemory(c); // UC-T02-06: the old native/managed surface is being discarded by this layout change.
                        c.data = null;
                        c.appliedHeights = null;
                        c.applied = false;

                        // The snapshot describes a heightfield at the old resolution.
                        // Kept, it would be cloned into an array of the wrong size on
                        // the next re-fit and every index in the carve would be wrong.
                        c.graphHeights = null;

                        // Its stored boundary belongs to a heightfield that no longer
                        // exists. Leaving it readable would let a neighbour weld to a
                        // resolution the cell has already dropped.
                        if (c.edges != null) c.edges.ready = false;
                    }
                    else
                    {
                        // If the physical chunk size changed (e.g. world size changed), update it immediately.
                        // Otherwise, the chunk maintains its old size while sitting at its new offset,
                        // creating a massive visible gap ("trench") until background generation finishes.
                        if (c.data.size != size) c.data.size = size;
                    }
                }

                if (c.data == null)
                {
                    c.resolution = res;
                    EnsureOwnedFlatTerrain(o, c, res, size); // UC-T02-06: owned placeholders retire on replacement/teardown.
                    c.terrain.terrainData = c.data;

                    TerrainCollider col = c.go.GetComponent<TerrainCollider>();
                    if (col != null) col.terrainData = c.data;

                    // Layers first: an unlayered terrain renders untextured, which reads
                    // as broken rather than as empty.
                    TerrainBuilder.ApplyLayers(c.data, o);

                    // Record the flat surface as the baseline so sculpting a graphless
                    // world is still captured: CaptureManualEdits diffs against
                    // appliedHeights and skips any cell where it is null. Without this,
                    // connecting a graph after a hand sculpt would erase it - C-04.
                    SetFlatHeightsMemory(o, c, res); // UC-T02-06: placeholders contribute to the world payload budget.
                    c.applied = true;

                    // Flat, and not a bake. It must not be offered to a neighbour as a
                    // weld source: welding a real edge against a flat placeholder is
                    // exactly what carved a groove along every boundary before.
                    if (c.edges != null) c.edges.ready = false;

                    // A brand-new cell has Unity's constructor defaults, so the world's
                    // Terrain Settings are pushed once here. From now on only
                    // SyncTerrainSettings touches them, which is what lets a hand edit
                    // in the native inspector stick.
                    TerrainBuilder.ConfigureTerrain(c.terrain, o);
                }

                // Re-asserted on every layout pass, cells with existing data included.
                // Both calls only touch render state and neither can disturb generated
                // heights or splatmaps - EnsureVisibleLayer is a no-op once layers
                // exist, EnsureRenderable only decides whether the chunk draws at all.
                // Guarding them behind "data == null" meant a material or layer fix
                // could never reach an already-generated scene without a full
                // regeneration, which is how an invisible surface stayed invisible.
                //
                // The tunable Terrain Settings are deliberately NOT pushed here; that
                // is SyncTerrainSettings, which fires only when the world values change
                // so a hand edit in the native inspector survives.
                TerrainBuilder.EnsureVisibleLayer(c.data);
                TerrainBuilder.EnsureRenderable(c.terrain, o);
                RevealAcceptedChunk(o, c); // UC Scene/Play repair: apply readiness last so render setup cannot reveal unfinished terrain/dependents.

                if (c.terrain != null && o.ShouldRenderWholeWorld())
                {
                    // Explicitly render every chunk at full fidelity in edit mode:
                    // ApplyDensity resolves the whole-world preview at zero distance, so the
                    // acuity budget collapses to its finest uniform value for every cell.
                    ApplyDensity(o, c);
                }

                if (i > 0 && i % 4 == 0) await Task.Yield();
            }
        }

        /// <summary>
        /// Whether this cell currently carries a surface worth welding.
        /// </summary>
        /// <remarks>
        /// Deliberately NOT <c>Chunk.applied</c>. That flag means "no bake is in flight
        /// for this cell", which Dispatch clears on every cell RebuildAll queues - so
        /// gating the weld on it made the pre-bake stitch a no-op across the whole grid,
        /// and left SetNeighbors handing out nulls for every neighbour still baking.
        ///
        /// A cell that has an active Terrain and a heightfield has a surface the user can
        /// see, whether or not a newer version of it is on the way, and welding it is
        /// never worse than leaving the seam open: the bake that lands next overwrites
        /// the row, and the drain-time stitch in PumpCompleted welds it again for good.
        /// </remarks>
        private static bool HasSurface(Chunk c)
        {
            return c != null
                && c.terrain != null
                && c.terrain.terrainData != null
                && c.go != null
                && c.go.activeSelf;
        }

        /// <summary>
        /// Links every live cell to its four neighbours so Unity stitches the edges into
        /// one continuous surface. This is what makes the virtual slicing invisible in
        /// game: without it each cell computes its own edge normals and LOD skirt in
        /// isolation, so the seams show as lit cracks and the LOD transition pops at
        /// every boundary. Unity only recomputes that after SetNeighbors, and it must be
        /// re-run whenever a cell's TerrainData or resolution changes - which for a
        /// streaming LOD cell is every reclassification.
        /// </summary>
        public void StitchGrid()
        {
            if (Owner == null) return;

            // ----------------------------------------------------------------
            // PASS 1 — SEAM WELD BY DETERMINISTIC OWNERSHIP
            //
            // Height agreement is normally already exact: every creator samples
            // absolute world position, so a cell's east column and its neighbour's
            // west column are the same world coordinates. This pass exists for the
            // cases where that is not enough - a non-local modifier reaching past
            // the ghost margin, a hand sculpt, a cell adopted from the scene.
            //
            // It does NOT average. One cell owns each seam, chosen by coordinate,
            // and the other copies. Copy is idempotent and order-independent, so
            // running this every pump converges instead of drifting - and a cell
            // that has not baked yet contributes nothing at all, because welding
            // against a flat placeholder is what carved the trenches before.
            // ----------------------------------------------------------------

            foreach (var kvp in byCell) WeldAcceptedChunk(kvp.Value);

            // ----------------------------------------------------------------
            // PASS 2 — Unity SetNeighbors + SyncHeightmap + Flush
            // Must happen AFTER all height data is final so Unity bakes the
            // correct LOD skirts, edge normals, and physics heightfields.
            // ----------------------------------------------------------------

            foreach (var kvp in byCell)
            {
                Coord c = kvp.Key;
                Chunk chunk = kvp.Value;

                if (chunk == null || chunk.terrain == null || chunk.terrain.terrainData == null
                    || chunk.go == null || !chunk.go.activeSelf)
                    continue;

                int res = chunk.terrain.terrainData.heightmapResolution;

                Terrain left   = ResolveStitchNeighbour(c, new Coord(c.x - 1, c.z), res);
                Terrain right  = ResolveStitchNeighbour(c, new Coord(c.x + 1, c.z), res);
                Terrain top    = ResolveStitchNeighbour(c, new Coord(c.x, c.z + 1), res);
                Terrain bottom = ResolveStitchNeighbour(c, new Coord(c.x, c.z - 1), res);

                chunk.terrain.SetNeighbors(left, top, right, bottom);
#if UNITY_EDITOR
                if (IsProtectedArchiveCell(c)) continue; // UC-T09-04: linking must not resnap protected placements.
#endif
                TerrainBuilder.SyncHeightmap(chunk.terrain.terrainData, IsGrowthBorder(c), Owner);
                chunk.terrain.Flush();
                RefreshAcceptedGround(chunk); // UC-T03-10: final seam changes must update versioned ground and optional normals.
            }
        }

        private bool WeldAcceptedChunk(Chunk chunk, bool includeHidden = false)
        {
            if ((includeHidden ? !HasAttachedTerrain(chunk) : !HasSurface(chunk)) ||
                chunk.appliedHeights == null || !WeldChunkEdges(chunk)) return false;
            // The welded field is also the neighbour witness and the manual-edit baseline.
            UploadAcceptedHeights(chunk); // UC-T02-04: bound native rectangles during seam reconciliation too.
            SeamWelder.Capture(chunk.appliedHeights, chunk.edges);
#if UNITY_EDITOR
            MarkArchiveSurfaceChanged(chunk); // The post-carve weld can also change a neighbouring saved cell.
#endif
            return true;
        }

        /// <summary>
        /// Local stitch (Step 41). Re-runs Unity's SetNeighbors / SyncHeightmap / Flush
        /// for a single cell that just landed and its four cardinal neighbours, and
        /// nothing else.
        /// </summary>
        /// <remarks>
        /// This is the streaming-time replacement for calling the full <see cref="StitchGrid"/>
        /// after every apply. That full sweep welded and re-flushed EVERY cell in the world
        /// on each chunk - O(n) per apply, O(n^2) over a build - which is why a 900-cell
        /// world spent hours in the finishing pass while a 25-cell world felt instant (625
        /// stitch-ops versus ~810,000). The heights were already welded by ApplyChunk
        /// (WeldChunkEdges + ReweldNeighbours); all that was ever needed here was to tell
        /// Unity to recompute the shared edge for the handful of cells that actually moved.
        ///
        /// A resolution change is covered because SetNeighbors is re-run on BOTH the landed
        /// cell and each of its neighbours, so the recompute happens from both sides of the
        /// seam. A corner neighbour shares only a single sample, already resolved by the
        /// weld, so it does not need its LOD skirt recomputed and is not visited.
        ///
        /// The authoritative full <see cref="StitchGrid"/> still runs once at
        /// SettlePhaseStitch when the queue drains, so nothing is ever left unwelded - this
        /// only removes the redundant per-apply sweep over cells that did not move.
        /// </remarks>
        private void StitchAround(Chunk landed)
        {
            if (landed == null) return;

            Coord cell = landed.cell;
            StitchOne(cell);
            StitchOne(new Coord(cell.x - 1, cell.z));
            StitchOne(new Coord(cell.x + 1, cell.z));
            StitchOne(new Coord(cell.x, cell.z - 1));
            StitchOne(new Coord(cell.x, cell.z + 1));
        }

        /// <summary>
        /// The pass-2 body of <see cref="StitchGrid"/> for one cell: link it to its four
        /// neighbours and flush. Uses the same <see cref="ResolveStitchNeighbour"/> helper
        /// the full stitch uses, so a scoped stitch is byte-for-byte the behaviour the full
        /// one would have produced for this cell.
        /// </summary>
        private void StitchOne(Coord cell)
        {
            if (!LinkChunkNeighbours(cell)) return;
#if UNITY_EDITOR
            if (IsProtectedArchiveCell(cell)) return; // SyncHeightmap can resnap authored trees.
#endif
            Chunk chunk = byCell[cell];
            TerrainBuilder.SyncHeightmap(chunk.terrain.terrainData, IsGrowthBorder(cell), Owner);
            chunk.terrain.Flush();
            RefreshAcceptedGround(chunk); // UC-T03-10: local streaming seam changes use the same accepted ground owner.
        }

        private bool LinkChunkNeighbours(Coord cell)
        {
            if (!byCell.TryGetValue(cell, out Chunk chunk)) return false;
            if (chunk == null || chunk.terrain == null || chunk.terrain.terrainData == null
                || chunk.go == null || !chunk.go.activeSelf)
                return false;

            int res = chunk.terrain.terrainData.heightmapResolution;

            Terrain left   = ResolveStitchNeighbour(cell, new Coord(cell.x - 1, cell.z), res);
            Terrain right  = ResolveStitchNeighbour(cell, new Coord(cell.x + 1, cell.z), res);
            Terrain top    = ResolveStitchNeighbour(cell, new Coord(cell.x, cell.z + 1), res);
            Terrain bottom = ResolveStitchNeighbour(cell, new Coord(cell.x, cell.z - 1), res);

            chunk.terrain.SetNeighbors(left, top, right, bottom);
            return true;
        }

        /// <summary>
        /// Resolves one neighbour for the SetNeighbors weld. Returns the neighbour terrain
        /// only when it holds a real bake at the SAME heightmap resolution; an absent,
        /// inactive, still-generating or placeholder cell simply yields null and is not
        /// welded against. A different resolution is a normal transitional state - after a
        /// chunk-resolution change the already-landed cells keep their previous tier until
        /// their rebake replaces them, and a cell can land ahead of its neighbour - so the
        /// edge is skipped quietly. The settle stitch re-links it once both cells share a
        /// resolution. Unity itself refuses the link for mixed resolutions.
        /// </summary>
        private Terrain ResolveStitchNeighbour(Coord owner, Coord neighbour, int resolution)
        {
            if (!byCell.TryGetValue(neighbour, out Chunk nc) || !HasSurface(nc)) return null;

            int nres = nc.terrain.terrainData.heightmapResolution;
            return nres == resolution ? nc.terrain : null;
        }

        /// <summary>
        /// Finds a matching edge witness from a native bake or a durably saved cell.
        /// The witness remains available after its heightmap and collision retire.
        /// </summary>
        private EdgeSet WeldSource(Coord cell, int dx, int dz, int res)
        {
            var neighbourCell = new Coord(cell.x + dx, cell.z + dz);
#if UNITY_EDITOR
            EdgeSet fixedEdges = ProtectedArchiveEdges(neighbourCell, res);
            if (fixedEdges != null) return fixedEdges;
#endif
            if (!byCell.TryGetValue(neighbourCell, out Chunk neighbour)) return null;
#if UNITY_EDITOR
            if (!UsesCurrentArchiveSeam(neighbour)) return null;
#endif
            EdgeSet edges = HasSurface(neighbour) ? neighbour.edges :
                neighbour.dormantTerrain != null ? neighbour.dormantTerrain.RebuildEdges : null;
#if UNITY_EDITOR
            if (archiveCapture != null && archiveCapture.Run.Equals(neighbour.publicationRun) &&
                archiveCapture.Cells.TryGetValue(neighbourCell, out var saved))
                edges = HasAttachedTerrain(neighbour) ? neighbour.edges : saved.State.RebuildEdges;
#endif
            return edges != null && edges.Matches(res) ? edges : null;
        }

        /// <summary>
        /// Snaps one cell's four boundaries onto the values its neighbours already hold,
        /// wherever the neighbour owns that seam. Operates on the staged heightfield, so
        /// it must run before the upload.
        ///
        /// Ownership is a pure function of coordinate - lower X owns a vertical seam,
        /// lower Z owns a horizontal one, and the lowest cell of a 2x2 block owns the
        /// corner sample. Both sides therefore reach the same verdict without talking to
        /// each other, which is what makes the result independent of which cell finished
        /// baking first.
        ///
        /// Returns true when a correction is needed.
        /// </summary>
        private bool WeldChunkEdges(Chunk c, bool staged = false)
        {
            if (c == null) return false;
#if UNITY_EDITOR
            if (IsProtectedArchiveCell(c.cell)) return false;
#endif

            // UC-T02-04: streaming/settle must never read an unpublished replacement merely because its tile exists.
            float[,] h = (staged && c.tile != null && c.tile.outputs != null && c.tile.outputs.heightmap != null)
                ? c.tile.outputs.heightmap
                : c.appliedHeights;
            if (h == null) return false;

            int res = h.GetLength(0);
            if (h.GetLength(1) != res) return false;

            return ResolveSeamInputs(c.cell, res).Apply(h);
        }

        // UC repair 37: resolve ownership on the main thread. Applying these inputs
        // needs only height values, so it can also operate on detached archive grids.
        private SeamInputs ResolveSeamInputs(Coord cell, int res)
        {
            EdgeSet west = WeldSource(cell, -1, 0, res);
            EdgeSet south = WeldSource(cell, 0, -1, res);
#if UNITY_EDITOR
            if (archiveCapture != null && archiveCapture.SettledBytes == 0 && archiveCapture.ProtectedCells.Count != 0)
            {
                EdgeSet east = ProtectedArchiveEdges(cell + new Coord(1, 0), res);
                EdgeSet north = ProtectedArchiveEdges(cell + new Coord(0, 1), res);
                return new SeamInputs(west?.east, south?.north,
                    ResolveGrowthCorner(cell, -1, -1, res) ?? ResolveCorner(cell, -1, -1, res),
                    ResolveGrowthCorner(cell, +1, -1, res) ?? ResolveCorner(cell, +1, -1, res),
                    ResolveGrowthCorner(cell, -1, +1, res) ?? ResolveCorner(cell, -1, +1, res),
                    east?.west, north?.south, ResolveGrowthCorner(cell, +1, +1, res),
                    pinEdges: true);
            }
#endif
            return new SeamInputs(west?.east, south?.north,
                ResolveCorner(cell, -1, -1, res), ResolveCorner(cell, +1, -1, res), ResolveCorner(cell, -1, +1, res));
        }

#if UNITY_EDITOR
        // Any preserved tile that meets the corner supplies its fixed sample,
        // including a diagonally adjacent tile with no shared edge.
        private float? ResolveGrowthCorner(Coord cell, int dx, int dz, int res)
        {
            EdgeSet horizontal = ProtectedArchiveEdges(cell + new Coord(dx, 0), res);
            if (horizontal != null) return CornerOf(horizontal, -dx, dz, res);
            EdgeSet vertical = ProtectedArchiveEdges(cell + new Coord(0, dz), res);
            if (vertical != null) return CornerOf(vertical, dx, -dz, res);
            EdgeSet diagonal = ProtectedArchiveEdges(cell + new Coord(dx, dz), res);
            return diagonal == null ? (float?)null : CornerOf(diagonal, -dx, -dz, res);
        }

        // UC repair 37: settle saved terrain without restoring a native TerrainData.
        // Live neighbours reuse their edge arrays, so the worker owns a reserved copy.
        internal async Task<bool> WeldArchivedCellAsync(Coord cell, UCTerrainDormantState state,
            UCTerrainRebuildArchive archive, ProductMemoryBudget budget)
        {
            if (IsProtectedArchiveCell(cell)) return false;
            EdgeSet edges = state.RebuildEdges;
            if (edges == null || !edges.Matches(edges.resolution))
                throw new System.InvalidOperationException("The saved terrain cell has no valid seam samples.");
            SeamInputs inputs = ResolveSeamInputs(cell, edges.resolution);
            if (!inputs.NeedsCorrection(edges)) return false;
            using var seamMemory = budget.Reserve(inputs.CopyBytes(edges.resolution));
            inputs = inputs.CopyEdges();
            var world = Owner;
            var capture = archiveCapture;
            bool changed = await archive.RewriteCellAsync(cell.x, cell.z, state, budget,
                grids => inputs.Apply(grids.Applied, grids.Heights));
            if (!changed || !byCell.TryGetValue(cell, out var chunk) || HasAttachedTerrain(chunk) || chunk.publicationOwner == null)
                return changed;

            // Archive lake settlement reads the file already. Keep the retired cell's
            // immediate height and river-bank queries on the same corrected seam.
            var sample = await archive.ReadHeightCellAsync(cell.x, cell.z, state, budget, pristine: false);
            using (sample.Memory)
            {
                if (this == null || world == null || capture == null || capture != archiveCapture ||
                    !world.GenerationScheduler.IsCurrent(capture.Run))
                    throw new System.OperationCanceledException("The archived seam revision was superseded.");
                if (!RiverChannelRegistry.UpdateArchiveGround(world, capture.Run, chunk.publicationOwner, sample.Heights))
                    throw new System.InvalidOperationException("The welded terrain no longer owns its archived ground queries.");
            }
            return true;
        }
#endif

        /// <summary>
        /// Resolves the authoritative value for one corner of this cell.
        ///
        /// The corner shared by a 2x2 block belongs to the block's lowest cell. This
        /// uses that owner's north-east height before consulting fallback neighbours.
        /// </summary>
        private float? ResolveCorner(Coord cell, int dx, int dz, int res)
        {
            // Lowest cell of the block this corner belongs to.
            int ownerX = dx < 0 ? -1 : 0;
            int ownerZ = dz < 0 ? -1 : 0;
            if (SeamWelder.OwnsCorner(cell.x, cell.z, cell.x + ownerX, cell.z + ownerZ)) return null;

            // UC repair 37: west owns the north-west corner and south owns the
            // south-east corner. A diagonal witness may still carry an older bake.
            EdgeSet owner = WeldSource(cell, ownerX, ownerZ, res);
            if (owner != null) return CornerOf(owner, +1, +1, res);

            if (ownerX == 0 || ownerZ == 0)
            {
                EdgeSet diag = WeldSource(cell, dx, dz, res);
                return diag == null ? (float?)null : CornerOf(diag, -dx, -dz, res);
            }

            EdgeSet horiz = WeldSource(cell, dx, 0, res);
            if (horiz != null) return CornerOf(horiz, -dx, dz, res);

            EdgeSet vert = WeldSource(cell, 0, dz, res);
            if (vert != null) return CornerOf(vert, dx, -dz, res);

            return null;
        }

        internal readonly struct SeamInputs
        {
            private readonly float[] west, south, east, north;
            private readonly float? southWest, southEast, northWest, northEast;
            private readonly bool pinEdges;

            internal SeamInputs(float[] west, float[] south, float? southWest, float? southEast, float? northWest,
                float[] east = null, float[] north = null, float? northEast = null, bool pinEdges = false)
            {
                this.west = west; this.south = south;
                this.southWest = southWest; this.southEast = southEast; this.northWest = northWest;
                this.east = east; this.north = north; this.northEast = northEast;
                this.pinEdges = pinEdges;
            }

#if UNITY_EDITOR
            internal long CopyBytes(int resolution) => 256L + (pinEdges ? 4L : 2L) * resolution * sizeof(float);

            internal SeamInputs CopyEdges() => new SeamInputs((float[])west?.Clone(), (float[])south?.Clone(),
                southWest, southEast, northWest, (float[])east?.Clone(), (float[])north?.Clone(), northEast, pinEdges);

            internal bool NeedsCorrection(EdgeSet edges)
            {
                int last = edges.resolution - 1;
                return Differs(west, edges.west, pinEdges && southWest.HasValue, pinEdges && northWest.HasValue) ||
                    Differs(south, edges.south, pinEdges && southWest.HasValue, pinEdges && southEast.HasValue) ||
                    Differs(east, edges.east, pinEdges && southEast.HasValue, pinEdges && northEast.HasValue) ||
                    Differs(north, edges.north, pinEdges && northWest.HasValue, pinEdges && northEast.HasValue) ||
                    CornerDiffers(southWest, edges.south[0]) || CornerDiffers(southEast, edges.south[last]) ||
                    CornerDiffers(northWest, edges.west[last]) || CornerDiffers(northEast, edges.north[last]);
            }

            private static bool Differs(float[] source, float[] current, bool skipFirst, bool skipLast)
            {
                if (source == null) return false;
                int end = source.Length - (skipLast ? 1 : 0);
                for (int i = skipFirst ? 1 : 0; i < end; i++)
                    if (source[i] != current[i]) return true;
                return false;
            }
#endif

            private static bool CornerDiffers(float? source, float current) => source.HasValue && source.Value != current;

            internal bool Apply(float[,] heights, float[] nativeHeights = null)
            {
                int last = heights.GetLength(0) - 1;
                // UC repair 37: matching seams need no native height upload or archive rewrite.
                // A fixed corner can override either provisional edge endpoint.
                // Compare the actual final values so a settled boundary is not feathered twice.
                if (!EdgeDiffers(heights, west, true, 0, pinEdges && southWest.HasValue, pinEdges && northWest.HasValue) &&
                    !EdgeDiffers(heights, south, false, 0, pinEdges && southWest.HasValue, pinEdges && southEast.HasValue) &&
                    !EdgeDiffers(heights, east, true, last, pinEdges && southEast.HasValue, pinEdges && northEast.HasValue) &&
                    !EdgeDiffers(heights, north, false, last, pinEdges && northWest.HasValue, pinEdges && northEast.HasValue) &&
                    !CornerDiffers(southWest, heights[0, 0]) && !CornerDiffers(southEast, heights[0, last]) &&
                    !CornerDiffers(northWest, heights[last, 0]) && !CornerDiffers(northEast, heights[last, last])) return false;

                SeamWelder.ApplyWest(heights, west, SeamWelder.DefaultFeather, nativeHeights);
                SeamWelder.ApplySouth(heights, south, SeamWelder.DefaultFeather, nativeHeights);
                if (pinEdges)
                {
                    SeamWelder.ApplyEast(heights, east, SeamWelder.DefaultFeather, nativeHeights);
                    SeamWelder.ApplyNorth(heights, north, SeamWelder.DefaultFeather, nativeHeights);
                    // Perpendicular feathering can move an earlier edge. Snap all
                    // supplied edges back before applying the shared corner owners.
                    SeamWelder.ApplyWest(heights, west, 0, nativeHeights);
                    SeamWelder.ApplySouth(heights, south, 0, nativeHeights);
                    SeamWelder.ApplyEast(heights, east, 0, nativeHeights);
                    SeamWelder.ApplyNorth(heights, north, 0, nativeHeights);
                }
                // Edge blending includes the endpoints. The corner owner has the final say.
                if (southWest.HasValue) SeamWelder.ApplyCorner(heights, 0, 0, southWest.Value, nativeHeights);
                if (southEast.HasValue) SeamWelder.ApplyCorner(heights, last, 0, southEast.Value, nativeHeights);
                if (northWest.HasValue) SeamWelder.ApplyCorner(heights, 0, last, northWest.Value, nativeHeights);
                if (northEast.HasValue) SeamWelder.ApplyCorner(heights, last, last, northEast.Value, nativeHeights);
                return true;
            }
        }

        private static bool EdgeDiffers(float[,] heights, float[] edge, bool column, int side = 0,
            bool skipFirst = false, bool skipLast = false)
        {
            if (edge == null || !UCTerrainDormantState.IsHeightGrid(heights, edge.Length)) return false;
            int end = edge.Length - (skipLast ? 1 : 0);
            for (int i = skipFirst ? 1 : 0; i < end; i++)
                if (edge[i] != (column ? heights[i, side] : heights[side, i])) return true;
            return false;
        }

        /// <summary>
        /// Reads one corner sample out of a neighbour's stored edges. sx/sz select which
        /// corner of that neighbour: negative means its west/south end, positive its
        /// east/north end.
        /// </summary>
        private static float CornerOf(EdgeSet e, int sx, int sz, int res)
        {
            float[] column = sx < 0 ? e.west : e.east;
            return column[sz < 0 ? 0 : res - 1];
        }

        /// <summary>
        /// After this cell lands, pushes the seams it owns into neighbours that are
        /// already on screen.
        ///
        /// Without this, a cell arriving late would weld itself correctly but leave the
        /// earlier neighbour holding the edge it computed before this one existed. With
        /// it, the seam ends up at the owner's value no matter which side landed first -
        /// which is the whole guarantee the user is asking for.
        /// </summary>
        private void ReweldNeighbours(Chunk c)
        {
            if (c == null || c.edges == null || !c.edges.ready) return;

            int res = c.edges.resolution;
            int feather = SeamWelder.DefaultFeather;
            Coord cell = c.cell;
#if UNITY_EDITOR
            if (archiveCapture != null && archiveCapture.SettledBytes == 0 && archiveCapture.ProtectedCells.Count != 0)
            {
                // Re-resolve all edges together so a progressive weld does not
                // override an intersecting protected boundary.
                if (byCell.TryGetValue(cell + new Coord(1, 0), out Chunk nextEast) && UsesCurrentArchiveSeam(nextEast))
                    WeldAcceptedChunk(nextEast);
                if (byCell.TryGetValue(cell + new Coord(0, 1), out Chunk nextNorth) && UsesCurrentArchiveSeam(nextNorth))
                    WeldAcceptedChunk(nextNorth);
                return;
            }
#endif

            // This cell owns the seam with the cell to its east and the one to its north.
            if (byCell.TryGetValue(new Coord(cell.x + 1, cell.z), out Chunk east) &&
#if UNITY_EDITOR
                UsesCurrentArchiveSeam(east) &&
#endif
                HasSurface(east) && east.edges != null && east.edges.Matches(res) && east.appliedHeights != null
                && EdgeDiffers(east.appliedHeights, c.edges.east, true))
            {
                SeamWelder.ApplyWest(east.appliedHeights, c.edges.east, feather);
                UploadAcceptedHeights(east); // UC-T02-04: use the initial commit's native payload bound.
                SeamWelder.Capture(east.appliedHeights, east.edges);
#if UNITY_EDITOR
                MarkArchiveSurfaceChanged(east);
#endif
            }

            if (byCell.TryGetValue(new Coord(cell.x, cell.z + 1), out Chunk north) &&
#if UNITY_EDITOR
                UsesCurrentArchiveSeam(north) &&
#endif
                HasSurface(north) && north.edges != null && north.edges.Matches(res) && north.appliedHeights != null
                && EdgeDiffers(north.appliedHeights, c.edges.north, false))
            {
                SeamWelder.ApplySouth(north.appliedHeights, c.edges.north, feather);
                UploadAcceptedHeights(north); // UC-T02-04: use the initial commit's native payload bound.
                SeamWelder.Capture(north.appliedHeights, north.edges);
#if UNITY_EDITOR
                MarkArchiveSurfaceChanged(north);
#endif
            }
        }


        // Allocates (or resizes) the pool so there is exactly one Chunk per world cell,
        // positioned at its world-space corner. Pool objects are never destroyed here;
        // a shrink parks the surplus inactive so a later grow can reuse them.
        private void EnsurePool(UniverseCreatorObject o)
        {
            TerrainGridLayout layout = o.GetTerrainGrid();
            int needed = layout.Cells.Count;

            byCell.Clear();

            // Grow. Cells are parented under the world's Terrain child, not under this
            // manager - C-03. The manager is the controller; the native Terrains are
            // terrain, and the hierarchy should say so. This manager's only own child
            // is the slice map.
            Transform host = TerrainRoot();

            // Reclaim the cells already in the scene before growing any new ones.
            if (pool.Count == 0) AdoptExistingCells(host);

            // Put every adopted cell back on the index it was named for, before the
            // grow loop below starts handing out positions by index.
            RebindAdoptedOrder(layout, needed, host);

            while (pool.Count < needed)
                pool.Add(CreatePoolChunk(host));

            // Existing pool objects predating C-03 sit under the manager; move them
            // once so an already-authored scene lands in the same shape as a new one.
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].go != null && pool[i].go.transform.parent != host)
                    pool[i].go.transform.SetParent(host, true);

            // UC-T08-15: preserved surplus terrain cannot remain a resident generation target.
            for (int i = needed; i < pool.Count; i++)
            {
                pool[i].resident = false;
                SetChunkLive(pool[i], false);
            }

            for (int i = 0; i < needed; i++)
            {
                Chunk c = pool[i];
                Coord cell = layout.CellAtIndex(i);

                // Rebinding keeps saved products on their cell ID. A recycled holder
                // must drop any remaining products from its previous coordinates.
                if (c.cell != cell)
                {
                    c.restoredAcceptedData = null; // UC Scene/Play repair: saved ground acceptance belongs to its original cell.
                    RetireChunkScatter(c); // UC-T06-12: moving a pool slot retires the previous world rectangle's resources, not shared prototypes.
                    DropRetainedProducts(c); // UC-T02-06: release eligible old-cell tokens.
                    if (c.publicationOwner != null) RiverChannelRegistry.Withdraw(c.publicationRun.WorldId, c.publicationOwner);
                    c.publicationOwner = null; // UC-T02-07: moving a pool slot cannot leave metadata at its previous world rectangle.
                }

                c.cell = cell;

                if (c.go != null)
                {
                    SetChunkLive(c, HasAcceptedTerrain(o, c)); // UC-T09-03: a yielding pool setup never exposes a new flat graph placeholder.
                    c.go.name = "Terrain_" + cell.x + "_" + cell.z;
                    c.go.transform.position = layout.CellCorner(cell);
                }

                byCell[c.cell] = c;
            }
        }

        // Re-adopts the Terrain cells already sitting under the Terrain child.
        //
        // The pool is plain C# state on a MonoBehaviour, so a script recompile, a scene
        // reload, or entering play wipes it - while the GameObjects it was tracking
        // survive in the scene. Without this the next rebuild sees an empty pool and
        // grows a whole second set of cells beside the first: 25 more Terrain objects
        // every reload, each one z-fighting with the original it was stacked on. That
        // is both the cluttered hierarchy and a surface that renders wrong.
        //
        // Reclaiming them also self-heals a scene that already collected duplicates -
        // everything past the cell count is parked inactive by the caller.
        private void AdoptExistingCells(Transform host)
        {
            if (host == null) return;
            // UC-T06-12: one world scan builds an index; adoption never guesses ownership from names or nearby coordinates.
            var sceneResources = new Dictionary<Terrain, List<GameObject>>();
            if (Owner != null) foreach (var tag in Owner.GetComponentsInChildren<UCScatterRegionResource>(true))
            {
                if (tag.World != Owner || tag.Region == null) continue;
                if (!sceneResources.TryGetValue(tag.Region, out var owned)) { owned = new List<GameObject>(); sceneResources.Add(tag.Region, owned); }
                owned.Add(tag.gameObject);
            }

            for (int i = 0; i < host.childCount; i++)
            {
                Transform t = host.GetChild(i);

                Terrain terr = t.GetComponent<Terrain>();
                if (terr == null) continue;

                Chunk c = new Chunk();
                c.go = t.gameObject;
                c.terrain = terr;
                c.data = terr.terrainData;
                if (sceneResources.TryGetValue(terr, out var restored)) c.scatterObjects = restored; // UC-T06-12: includes manager-parented collision resources after domain/scene reload.

                // The name is the only surviving record of which cell this object was.
                // Everything else the pool knew died with the domain. Adopting in child
                // order instead would work only while the hierarchy happened to be in
                // index order - reparent one cell, or let Unity return the children in
                // any other order, and cell (0,0) inherits (3,1)'s heightmap: the world
                // comes back scrambled, each tile holding a neighbour's terrain.
                int px, pz;
                if (TryParseCellName(t.name, out px, out pz))
                {
                    c.cell = new Coord(px, pz);
                    c.adopted = true;
                }

                // Whatever is on the surface now is the baseline, so nothing already
                // generated gets treated as an outstanding job.
                c.applied = true;

                if (c.data != null)
                {
                    c.resolution = c.data.heightmapResolution;

                    // Read the live heightfield back as the diff baseline. It has to
                    // happen here rather than lazily at capture time: a baseline seeded
                    // once a sculpt already exists would diff the sculpt against itself
                    // and report no change, losing it. Leaving it null instead makes
                    // CaptureManualEdits skip the cell entirely, so a brush stroke made
                    // after a recompile was dropped by the next regeneration.
                    //
                    // Reading the real surface is also what makes this safe - the risk
                    // with a seeded baseline is a zeroed array, which would read as
                    // "the user flattened everything" and push the whole heightfield
                    // into the override layer.
                    int res = c.resolution;
                    if (res > 0) c.appliedHeights = c.data.GetHeights(0, 0, res, res);
                    if (c.adopted && !IsEmptySurface(c.appliedHeights)) c.restoredAcceptedData = c.data;
                }

                pool.Add(c);
            }
        }

        /// <summary>
        /// Parses "Terrain_&lt;x&gt;_&lt;z&gt;" back into its cell coordinate. Returns false
        /// for any other name, including the bare "Terrain" a cell carries between
        /// creation and its first layout pass.
        /// </summary>
        private static bool TryParseCellName(string name, out int cx, out int cz)
        {
            cx = 0;
            cz = 0;
            if (string.IsNullOrEmpty(name)) return false;
            if (!name.StartsWith("Terrain_")) return false;

            string body = name.Substring(8);
            int split = body.IndexOf('_');
            if (split <= 0 || split >= body.Length - 1) return false;

            return int.TryParse(body.Substring(0, split), out cx) &&
                   int.TryParse(body.Substring(split + 1), out cz);
        }

        /// <summary>
        /// Builds one empty pool cell parented under the world's Terrain child.
        /// </summary>
        private Chunk CreatePoolChunk(Transform host)
        {
            Chunk c = new Chunk();
            c.go = new GameObject("Terrain");
            c.go.transform.SetParent(host, false);
            c.terrain = c.go.AddComponent<Terrain>();
            c.go.AddComponent<TerrainCollider>();
            return c;
        }

        /// <summary>
        /// Reorders the pool so index i holds the cell that was already named for
        /// position i, keeping every adopted terrain on the ground it was baked for.
        /// Empty holders fill gaps; saved duplicate/out-of-grid surfaces remain parked without changing their identity.
        ///
        /// After this returns, pool.Count is at least needed and pool[i] for every
        /// i below needed is a real cell - an adopted one on its own index where one
        /// existed, otherwise a loose or freshly created one. The slot array is sized
        /// for the larger of the grid and the pool, so a scene saved with fewer
        /// terrains than the grid now needs (or more) can never index past its end.
        /// </summary>
        private void RebindAdoptedOrder(TerrainGridLayout layout, int needed, Transform host)
        {
            bool any = false;
            for (int i = 0; i < pool.Count; i++)
            {
                if (HasPoolCellIdentity(pool[i]))
                { any = true; break; }
            }
            if (!any) return;

            // Sized for the grid, not just for what the pool currently holds. A pool
            // smaller than the grid (the scene was saved before the grid grew) made
            // slots[idx] run off the end of an array sized to pool.Count.
            int slotCount = Mathf.Max(needed, pool.Count);
            Chunk[] slots = new Chunk[slotCount];
            List<Chunk> loose = new List<Chunk>();
            List<Chunk> preserved = new List<Chunk>();

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
#if UNITY_EDITOR
                // Spare holders from a previously larger layout keep their identity and stay parked.
                if (growthOriginalHolders?.Contains(c) == true &&
                    (!terrainGrowthRecovery.Cells.TryGetValue(c.cell, out var original) || original != c))
                {
                    preserved.Add(c);
                    continue;
                }
#endif
                // UC-T08-15: saved native/dormant surfaces retain their cell identity across repeated layouts.
                bool hasIdentity = HasPoolCellIdentity(c);
                if (!hasIdentity) { loose.Add(c); continue; }

                // Range test first, and idx is only formed once the cell is known to be
                // inside the grid, so the slot lookup below can never be out of bounds.
                int idx = layout.IndexOf(c.cell);

                // Out of range, or two objects claiming the same cell - a duplicate from
                // a scene that stacked before this existed. It goes in the preserved list and
                // is parked inactive by the caller rather than fighting for the slot.
                if (idx < 0 || slots[idx] != null)
                {
                    preserved.Add(c);
                    continue;
                }

                slots[idx] = c;
            }

            // Every index below needed must end up holding a cell, in index order, so
            // pool[i] really is cell i. Gaps take a loose cell first, then a new one.
            // Dropping empty slots instead (compacting) would shift later cells onto the
            // wrong index and hand them a neighbour's heightmap.
            int next = 0;
            List<Chunk> rebuilt = new List<Chunk>(Mathf.Max(needed, pool.Count));
            for (int i = 0; i < needed; i++)
            {
                if (slots[i] != null) { rebuilt.Add(slots[i]); continue; }
                if (next < loose.Count) { rebuilt.Add(loose[next++]); continue; }
                rebuilt.Add(CreatePoolChunk(host));
            }

            // Anything left over (more loose cells than slots) is still pool state and
            // must not be dropped on the floor - it is parked, not destroyed.
            for (; next < loose.Count; next++) rebuilt.Add(loose[next]);
            rebuilt.AddRange(preserved); // Never fill a hole by moving another saved surface into it.

            // Every displaced saved cell follows the active grid, keeping its native data and name.
            pool.Clear();
            pool.AddRange(rebuilt);
        }

        private bool HasPoolCellIdentity(Chunk chunk) => chunk.adopted || chunk.data != null || chunk.dormantTerrain != null
#if UNITY_EDITOR
            || growthOriginalHolders?.Contains(chunk) == true
            || sceneTerrainArchive?.GridCells.Contains(chunk.cell) == true && byCell.Count == 0 && chunk.applied
#endif
            ;

        // =====================================================================
        //  STREAMING (play mode)
        // =====================================================================

        // Recentres LOD on the player. Cells stay put; only their LOD (and therefore
        // resolution + collider) changes, and only the ones that actually changed are
        // regenerated. This is the recycle step - same TerrainData, new heights.
        private void HandleStreaming()
        {
            UniverseCreatorObject o = Owner;
            if (o == null || !built) return;

            RefreshLandingDemand(o); // UC-T09-03: at most nine cells use the existing asynchronous scheduler.
            RefreshRegionDemand(o); // UC-T09-04: expiry must work even when no caller polls its status.

            // Hybrid gate. A world that fits in the resident window, or one the developer
            // ticked to stay whole, holds every cell resident even in play - there is no
            // window to slide and no cell to park, so the whole per-frame LOD sweep would
            // spend itself finding nothing changed. ApplyStreamWindow already put every
            // cell live for this case at build; leaving it alone keeps it that way.
            if (o.ShouldRenderWholeWorld()) return;

            // Speed-adaptive logic: scale vegetation density and widen high-LOD ring based
            // on current velocity. 20+ km/h (vehicles) and 80+ km/h (fast vehicles).
            UpdateSpeedAdaptive(o);

            Coord newCentre = FocusCell(o);

            // A band change has to re-classify even when the centre cell has not moved.
            // Accelerating from rest inside one cell widens the ring without crossing any
            // boundary, so returning early here left the wider ring unapplied until the
            // next crossing - which is precisely when it is already too late. The prefetch
            // depth is in the same test: speeding up inside one cell lengthens the forward
            // strip, and that too must re-classify before the mover leaves the cell.
            if (newCentre == centreCell && lodRingBoost == appliedRingBoost
                && prefetchAheadCells == appliedPrefetchAhead && !landingDemandChanged && !regionDemandChanged
                && appliedVisibilityRadius == o.visibilityRadiusCells && appliedCollisionRadius == o.collisionRadiusCells) return;

            landingDemandChanged = false;
            regionDemandChanged = false;
            appliedVisibilityRadius = o.visibilityRadiusCells;
            appliedCollisionRadius = o.collisionRadiusCells;

            centreCell = newCentre;
            appliedRingBoost = lodRingBoost;
            appliedPrefetchAhead = prefetchAheadCells;

            // The boost counts rings of radius, but Classify takes the side length of the
            // centre square, so one more ring is two more of side. Adding it raw made the
            // side even and the (size-1)/2 radius truncated straight back to the unboosted
            // width - the 20-80 km/h band was widening nothing at all.
            int highSide = o.highLODRingSize + lodRingBoost * 2;

            // Radius of the streaming window, in cells. Edit mode has no window - the
            // whole world stays up so cities, roads and foliage can be placed anywhere -
            // but at runtime a 40 km world is thousands of cells and holding every
            // heightmap resident is what puts a phone out of memory.
            int keepRadius = o.GetStreamRadius() + lodRingBoost;

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.go == null) continue;

                // Surplus cells from a larger previous grid are parked by EnsurePool and
                // hold stale coordinates; they must stay parked.
                if (!IsLiveCell(o, c)) continue;

                int ring = DualLODSystem.RingDistance(c.cell.x, c.cell.z, centreCell.x, centreCell.z);

                // Outside the window the object is disabled rather than destroyed. The
                // TerrainData stays attached, so walking back into a cell re-enables a
                // surface that is already correct - no bake, no allocation, no hitch.
                // Destroying instead would return the memory but pay a full regeneration
                // to come back, which is the stutter this whole system exists to avoid.
                //
                // A cell is resident if it is inside the base window OR inside the forward
                // prefetch strip - a fast mover keeps ground baked ahead of itself without
                // holding a fat ring in every direction (which is the phone-OOM case).
                bool shouldBeLoaded = ring <= keepRadius
                                      || InForwardStrip(o, c, centreCell, keepRadius) || IsLandingDemand(c) || IsRegionDemand(c);

                // GEOM-WIRE3 (LoadHysteresis, opt-in): a camera parked on the ring boundary and
                // jittering by a hair would otherwise load/unload the same cell every frame. When
                // the dial is on, LoadHysteresis owns the decision - load at the window, unload
                // only one dead-band further out, hold in between - so the boundary stops thrashing.
                // The strip still forces a load, and OFF (default) keeps the single-threshold test
                // above exactly as it shipped. It can only ever EXTEND residency, never shed a cell
                // early, so it cannot cause the phone-OOM the window exists to prevent.
                if (o.loadUnloadHysteresis)
                {
                    float cellSizeM = o.GetChunkSize();
                    ResidencyAction action = LoadHysteresis.Decide(
                        ring * cellSizeM, keepRadius * cellSizeM,
                        LoadHysteresis.DefaultHysteresis(cellSizeM), c.resident);
                    bool held = action == ResidencyAction.Load
                                || (action == ResidencyAction.None && c.resident);
                    shouldBeLoaded = held || InForwardStrip(o, c, centreCell, keepRadius) || IsLandingDemand(c) || IsRegionDemand(c);
                }
                c.resident = shouldBeLoaded;

                // 4i.11-streaming #3 (reveal-gate): loaded and visible are two different
                // questions (UE "Target State": Loaded vs Activated, "activated is greater
                // than loaded"). shouldBeLoaded keeps the cell baking and resident; the
                // gate below then holds the reveal until that bake has actually landed.
                // Before this, SetChunkLive(true) switched the GameObject on the moment a
                // cell crossed into the window, so the window edge flashed default/flat
                // ground for the frames until the async bake applied - worst on the small
                // mobile ring when moving laterally, because the heading-only prefetch
                // strip does not pre-bake sideways.
                //
                // UC-T09-03: flat setup records heights for sculpt preservation, but is
                // finished output only in an intentionally graphless world. A generated
                // cell must also finish its terrain/collider/content publication.
                // BEWARE: readiness here must NOT also mean "needs a bake" - that is the
                // QueueGenerate condition below, and conflating them is how a cell that
                // re-enters at the same LOD with no heights could hide forever.
                bool ready = HasAcceptedTerrain(o, c);

                // Visible = loaded AND ready. An unready cell stays loaded (it holds its
                // worker slot and bakes) but hidden, so the flash is replaced by a short
                // gap that the wireframe stand-in already covers when previews are on.
                bool shouldBeVisible = shouldBeLoaded && ready;

                if (c.go.activeSelf != shouldBeVisible)
                {
                    SetChunkLive(c, shouldBeVisible);

                    // Re-linking is only meaningful once the set of live cells settles,
                    // and SetNeighbors on a disabled terrain is rejected. It is raised on
                    // BOTH transitions: the bake that lands on a hidden loaded cell must
                    // re-link it (ApplyChunk's V-58 reconcile only fixes the veg flag,
                    // not the SetNeighbors web, which this window-changed pass does).
                    streamWindowChanged = true;
                }

                if (!shouldBeLoaded) continue;

                // A loaded cell with no surface must bake, whatever its LOD did this
                // sweep. Previously the queue only fired inside the LOD-change block, so
                // a never-baked cell that re-entered the window at its CURRENT lod was
                // never queued at all: before the reveal-gate it flashed flat terrain
                // for the frames the bake took; after the gate it would have stayed
                // hidden indefinitely, which is strictly worse. The in-flight guard
                // matters because QueueGenerate supersedes a running worker - without
                // it, every sweep of this loop would kill and restart the same bake.
                if (!ready && !c.inFlight) RequestMissingTerrain(o, c);

                LODLevel next = IsLandingDemand(c) ? LODLevel.High : DualLODSystem.Classify(ring, highSide, o.residentWindowPerSide);

                if (next != c.lod)
                {
                    c.lod = next;

                    // Pixel error is the LOD now, and it costs nothing to change - no
                    // re-bake, no reallocation. Applying it here means a cell that only
                    // crossed a fidelity band never queues a worker at all; only a cell
                    // that has no heights yet does.
                    if (c.terrain != null)
                        ApplyDensity(o, c);

                    // UC Scene/Play repair: a fidelity change retains explicit collision demand and visual settlement.
                    SetChunkLive(c, c.resident && HasAcceptedTerrain(o, c));
                }
            }

            if (streamWindowChanged)
            {
                streamWindowChanged = false;
                StitchGrid();
            }
        }

        /// <summary>
        /// Whether a cell is inside the streaming loaded set as of the last sweep - the
        /// single source of the "bake it and keep it resident" decision, shared by
        /// HandleStreaming and the ApplyChunk reveal so the two cannot drift apart.
        /// </summary>
        /// <remarks>
        /// 4i.11-streaming #3 (reveal-gate). ApplyChunk needs this because the sweep
        /// early-returns while the focus is still: a bake landing under a stationary
        /// camera would otherwise never be revealed, because no sweep runs to notice it
        /// became ready. Re-deriving the ring+strip test over there instead of calling
        /// this is how the two paths would silently disagree after a window change.
        /// </remarks>
        private bool IsCellInLoadedWindow(UniverseCreatorObject o, Chunk c)
        {
            if (o == null || c == null) return false;

            // Surplus cells from a larger previous grid keep stale coordinates and must
            // never be activated. Checked before everything else, exactly as the sweep
            // orders it, so whole-world mode cannot reveal parked storage either.
            if (!IsLiveCell(o, c)) return false;

            // Whole-world modes (no streaming) hold every live cell resident.
            if (o.ShouldRenderWholeWorld()) return true;

            // Mirrors HandleStreaming: the base window widened by the current speed
            // boost, OR the directional prefetch strip. lodRingBoost is read live rather
            // than recomputed, so a reveal during a boost agrees with the sweep that
            // caused it instead of using a stale radius.
            int keepRadius = o.GetStreamRadius() + lodRingBoost;
            int ring = DualLODSystem.RingDistance(c.cell.x, c.cell.z, centreCell.x, centreCell.z);
            return ring <= keepRadius || InForwardStrip(o, c, centreCell, keepRadius) || IsLandingDemand(c) || IsRegionDemand(c);
        }

        // Whether a cell falls inside the forward prefetch strip: ahead of the centre along
        // the travel direction, within prefetchAheadCells of extra reach, and no wider than
        // the base window to either side. This keeps ground baked in front of a fast mover
        // without growing residency behind it or out to the flanks - the strip is a tongue
        // in the heading direction, not a bigger ring. Returns false when stationary or when
        // there is nothing to prefetch, so a walker's residency is exactly the base window.
        private bool InForwardStrip(UniverseCreatorObject o, Chunk c, Coord centre, int keepRadius)
        {
            if (prefetchAheadCells <= 0 || streamForward == Vector3.zero) return false;

            // Offset from centre to this cell, in cells (grid X/Z map to world X/Z).
            int dx = c.cell.x - centre.x;
            int dz = c.cell.z - centre.z;

            // Along-track: how far ahead in the heading. Cross-track: lateral offset. The
            // heading is already normalised and horizontal, so these are a dot and its
            // perpendicular against the XZ components.
            float along = dx * streamForward.x + dz * streamForward.z;
            float cross = dx * streamForward.z - dz * streamForward.x;

            if (along <= 0f) return false;                       // behind or beside: not ahead
            if (along > keepRadius + prefetchAheadCells) return false;   // past the strip's reach
            if (Mathf.Abs(cross) > keepRadius) return false;     // wider than the window: not in strip
            return true;
        }

        // Set when a cell entered or left the streaming window this pass, so the grid is
        // re-linked once at the end rather than per cell.
        private bool streamWindowChanged;

        /// <summary>
        /// Sets which cells are resident, by mode.
        ///
        /// UC-T09-03: residency admits generation independently of accepted visual readiness.
        /// Edit mode loads the whole grid: authoring a 10-40 km world means placing
        /// cities, roads and foliage anywhere in it, and a cell that is not loaded has
        /// nothing for them to sit on. Memory is held instead by the resolution clamp in
        /// UniverseCreatorObject.GetChunkResolution and by pixel-error LOD, neither of
        /// which costs a seam.
        ///
        /// Play mode activates only the window around the focus. Distant cells are
        /// disabled rather than destroyed, so their TerrainData stays attached and
        /// walking back into one re-enables a surface that is already correct.
        /// </summary>
        private void ApplyStreamWindow(UniverseCreatorObject o)
        {
            bool wholeWorld = o.ShouldRenderWholeWorld();
            int keepRadius = o.GetStreamRadius();

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.go == null) continue;

                // Surplus cells from a shrunk grid stay parked whatever the mode.
                if (!IsLiveCell(o, c))
                {
                    c.resident = false;
                    SetChunkLive(c, false);
                    continue;
                }

                bool live = wholeWorld;
                if (!live)
                {
                    int ring = DualLODSystem.RingDistance(c.cell.x, c.cell.z,
                                                          centreCell.x, centreCell.z);
                    live = ring <= keepRadius;
                }

                live |= IsLandingDemand(c) || IsRegionDemand(c);
                c.resident = live;
                SetChunkLive(c, live && HasAcceptedTerrain(o, c));
            }
        }

        /// <summary>
        /// Whether a pooled cell belongs to the current grid at all. Surplus cells from a
        /// larger previous world keep their old coordinates and must never be baked,
        /// activated or stitched - they are parked storage until the world grows again.
        /// Saved duplicates are also excluded: only the canonical byCell entry may be resident.
        /// </summary>
        private bool IsLiveCell(UniverseCreatorObject o, Chunk c)
        {
            if (o == null || c == null) return false;
            return o.TerrainCells.Contains(c.cell) &&
                   byCell.TryGetValue(c.cell, out Chunk canonical) && ReferenceEquals(canonical, c); // UC-T08-15: a parked saved duplicate must not reappear during restoration.
        }

        // Adjusts LOD ring width, vegetation multiplier and directional prefetch from how
        // fast the focus moves.
        //
        // WHY TWO BANDS AND NOT ONE
        // -------------------------
        // Generation has to be ready before the mover arrives, and the span between the
        // slowest and fastest thing in a world is large - walking is ~5 km/h, a car is
        // 80+. One ring width cannot serve both: sized for the walker it generates too
        // late for the car, and sized for the car it generates far too early for the
        // walker and wastes memory on cells nobody reaches.
        //
        //   under 20 km/h  - on foot. Base ring, full vegetation.
        //   20-80 km/h     - vehicles. +1 ring of radius, density 0.5x.
        //   over 80 km/h   - fast vehicles. +2 rings of radius, density 0.25x.
        //
        // The boost is in rings of RADIUS. HandleStreaming doubles it before handing it
        // to Classify, which counts the centre square's side. Mixing those two units is
        // what made the middle band a no-op.
        //
        // SYMMETRIC BOOST vs DIRECTIONAL PREFETCH (the phone-crash fix)
        // ------------------------------------------------------------
        // A ring boost grows the resident window in EVERY direction: +2 turns a 5x5 (25)
        // into 9x9 (81), most of it behind the mover where it will never be looked at. On
        // a jet that is a memory spike big enough to OOM a phone. So the symmetric boost is
        // capped hard on mobile (0 extra rings) and the speed is fed instead by prefetching
        // cells AHEAD along the travel direction - a thin strip in front, not a fat ring all
        // round. Desktop keeps the full symmetric boost (it has the memory and it smooths
        // sharp turns); mobile relies on the forward strip, which is what a phone can afford
        // and is where a fast mover is actually heading. Prefetch depth scales with speed so
        // the ground is baked before the mover arrives, and is clamped so it cannot run away.
        //
        // Density drops as the ring widens because the extra ring is more cells to fill:
        // the budget is spent on having ground ready rather than on foliage detail that
        // is a blur at that speed anyway.
        private void UpdateSpeedAdaptive(UniverseCreatorObject o)
        {
            Transform f = ResolveFocus();
            if (f == null)
            {
                currentVegetationDensityMultiplier = 1f;
                lodRingBoost = 0;
                prefetchAheadCells = 0;
                streamForward = Vector3.zero;
                hasLastFocusPos = false;
                return;
            }

            // Rigidbody is the common vehicle case; CharacterController is on-foot.
            // Unity 6 replaced Rigidbody.velocity with linearVelocity.
            Rigidbody rb = f.GetComponent<Rigidbody>();
            CharacterController cc = rb == null ? f.GetComponent<CharacterController>() : null;

            Vector3 vel = Vector3.zero;
            if (rb != null) vel = rb.linearVelocity;
            else if (cc != null) vel = cc.velocity;

            float speedKmh = vel.magnitude * 3.6f;

            // Travel direction for the forward prefetch. Horizontal only - the grid is 2D,
            // so a climb or dive must not tilt the strip off the plane it prefetches on.
            Vector3 dir = vel; dir.y = 0f;
            streamForward = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.zero;

            // Fall back to the positional delta when neither component reports motion.
            // A vehicle driven straight off its transform - or a kinematic body, or an
            // animation-driven rig - reads 0 km/h from the components above, so it would
            // never earn the wider ring and would outrun generation at exactly the speeds
            // the bands exist to cover. Horizontal only: the grid is 2D, so a lift or a
            // fall should not widen it.
            Vector3 here = f.position;
            if (hasLastFocusPos && Time.deltaTime > 0.0001f)
            {
                Vector3 step = here - lastFocusPos;
                step.y = 0f;

                float moved = step.magnitude / Time.deltaTime * 3.6f;

                // Smoothed, or a single stutter frame would spike the band and thrash the
                // ring width. Fast attack, slow release: widening late is the failure that
                // shows, and narrowing early costs nothing but a little memory.
                float blend = moved > measuredSpeedKmh ? 0.5f : 0.1f;
                measuredSpeedKmh += (moved - measuredSpeedKmh) * blend;

                // A teleport or a recentre is not travel, and would otherwise read as
                // several thousand km/h and pin the ring boost at its maximum.
                if (moved < 2000f) speedKmh = Mathf.Max(speedKmh, measuredSpeedKmh);

                // Direction fallback: a transform-driven or kinematic mover reports no
                // velocity, so take the heading from the step it actually made.
                if (streamForward == Vector3.zero && step.sqrMagnitude > 0.0001f && moved < 2000f)
                    streamForward = step.normalized;
            }
            lastFocusPos = here;
            hasLastFocusPos = true;

            // Symmetric ring boost widens fidelity in all directions; the forward prefetch
            // extends residency only along the heading. Mobile caps the symmetric boost so
            // a fast mover cannot balloon the resident set in every direction (the OOM
            // risk), and leans on the cheaper forward strip instead. Desktop keeps both.
            bool mobile = Application.isMobilePlatform;

            if (speedKmh > 80f)
            {
                currentVegetationDensityMultiplier = 0.25f;
                lodRingBoost = mobile ? 0 : 2;
            }
            else if (speedKmh > 20f)
            {
                currentVegetationDensityMultiplier = 0.5f;
                lodRingBoost = mobile ? 0 : 1;
            }
            else
            {
                currentVegetationDensityMultiplier = 1f;
                lodRingBoost = 0;
            }

            // How many cells ahead to keep resident, from speed and tile size. The mover
            // must not cross a tile faster than it can be baked: a cell takes on the order
            // of a stream interval plus the yield-gated apply to become ground, so prefetch
            // roughly the distance covered in that lead time, in cells. Clamped so even a
            // jet cannot request an unbounded strip. No heading, no prefetch.
            if (streamForward == Vector3.zero || speedKmh <= 20f)
            {
                prefetchAheadCells = 0;
            }
            else
            {
                float tile = Mathf.Max(1f, o.GetChunkSize());
                float leadSeconds = mobile ? 3.0f : 2.0f;   // phones bake slower; lead further
                float metresAhead = (speedKmh / 3.6f) * leadSeconds;
                int cells = Mathf.CeilToInt(metresAhead / tile);
                prefetchAheadCells = Mathf.Clamp(cells, 1, MaxPrefetchAheadCells);
            }
        }

        // Ceiling on the forward prefetch strip, in cells. A hard bound so no speed can
        // grow the resident set without limit: at 1 km tiles this is 4 km of ground held
        // ahead, past which a mover is teleport-fast and the strip would cost more memory
        // than it saves in avoided hitches.
        private const int MaxPrefetchAheadCells = 4;

        /// <summary>
        /// Modules 3 & 4 (vegetation) multiply their density by this when placing foliage
        /// and props. 1.0 at low speed, 0.5 above 20 km/h, 0.25 above 80 km/h.
        /// </summary>
        public float VegetationDensityMultiplier { get { return currentVegetationDensityMultiplier; } }

        // =====================================================================
        //  GENERATION DISPATCH
        // =====================================================================

        // Snapshots per-cell settings on the main thread, primes nodes, then queues
        // the cell. The actual Task.Run is deferred to PumpQueue so maxConcurrentChunks
        // is honoured.
        private void QueueGenerate(UniverseCreatorObject o, Chunk c)
        {
            if (bakeInputFailure != null) { c.generationFailure = bakeInputFailure; return; } // UC climate restore: one failed capture retires the whole bake.
            // Supersede any run already in flight for this cell.
            if (c.stop != null) c.stop.RequestStop();
            DisposeCommit(c); // UC-T02-04: release detached native terrain before replacing its captured tile.

            // This cell's heights are about to be rewritten, so whatever weld its edges
            // currently hold is provisional. Recorded here rather than inferred at apply
            // time because a superseded run never reaches the apply path at all.
            settleStitchPending = true;

            if (!pending.Contains(c))
            {
                c.queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                pending.Add(c);
            }
            PumpQueue(o);
        }

        private void PumpQueue(UniverseCreatorObject o)
        {
            // UC-T02-01: streaming joins the current world revision; a cancelled bake cannot silently restart itself.
            if (!bakeRun.IsAssigned)
            {
                bakeScheduler = o.GenerationScheduler;
                bakeRun = bakeScheduler.CaptureRun();
            }
            if (!bakeScheduler.IsCurrent(bakeRun)) { pending.Clear(); return; }
            if (bakeInputFailure != null) { pending.Clear(); return; }
            if (pending.Count > 0 && !bakeNodesPrimed)
            {
                // Restore and streamed cells use the same asynchronous prerequisite as an explicit rebuild.
                if (bakeClimatePreparation == null) bakeClimatePreparation = PrepareBakeClimateAsync(o, bakeRun);
                if (!bakeClimatePreparation.IsCompleted || !bakeClimatePreparation.GetAwaiter().GetResult()) return;
            }
            RefreshQueuedChunkDemand(o); // UC-T02-08: shared-pool waiters track the current camera and collision demand too.
            if (pending.Count == 0) return;
            int limit = Mathf.Max(1, o.maxConcurrentChunks);

            // UC fix: a finished worker used to keep its slot until its (frame-budgeted) native commit
            // finished, so with Max Concurrent Chunks = 1 the CPU sat idle during every commit. Up to two
            // cells waiting for commit no longer count against the worker limit; memory stays bounded
            // because each finished tile is already budget-pinned.
            int awaitingCommit = 0;
            for (int w = 0; w < pool.Count; w++)
            {
                Chunk done = pool[w];
                if (done.inFlight && done.workerDone && !done.applied) awaitingCommit++;
            }
            int commitOverlap = Mathf.Min(awaitingCommit, 2);

            // Task 37: classify the current view when a slot can dispatch a cell. Shared-pool waiters
            // still get updated above while the local workers are busy.
            if (activeWorkers - commitOverlap >= limit) return;
            if (o.frustumFirstBuildOrder) SortPendingByVisibility(o);
            else SortPendingNearestFirst(o);

            while (pending.Count > 0 && activeWorkers - commitOverlap < limit)
            {
                Chunk c = pending[0];
                pending.RemoveAt(0);
                Dispatch(o, c);
            }
        }

        // Scratch for the visibility sort: the frustum planes are extracted ONCE per sort (not
        // per candidate), and the band/distance of each pending cell is classified once rather
        // than recomputed inside the comparator - a comparator runs O(n log n) times, so calling
        // a frustum test from inside one would pay for it repeatedly. Both are reused buffers so
        // a per-frame sort allocates nothing.
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private readonly List<PendingBuild> _buildPlan = new List<PendingBuild>();

        /// <summary>A pending chunk paired with its already-classified priority, so the sort
        /// compares precomputed values and never re-tests the frustum.</summary>
        private readonly struct PendingBuild
        {
            public readonly ChunkBuildPriority.Candidate Priority;
            public readonly Chunk Cell;
            public readonly bool Aged;
            public PendingBuild(ChunkBuildPriority.Candidate priority, Chunk cell, long now)
            {
                Priority = priority;
                Cell = cell;
                Aged = cell.demand.IsAged(now);
            }
        }

        /// <summary>Orders <see cref="PendingBuild"/> by the one ordering rule
        /// <see cref="ChunkBuildPriority"/> owns. Cached, so List.Sort allocates no comparer.</summary>
        private sealed class PendingBuildComparer : IComparer<PendingBuild>
        {
            public static readonly PendingBuildComparer Instance = new PendingBuildComparer();
            public int Compare(PendingBuild a, PendingBuild b)
            {
                // UC-T02-08: freeze aging once per sort, so time crossing a threshold cannot invalidate the comparator.
                if (a.Cell.demand.CollisionCritical != b.Cell.demand.CollisionCritical) return a.Cell.demand.CollisionCritical ? -1 : 1;
                if (a.Aged != b.Aged) return a.Aged ? -1 : 1;
                int order = a.Aged ? a.Cell.queuedAt.CompareTo(b.Cell.queuedAt) :
                    ChunkBuildPriority.CandidateComparer.Instance.Compare(a.Priority, b.Priority);
                if (order == 0) order = a.Cell.queuedAt.CompareTo(b.Cell.queuedAt);
                if (order == 0) order = a.Cell.cell.z.CompareTo(b.Cell.cell.z);
                return order == 0 ? a.Cell.cell.x.CompareTo(b.Cell.cell.x) : order;
            }
        }

        /// <summary>
        /// Order <c>pending</c> by <see cref="ChunkBuildPriority"/>: frustum band first, then
        /// nearer-first inside the band. Classifies each cell once against the live camera and
        /// the live heading, then sorts those classifications - so the frustum test runs once per
        /// pending cell per sort, never once per comparison. Falls back to the caller's
        /// nearest-first order when there is no camera to be inside the frustum of.
        /// </summary>
        private void SortPendingByVisibility(UniverseCreatorObject o)
        {
            if (pending.Count == 0) return;

            Camera cam = Camera.main;
            Transform focusT = ResolveFocus();
            Vector3 viewPos = focusT != null ? focusT.position : Vector3.zero;

            // No camera means no frustum, so every cell would land in the same band and the
            // sort would degenerate. Keep the shipped nearest-first order instead of inventing
            // a band - the opt-in tunes the stream, it never makes it worse than the default.
            if (cam == null)
            {
                SortPendingNearestFirst(o);
                return;
            }

            GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);

            // The same stream radius the residency window uses (one definition, not a second).
            int keepRadius = o.GetStreamRadius() + lodRingBoost;
            float cellSize = o.GetChunkSize();
            float height = o.maxHeightMeters;
            Vector3 boxSize = new Vector3(cellSize, height, cellSize);
            Vector3 toCentre = new Vector3(cellSize * 0.5f, height * 0.5f, cellSize * 0.5f);

            // In-frustum AND within draw distance is what the camera renders NOW; in-frustum
            // beyond it is ground the camera is pointed at but cannot yet see, which is still
            // worth more than anything off-screen. That makes drawDistance the honest near/far
            // split rather than an invented constant.
            float nearRadiusM = Mathf.Max(1f, o.drawDistance);

            _buildPlan.Clear();
            long now = System.Diagnostics.Stopwatch.GetTimestamp(); // UC-T02-08: one age snapshot per demand refresh.
            for (int i = 0; i < pending.Count; i++)
            {
                Chunk c = pending[i];

                // Cell centre from the grid, never from c.go - a pending chunk may not have its
                // GameObject yet, and a zeroed position would classify it into the wrong band.
                Vector3 centreWorld = CellCentreWorld(o, c) + toCentre;
                var box = new Bounds(centreWorld, boxSize);

                // A cell already in the frustum is never also "along the predicted path": the
                // bands are exclusive by construction, so the strip test only runs off-screen.
                bool insideFrustum = GeometryUtility.TestPlanesAABB(_frustumPlanes, box);
                bool alongPath = !insideFrustum && InForwardStrip(o, c, centreCell, keepRadius);
                float distanceM = Vector3.Distance(viewPos, centreWorld);
                var band = ChunkBuildPriority.Classify(insideFrustum, alongPath, distanceM, nearRadiusM);
                c.demand = new GenerationDemand(IsCollisionDemand(o, c), (int)band, distanceM, c.queuedAt);

                _buildPlan.Add(new PendingBuild(
                    new ChunkBuildPriority.Candidate(
                        band,
                        distanceM),
                    c, now));
            }

            _buildPlan.Sort(PendingBuildComparer.Instance);

            pending.Clear();
            for (int i = 0; i < _buildPlan.Count; i++) pending.Add(_buildPlan[i].Cell);
        }

        /// <summary>The shipped default order: closer cells (lower ring distance) build first.</summary>
        private void SortPendingNearestFirst(UniverseCreatorObject o)
        {
            // UC-T02-08: nearest order uses the same collision/aging contract even without a camera.
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _buildPlan.Clear();
            foreach (Chunk c in pending)
            {
                int ring = DualLODSystem.RingDistance(c.cell.x, c.cell.z, centreCell.x, centreCell.z);
                c.demand = new GenerationDemand(IsCollisionDemand(o, c), 0, ring, c.queuedAt);
                _buildPlan.Add(new PendingBuild(new ChunkBuildPriority.Candidate(Geometry.BuildBand.InFrustumNear, ring), c, now));
            }
            _buildPlan.Sort(PendingBuildComparer.Instance);
            pending.Clear();
            foreach (PendingBuild candidate in _buildPlan) pending.Add(candidate.Cell);
        }

        private bool IsCollisionDemand(UniverseCreatorObject o, Chunk c) => o.generateCollider &&
            (DualLODSystem.RingDistance(c.cell.x, c.cell.z, centreCell.x, centreCell.z) <= 1 || IsLandingDemand(c));

        private async System.Threading.Tasks.Task<bool> PrepareBakeClimateAsync(UniverseCreatorObject o, GenerationRunId run)
        {
            try
            {
                if (UCWorldGraphBindings.RequiresTerrainClimate(o.graph))
                {
                    var bindings = o.GetComponent<UCWorldGraphBindings>();
                    if (bindings == null || !await bindings.PrepareTerrainClimateAsync())
                    {
                        if (o.GenerationScheduler.IsCurrent(run))
                            FailBakeInputCapture(o, "Early climate preparation failed: " + (bindings != null ? bindings.LightingStatus :
                                "Bind a Lighting Graph with Climate Baseline connected to Weather Output before building this strict terrain graph."));
                        return false;
                    }
                }
                if (!o.GenerationScheduler.IsCurrent(run)) return false;
                // UC climate restore: all captured inputs must pass before replacing layout/native ground.
                if (bakeSnapshot == null) bakeSnapshot = GenerationSnapshot.Capture(o.graph, o, requireOutput: true);
                return true;
            }
            catch (System.Exception ex)
            {
                if (o.GenerationScheduler.IsCurrent(run)) FailBakeInputCapture(o, "Early climate preparation failed: " + ex.Message, ex);
                return false;
            }
        }

        private void FailBakeInputCapture(UniverseCreatorObject o, string message, System.Exception error = null)
        {
            if (bakeInputFailure != null) return;
            bakeInputFailure = message; readinessFailure = message;
            foreach (var chunk in pool) if (chunk.resident) chunk.generationFailure = message;
            pending.Clear(); pendingAfterSettle.Clear(); settlePhase = 0; settleStitchPending = false;
            settleWaterOrder = null; settleWaterIndex = 0; IsRebuildingAll = false;
            // No replacement was published: preserve accepted native heights/colliders and their prior presentation state.
            Debug.LogError("Universe Creator: " + message + (error != null ? "\n" + error : ""), this);
        }

        private void Dispatch(UniverseCreatorObject o, Chunk c)
        {
            // Prime nodes on the main thread (textures/curves copied to plain arrays).
            // Once per bake, not once per dispatch (Step 42): the primed arrays are a pure
            // function of each node's authored data, constant for the whole bake, so a
            // 900-chunk world does not repeat a GetPixels() 900 times on the main thread.
            // Reset in RebuildAll/Initialize, exactly where the ecology snapshot is.
            if (!bakeNodesPrimed)
            {
                // UC-T01-06/07: no priming, context or content hashes are written into the shared asset.
                // UC-T01-09: reject invalid topology before any chunk worker or plugin begin hook runs.
                try { if (bakeSnapshot == null) bakeSnapshot = GenerationSnapshot.Capture(o.graph, o, requireOutput: true); }
                catch (System.Exception ex)
                {
                    c.generationFailure = "Chunk input capture failed: " + ex.Message;
                    FailBakeInputCapture(o, c.generationFailure, ex); // UC climate restore: retain accepted ground and never run success callbacks.
                    return;
                }
                bakeEcology = bakeSnapshot.Ecology;
                bakeEcologyResolved = true;
                // UC-T02-03: the shared solve belongs to this world revision, never the first chunk's local stop token.
                bakeDrainage?.Dispose();
                bakeDrainage = new WorldDrainageCache(bakeScheduler.CreateStopToken(bakeRun), o.ProductMemory);

                // ENG-1a: snapshot the live node ids so each cell's retained cross-bake cache can
                // drop entries for nodes that no longer exist (see bakeLiveNodeIds). Once per bake.
                bakeLiveNodeIds = BuildLiveNodeIdSet(bakeSnapshot.Graph);

                // PLG-4: begin-of-bake plugin hooks + pull plugin-contributed terrain shapes, once
                // per bake on the main thread (the same prime point as the biome-region push). With
                // no enabled plugin both calls iterate nothing, so the bake is byte-identical.
                bakePluginCtx = BuildPluginContext(o);
                bakeEndHooksFired = false;
                UniverseCreator.Plugins.UCPluginBakeBridge.FireBakeBegin(bakePluginCtx);
                if (bakePluginShapes == null)
                    bakePluginShapes = new System.Collections.Generic.List<TerrainShapeRequest>();
                else
                    bakePluginShapes.Clear();
                UniverseCreator.Plugins.UCPluginBakeBridge.CollectShapes(bakePluginCtx, bakePluginShapes);

                // DEF-2: the terrain's own limit on what an external system may flatten.
                // Applied HERE, once per bake, before anything reads a shape request - so a
                // road cannot reach 165 m of landscape just because its own default says to.
                // Clamped and reported, never dropped: dropping would leave the road floating
                // over unshaped ground, which is a worse and far more confusing failure.
                for (int s = 0; s < bakePluginShapes.Count; s++)
                {
                    string guardReport;
                    if (TerrainShapeGuard.ClampCorridor(bakePluginShapes[s],
                                                        o.maxPluginFlattenHalfWidthM,
                                                        o.maxPluginBlendBeyondFlattenM,
                                                        out guardReport) > 0)
                    {
                        // A warning and not an error: the world still builds, correctly, with
                        // a narrower cut. It names the source so the author knows which
                        // plugin to retune rather than hunting their own graph.
                        Debug.LogWarning(guardReport);
                    }
                }

                bakeNodesPrimed = true;
            }

            // UC-T01-06: queued cells retain one world coordinate/height context until the next bake.
            GenerationSnapshot snapshot = bakeSnapshot;
            GenerationSettings settings = snapshot.Settings;
            int resolution = DualLODSystem.ResolutionFor(c.lod, snapshot.ChunkResolution);
            c.resolution = resolution;
            float cellSize = snapshot.ChunkSizeMetres;
            Vector3 worldMin = settings.worldPos;
            // UC-T09-04: graph sampling and the native holder agree on the fixed cell-zero corner.
            Vector3 cellPos = settings.terrainSamplingAnchor + new Vector3(c.cell.x * cellSize, 0f, c.cell.z * cellSize);
            Vector3 cellSize3 = new Vector3(cellSize, settings.maxHeightMeters, cellSize);
            Vector3 fullWorldSize = settings.worldSize;

            Graph g = snapshot.Graph;
            WorldGenerationScheduler scheduler = bakeScheduler;
            GenerationRunId worldRun = bakeRun;
            StopToken stop = scheduler.CreateStopToken(worldRun); // UC-T02-01: local and whole-world cancellation compose.
            c.stop = stop;
            c.workerDone = false;
            c.applied = false;
            c.generationFailure = null; // UC-T09-03: only a new admitted dispatch retries this cell's failed generation.

            // Captured into a local like g/stop above so the worker reads a stable
            // reference, not the field a later RebuildAll may swap (Step 42).
            WorldDrainageCache drainageCache = bakeDrainage;

            // ENG-1a: captured into a local like drainageCache above so the worker reads a stable,
            // read-only reference to this bake's live node-id set for pruning the retained cache.
            System.Collections.Generic.HashSet<string> liveNodeIds = bakeLiveNodeIds;

            CoordRect rect = new CoordRect(new Coord(0, 0), new Coord(resolution, resolution));
            Coord cell = c.cell;

            // Resolved here on the main thread for the same reason the nodes are primed
            // above: it reads the vegetation manager, and through it the lighting and
            // weather managers, none of which a worker may touch. The cell gets its own
            // sampler out of it, so two cells baking at once cannot bind each other's
            // height field. Null when the world runs without ecology, which every
            // scatter node reads as "place exactly what Modules 1 and 2 placed".
            //
            // W-05: measured at the cell's centre, not its south corner, so a cell has
            // one latitude and the trees inside it do not each get their own - and so
            // that two neighbouring cells differ by exactly one cell's worth of
            // latitude rather than sharing an edge value.
            Ecology.EcoScatterContext ecology = EcologyForCell(
                o, NorthFractionOf(cellPos.z + cellSize * 0.5f, worldMin.z, fullWorldSize.z));

            // Stand-in goes up before the worker starts, so there is never a frame where
            // the chunk is neither previewed nor finished.
            ShowWireframe(o, c);

            // UC-T02-02: this counter tracks cells awaiting completion/commit, not real worker admissions.
            // The shared scheduler separately counts every superseded worker until its actual exit.
            if (!c.inFlight) activeWorkers++;
            c.inFlight = true;

            int myRun = ++c.runId;

            // T1: capture this cell's retained store on the MAIN thread. The worker builds
            // on a COPY of it and promotes that copy only if it stays the current run, so a
            // superseded worker writing its own copy can never corrupt the live store.
            System.Collections.Generic.Dictionary<string, RetainedProduct> retainedSeed = c.retained;

            GenerationSnapshot.Lease workerLease = snapshot.Acquire();
            c.task = scheduler.RunWorkerAsync(worldRun, Mathf.Max(1, o.maxConcurrentChunks), stop, () =>
            {
                TileData tile = null;
                bool published = false;
                UniverseCreator.Nodes.WorkerTrace.Set("dispatch cell " + cell + " res " + resolution + " run " + worldRun);
                try
                {
                    tile = new TileData(cell, rect, cellPos, cellSize3, settings.maxHeightMeters);
                    tile.AttachMemory(o.ProductMemory); // UC-T02-06: every concurrent cell uses the same world byte admission.
                    tile.AssignRun(worldRun);
                    tile.metrics = scheduler.Metrics.Capture(worldRun, g, settings, resolution); // UC-T02-09: effective chunk resolution accompanies the captured world profile.
                    tile.RetainGenerationInputs(snapshot);
                    tile.SetFullWorld(worldMin, fullWorldSize);
                    tile.ecology = ecology;

                    // Share this bake's whole-world drainage memo (Step 42) so the sea-
                    // level floor and any hydrology node solve the chunk-independent
                    // whole-world drainage once for the bake, not once per chunk.
                    tile.drainageCache = drainageCache;

                    // T1: forward unchanged nodes from the last bake's products. The copy is
                    // this worker's own, so no other (superseded) worker can write it.
                    System.Collections.Generic.Dictionary<string, RetainedProduct> mine =
                        retainedSeed != null
                            ? new System.Collections.Generic.Dictionary<string, RetainedProduct>(retainedSeed)
                            : new System.Collections.Generic.Dictionary<string, RetainedProduct>();
                    tile.retained = mine;

                    // ENG-1a: drop forwarded products for nodes deleted since the last bake, so
                    // the retained store stays bounded by the live graph instead of carrying a
                    // dead node's heightmap-sized product forward on every bake.
                    PruneRetainedToLiveNodes(mine, liveNodeIds);

                    UniverseCreator.Nodes.WorkerTrace.Set("evaluate cell " + cell + " res " + resolution);
                    GraphEvaluator evaluator = new GraphEvaluator(g);
                    evaluator.Evaluate(tile, stop);
                    UniverseCreator.Nodes.WorkerTrace.Set("publish cell " + cell);

                    // Only the current run may hand its heights over. A superseded run
                    // writing here would hand the pump a tile built against the graph as
                    // it was before the edit that superseded it.
                    // UC-T01-06: cancellation/drop shares this gate, preventing late published leases.
                    scheduler.TryPublish(worldRun, () =>
                    {
                        lock (c)
                        {
                            if (!stop.StopRequested && c.runId == myRun)
                            {
                                TileData previous = c.tile;
                                c.tile = tile;
                                DropRetainedProducts(c); // UC-T02-06: release superseded/deleted entries before retaining this accepted store.
                                tile.AcceptRetainedProducts(); // UC-T02-06: cancelled unpublished work never becomes retained residency.
                                c.retained = mine;   // promote this run's cache for the next bake
                                published = true;
                                if (previous != null) previous.ReleaseProductMemory();
                            }
                        }
                    });
                }
                catch (System.OperationCanceledException) { }
                catch (System.Exception ex)
                {
                    lock (c) if (c.runId == myRun && !stop.StopRequested) c.generationFailure = "Chunk " + cell + " generation failed: " + ex.Message; // UC-T09-03: obsolete workers cannot poison a replacement's readiness.
                    // UC fix: when the memory budget refuses work, say WHO holds the bytes so the cause is visible, not guessed.
                    string liveSet = ex.Message.Contains("UC-T02-06") ? "\n[UC memory live set] " + o.ProductMemory.DescribeLiveSet() : string.Empty;
                    Debug.LogError("Universe Creator: chunk " + cell + " generation failed - " + ex + liveSet);
                }
                finally
                {
                    if (!published && tile != null) tile.ReleaseProductMemory(); // UC-T02-06: transient graph products retire with their failed worker.
                    UniverseCreator.Nodes.WorkerTrace.Clear();
                }
            }, () =>
            {
                // UC-T02-02: queued cancellation and executed bodies both release inputs exactly once.
                workerLease.Dispose();
                if (c.runId == myRun) c.workerDone = true;
            }, c.demand); // UC-T02-08: global admission retains this cell's demand/age instead of flattening it to FIFO.
            if (!waitingAdmission.Contains(c)) waitingAdmission.Add(c);
        }

        // ENG-1a helpers -------------------------------------------------------
        //
        // The cross-bake retained cache (Chunk.retained) is keyed "nodeId:port" and copied
        // forward every bake (new Dictionary(seed)). Nothing pruned entries for nodes that were
        // deleted, so a long edit session leaked a heightmap-sized product per dead node per
        // loaded cell. These two keep it bounded by the LIVE graph.

        internal static System.Collections.Generic.HashSet<string> BuildLiveNodeIdSet(Graph graph)
        {
            System.Collections.Generic.HashSet<string> set =
                new System.Collections.Generic.HashSet<string>();
            if (graph == null || graph.nodes == null) return set;
            for (int i = 0; i < graph.nodes.Count; i++)
            {
                Generator n = graph.nodes[i];
                if (n != null && !string.IsNullOrEmpty(n.id)) set.Add(n.id);
            }
            return set;
        }

        // Removes retained entries whose node no longer exists. Keys are "nodeId:port"; a node id
        // is a GUID (no ':'), so the id is everything before the LAST ':'. An empty/null live set
        // means "cannot tell" (e.g. the single-tile path with no graph) - leave the store intact
        // rather than wrongly dropping everything.
        internal static void PruneRetainedToLiveNodes(
            System.Collections.Generic.Dictionary<string, RetainedProduct> retained,
            System.Collections.Generic.HashSet<string> liveNodeIds)
        {
            if (retained == null || retained.Count == 0) return;
            if (liveNodeIds == null || liveNodeIds.Count == 0) return;

            System.Collections.Generic.List<string> drop = null;
            foreach (System.Collections.Generic.KeyValuePair<string, RetainedProduct> kv in retained)
            {
                string key = kv.Key;
                int cut = key.LastIndexOf(':');
                string nodeId = cut > 0 ? key.Substring(0, cut) : key;
                if (!liveNodeIds.Contains(nodeId))
                {
                    if (drop == null) drop = new System.Collections.Generic.List<string>();
                    drop.Add(key);
                }
            }
            if (drop != null)
                for (int i = 0; i < drop.Count; i++) retained.Remove(drop[i]);
        }

        /// <summary>
        /// This cell's view of the current rebuild's ecology, resolving the rebuild-level
        /// snapshot on first use. Main thread only.
        /// </summary>
        /// <remarks>
        /// The tables inside the returned context are the shared ones - they are written
        /// once and read for the rest of the bake - while the sampler is this cell's
        /// alone. That split is the whole point of ForChunk: sharing the expensive part
        /// costs nothing, and sharing the sampler would score one cell's forest against
        /// another cell's mountains.
        ///
        /// The rebuild-level snapshot is resolved once and carries the world's authored
        /// latitude; northFraction01 is what turns it into this cell's latitude, in a
        /// world that spans latitude. (W-05)
        /// </remarks>
        private Ecology.EcoScatterContext EcologyForCell(UniverseCreatorObject o,
                                                         float northFraction01)
        {
            if (!bakeEcologyResolved)
            {
                bakeEcology = EcoScatterContextBuilder.BuildFor(o);
                bakeEcologyResolved = true;
            }

            return bakeEcology != null ? bakeEcology.ForChunk(northFraction01) : null;
        }

        /// <summary>
        /// Where a world Z sits between the world's south edge (0) and north edge (1).
        ///
        /// A degenerate world size returns the centre rather than dividing by zero: a
        /// zero-extent world has no north and no south, and 0.5 leaves it on its
        /// authored latitude, which is the only defensible answer. (W-05)
        /// </summary>
        private static float NorthFractionOf(float worldZ, float worldMinZ, float worldSizeZ)
        {
            if (worldSizeZ <= 0f) return 0.5f;
            return Mathf.Clamp01((worldZ - worldMinZ) / worldSizeZ);
        }

        // =====================================================================
        //  MAIN-THREAD APPLY
        // =====================================================================

        // UC-T02-04: a second bound keeps work finite even with a coarse platform clock.
        private const int MaxCommitStagesPerPump = 64;

        /// <summary>
        /// Advances detached terrain commits under the owner's measured soft time budget on the main thread.
        /// Native operations cannot be interrupted; CommitMetrics reports their actual overruns.
        /// </summary>
        /// <returns>True when a commit or settle stage advanced and the view should repaint.</returns>
        public bool PumpCompleted()
        {
            ReapTerrainMemory(); // UC-T02-06: also reap after the final upload, when there is no further commit stage.
            commitPumpStarted = Time.realtimeSinceStartupAsDouble;
            commitPumpSteps = 0;
            try
            {
                bool changed = PumpCompletedCore() || PumpVegetationAppearance(); // UC-T06-09: bounded colour work runs after outstanding geometry commits.
                changed = PumpTerrainResidency(Owner) || changed; // UC-T09-04: near restoration precedes display-only work under the same commit budget.
                changed = PumpFarTerrain(Owner) || changed;
                return RefreshReadinessPresentation(Owner) || changed; // UC-T09-03: completion/re-entry does not depend on camera movement.
            }
            finally
            {
                double milliseconds = (Time.realtimeSinceStartupAsDouble - commitPumpStarted) * 1000.0;
                commitMetrics.RecordPump(milliseconds);
                if (Owner != null) Owner.GenerationScheduler.Metrics.Capture(Owner.GenerationScheduler.CurrentRun)?.RecordPump(milliseconds);
            }
        }

        private bool PumpCompletedCore()
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return false;

            bool freed = false;
            bool wrote = false;
            bool firedAfterSettle = false;
#if UNITY_EDITOR
            if (!FinishArchiveCapture(o)) return false;
#endif

            // UC-T02-04: the same elapsed-time budget applies to Editor and runtime pumps.
            if (rescatterQueue.Count > 0 && !o.GenerationScheduler.IsCurrent(rescatterRun)) ClearPendingScatter(); // UC-T06-12: stale requests retire unpublished memory too.

            // T-VEGLAW read-only re-scatter drain. Runs ONLY when the generation side is
            // fully idle - no worker, no queue, no rebuild in flight - so it can never
            // starve a real bake of a pump, and a rebuild that starts mid-drain has
            // already cleared the queue (see RebuildAll). One cell per pump on the same
            // yield clock as an apply keeps the editor responsive (P-HANG). This path
            // touches scatter only: no SetHeights, no SetAlphamaps, no hydrology, no
            // stitch, and it deliberately does NOT arm the settle machinery below.
            // settlePhase == 0 is part of the idle test on purpose: a settle still moves
            // the surface (carve fold-in, beach reconcile), and a read-only re-scatter
            // must read the FINAL ground, so it waits for the settle to finish first.
            if (rescatterQueue.Count > 0 && activeWorkers == 0 && pending.Count == 0
                && !IsRebuildingAll && setupDepth == 0 && settlePhase == 0)
            {
                Chunk rc = rescatterQueue[0];
                rescatterQueue.RemoveAt(0);
                if (rc != null && rc.go != null && rc.go.activeSelf && rc.retainedScatter != null)
                {
                    double started = Time.realtimeSinceStartupAsDouble;
                    RescatterChunk(o, rc);
                    RecordCommitStep(o, new ChunkCommitStep(ChunkCommitStage.Rescatter), started);
                    return true;   // scatter changed - repaint; nothing else this pump.
                }
                if (rc?.pendingGraphScatter != null) { rc.pendingGraphScatter.Dispose(); rc.pendingGraphScatter = null; } // UC-T06-12: parked requests never replace accepted placement.
                // A cell that went inactive or lost its payload since it was queued is
                // just dropped; fall through so an otherwise-idle pump still returns
                // cleanly rather than spinning on a dead entry.
            }

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (!c.workerDone || c.applied) continue;

                // Stop handing out work for this pump once the budget is spent, but keep
                // the loop cheap - the remaining cells stay flagged and land next pump.
                if (CommitBudgetSpent(o)) break;

                // UC-T02-04: stale output retires without uploading; current output keeps its commit lease across yields.
                bool willWrite = c.tile != null && o.GenerationScheduler.IsCurrent(c.tile.RunId)
                    && (c.stop == null || !c.stop.StopRequested); // UC-T02-01: validate again at native commit, not just worker completion.
                if (willWrite)
                {
#if UNITY_EDITOR
                    if (c.commitPrerequisite != null && !c.commitPrerequisite.IsCompleted) continue;
#endif
                    // UC-T02-04: keep the cell's commit slot and snapshot until its last stage, including failures.
                    try
                    {
                        if (c.commit == null) c.commit = StageChunk(o, c).GetEnumerator();
                        bool advanced = true;
                        while (!CommitBudgetSpent(o) && (advanced = AdvanceCommit(o, c)))
                        {
                            wrote = true;
#if UNITY_EDITOR
                            if (c.commitPrerequisite != null && !c.commitPrerequisite.IsCompleted) break;
#endif
                        }
                        if (advanced) continue;
                    }
                    catch (System.Exception ex)
                    {
                        c.generationFailure = "Chunk " + c.cell + " publication failed: " + ex.Message; // UC-T09-03: rollback keeps safe old collision, but does not claim the requested revision completed.
                        DisposeCommit(c);
                        if (c.tile != null) c.tile.ReleaseProductMemory();
                        c.tile = null;
                        c.inFlight = false; c.applied = true;
                        activeWorkers = Mathf.Max(0, activeWorkers - 1);
                        HideWireframe(c);
                        throw;
                    }
                }

                // UC-T02-02: retire this cell's commit slot; the scheduler already released its real worker admission.
                activeWorkers = Mathf.Max(0, activeWorkers - 1);
                c.inFlight = false;
                c.applied = true;
                freed = true;

                // Failed or superseded work must retire its preview with the tile.
                if (!willWrite)
                {
                    DisposeCommit(c);
                    if (c.tile != null) c.tile.ReleaseProductMemory();
                    c.tile = null;
                    HideWireframe(c);
                    continue;
                }

                DisposeCommit(c);
                if (c.tile != null) c.tile.ReleaseProductMemory(); // UC-T02-06: StageChunk transferred accepted output pins before retirement.
                c.tile = null;
                DropRetainedProducts(c); // GWTS D28: a committed chunk keeps only its accepted native terrain; the warm-rebuild graph cache is re-derived on demand so 16 km builds no longer accumulate ~30 MiB per chunk.
                HideWireframe(c); // Task 37: a warm rebuild can complete without a visibility transition.
                wrote = true;
#if UNITY_EDITOR
                // Keep the native surface pinned while the writer owns its detached capture.
                // Existing scheduler overlap can generate ahead without admitting another capture.
                if (TryStartArchiveCapture(o, c)) break;
#endif
            }

            // UC climate restore: cold restoration may finish its prerequisite before any chunk owns a worker slot.
            if (freed || (pending.Count > 0 && bakeClimatePreparation != null && bakeClimatePreparation.IsCompleted)) PumpQueue(o);
#if UNITY_EDITOR
            if (archiveCaptureWrite != null) return wrote;
#endif

            // UC-T02-04: local stitching belongs to the measured final publication; full-grid settle remains below.

            // The map traces the surface, so it is stale until the last chunk lands.
            // Refreshing once the queue drains costs one line mesh per settle instead
            // of one per chunk.
            // setupDepth keeps a rebuild that is still allocating cells from being read
            // as settled. Its queue is legitimately empty at that point, and treating
            // that as "done" both closed the progress item early and ran the settle
            // stitch against a grid whose bakes had not been dispatched yet.
            // SELF-HEAL. inFlight is the truth - a cell either owns a worker slot or it
            // does not - so the running counter can be reconciled against it instead of
            // being trusted. They agree in every ordinary pump; the clamp only matters if
            // some future path increments without a matching reclaim, and it turns what
            // used to be a permanent freeze (the settle never starting, so the ocean and
            // lakes never placing) into a single wasted pump.
            int claimed = 0;
            for (int i = 0; i < pool.Count; i++)
                if (pool[i].inFlight) claimed++;
            if (activeWorkers > claimed) activeWorkers = claimed;

            bool drained = activeWorkers == 0 && pending.Count == 0 && setupDepth == 0;
            bool advancedSettle = false;

            // UC climate restore: a drained failed queue is not accepted ground. Never stitch/carve/fire hydrology on it.
            if (drained && bakeInputFailure != null) return wrote; // UC climate restore: an empty failed initial pool is not a successful bake either.
            if (drained)
                foreach (var chunk in pool)
                    if (chunk.resident && chunk.generationFailure != null)
                    {
#if UNITY_EDITOR
                        RetireArchiveCapture();
#endif
                        pendingAfterSettle.Clear(); settlePhase = 0; settleStitchPending = false;
                        settleWaterOrder = null; settleWaterIndex = 0; IsRebuildingAll = false;
                        return wrote;
                    }

            // UC-T02-01: an obsolete bake may retire workers, but may not stitch, carve or fire completion hooks.
            if (bakeRun.IsAssigned && !o.GenerationScheduler.IsCurrent(bakeRun))
            {
#if UNITY_EDITOR
                RetireArchiveCapture();
#endif
                pending.Clear();
                pendingAfterSettle.Clear();
                settlePhase = 0;
                settleWaterOrder = null; settleWaterIndex = 0; // UC-T04-07: obsolete completion retires its borrowed water plan.
                settleStitchPending = false;
                IsRebuildingAll = false;
                return wrote;
            }

            if (!drained)
            {
                // Something is still in flight, so the grid is not final yet and owes
                // itself a settle stitch whenever it does drain. A bake re-entering also
                // cancels any settle already in progress - the ground it will change must
                // be re-stitched and re-fitted from the top, not half-settled against the
                // grid as it was a phase ago.
                settleStitchPending = true;
                settlePhase = 0;
                settleWaterOrder = null; settleWaterIndex = 0; // UC-T04-07: new in-flight terrain invalidates an earlier water plan.
            }
            else
            {
                // The queue has drained. Begin the settle only when real work landed this
                // drain (or a stitch is owed) - an idle edit-mode pump drains every tick,
                // and starting a settle on each would re-solve every river against ground
                // that has not moved. Once begun, the phases run to completion across the
                // following pumps regardless of those idle drains.
                if (settlePhase == 0 && (wrote || freed || settleStitchPending))
                {
                    readinessFailure = null; // UC-T09-03: a new real settlement retries prior water failures; an idle poll never does.
                    settlePhase = SettlePhaseStitch;
                    settleWaterOrder = null; settleWaterIndex = 0; // UC-T04-07: a new accepted terrain settle needs fresh water witnesses.
                }

                // UC-T02-04: do not append an unmeasured settle to an exhausted upload pump.
                if (CommitBudgetSpent(o)) return wrote;
                double settleStarted = Time.realtimeSinceStartupAsDouble;

                // ONE phase per pump. Each is a bounded piece of the old single blocking
                // settle, so the view repaints and the progress bar advances 96 -> 100
                // between them instead of freezing while the whole finishing pass runs.
                switch (settlePhase)
                {
                    case SettlePhaseStitch:
                        // SETTLE STITCH. The per-apply stitch welds a cell against whatever
                        // had landed then, and ApplyChunk overwrites the whole heightfield
                        // including edge rows a neighbour already averaged - so the last
                        // cell can undo an earlier weld, and a superseded run retires
                        // without stitching at all. One pass now that every cell holds its
                        // final heights is the weld that sticks (the Rebuild Cells button
                        // by hand). Unconditional: reaching this phase already means a
                        // settle is owed.
#if UNITY_EDITOR
                        if (archiveCapture != null)
                        {
                            if (!PumpArchiveSeams(o)) return wrote;
                        }
                        else
#endif
                        {
                            StitchGrid();
                        }
                        settleStitchPending = false;
                        settlePhase = SettlePhaseSliceMap;
                        advancedSettle = true;
                        break;

                    case SettlePhaseSliceMap:
                        RefreshSliceMap();
                        settlePhase = SettlePhaseCarvers;
                        advancedSettle = true;
                        break;

                    case SettlePhaseCarvers:
                        // Water re-fits to the ground that just landed. Hoisted into its
                        // own pump because it re-solves every river course and re-cuts the
                        // chunks they cross - the single heaviest piece of the settle, and
                        // the one that made the 96% freeze last as long as it did.
                        SettleCarvers(o);
                        settlePhase = SettlePhaseAfter;
                        advancedSettle = true;
                        break;

                    case SettlePhaseAfter:
                        IsRebuildingAll = false;
                        GenerationRunId settlingRun = bakeRun;
                        // UC repair 37: callbacks may start a new bake before this pump returns.
                        bool StillSettling() => this != null && o != null && bakeRun.Equals(settlingRun) &&
                            (!settlingRun.IsAssigned || o.GenerationScheduler.IsCurrent(settlingRun));

#if UNITY_EDITOR
                        if (!PumpArchiveWaterStep(o)) return wrote || advancedSettle;
#endif
                        // The world has settled - every cell holds its final heights. Fire
                        // the finish the regenerate path armed for this moment (the
                        // hydrology spawn, which must read the real surface), but ONE step
                        // per pump (freeze Fix A) - the spawn, the carve fold-in and the
                        // sea-level re-bake are each their own step, so the view repaints
                        // between them instead of freezing for the whole finish. Dequeued
                        // BEFORE the call so a rebuild a step triggers arms the next finish
                        // cleanly. The steps carve synchronously (ReapplyCarves), which
                        // does not touch the worker queue, so they cannot re-enter this
                        // drain. The phase HOLDS until the queue empties.
                        if (pendingAfterSettle.Count > 0)
                        {
                            System.Action step = pendingAfterSettle.Dequeue();
                            try { step(); }
                            catch (System.Exception ex) { readinessFailure = "After-settle dependency failed: " + ex.Message; throw; } // UC-T09-03: a dequeued failed callback cannot release readiness next pump.
                            firedAfterSettle = true;
                            advancedSettle = true;
                            if (!StillSettling()) return true;
#if UNITY_EDITOR
                            if (archiveCapture?.WaterStep != null) break;
#endif
                            // Stay in SettlePhaseAfter: the next pump runs the next step.
                            if (pendingAfterSettle.Count > 0) break;
                        }

                        // UC-T04-07: include read-only bodies absent from the carve registry,
                        // keep receiver order and yield between native surface publications.
                        if (settleWaterOrder == null)
                        {
                            var owned = new List<UCWaterBody>();
                            foreach (var body in o.GetComponentsInChildren<UCWaterBody>(true))
                                if (body != null && body.enabled && body.CarveWorld == o) owned.Add(body);
                            settleWaterOrder = UCWaterBody.GetWaterRebuildOrder(owned.ToArray()); settleWaterIndex = 0;
                        }
                        if (settleWaterIndex < settleWaterOrder.Length)
                        {
                            var body = settleWaterOrder[settleWaterIndex++];
                            if (body != null && body.enabled && body.CarveWorld == o)
                            {
                                try
                                {
#if UNITY_EDITOR
                                    // UC repair 37: a final refresh must keep the same ground source
                                    // as the build, even when some cells have no native TerrainData.
                                    if (body.shape != UCWaterBody.ShapeMode.RiverSpline &&
                                        TryGetArchiveSettlementBounds(out _))
                                        StartArchiveWaterStep(() => body.RebuildArchivedLevelBodyAsync(this, rebuildDig: false));
                                    else
#endif
                                        body.RefreshOrderedWaterSurface();
                                }
                                catch (System.Exception ex) { readinessFailure = "Water surface failed on '" + body.name + "': " + ex.Message; throw; } // UC-T09-03: preserve the existing error path and hold presentation after retirement.
                            }
                            advancedSettle = true; break;
                        }

                        // PLG-4: the world has fully settled - fire the end-of-bake and
                        // world-data-ready hooks ONCE for this bake (idle edit-mode drains and
                        // later re-cut settles do not re-fire; the next RebuildAll re-arms via
                        // bakeNodesPrimed/bakeEndHooksFired). The context's height sampler now
                        // reads the final surface. Empty when no plugin is enabled.
                        if (bakeNodesPrimed && !bakeEndHooksFired)
                        {
                            bakeEndHooksFired = true;
                            UniverseCreator.PluginContract.UCPluginContext endCtx =
                                bakePluginCtx ?? BuildPluginContext(o);
                            UniverseCreator.Plugins.UCPluginBakeBridge.FireBakeEnd(endCtx);
                            if (!StillSettling()) return true;
                            UniverseCreator.Plugins.UCPluginBakeBridge.FireWorldDataReady(endCtx);
                            if (!StillSettling()) return true;
                        }

#if UNITY_EDITOR
                        // UC repair 37: hooks can change accepted ground just like the water callbacks.
                        if (archiveCapture != null && !PumpArchiveSurfaceRefresh(o)) return wrote || firedAfterSettle || advancedSettle;
#endif

                        settlePhase = 0;   // settle complete - queue drained
                        settleWaterOrder = null; settleWaterIndex = 0; // UC-T04-07: release borrowed scene references at retirement.
                        advancedSettle = true;
                        break;
                }
                if (advancedSettle) RecordCommitStep(o, new ChunkCommitStep(ChunkCommitStage.Settle), settleStarted);
            }

            // Reported so the edit-mode driver can repaint the Scene view. Writing
            // TerrainData does not itself mark the view dirty, so without a repaint a
            // finished chunk can sit invisible until something else happens to redraw
            // it - which reads as the graph edit having done nothing - C-14. The
            // after-settle callback carves new water into the terrain, so it needs the
            // same repaint or the freshly spawned lakes/rivers would not show until a
            // later nudge. advancedSettle keeps the pump reporting work while it steps
            // through the finishing phases, so the driver keeps ticking and repainting
            // until the settle is genuinely complete.
            return wrote || firedAfterSettle || advancedSettle;
        }

        /// <summary>
        /// Tells every carver in this world that the terrain under it has settled, and
        /// re-cuts once if any of them moved.
        /// </summary>
        /// <remarks>
        /// This is the automatic half of the water/procedural contract. The dig itself
        /// is already safe without it - ApplyOutputs folds every registered carve into
        /// each chunk as it is written, so a regeneration cannot erase a channel. What
        /// this adds is placement: a river whose valley has just moved re-fits its
        /// course to the new ground rather than staying where the old valley was.
        ///
        /// Each carver decides for itself whether it moves (see OnTerrainSettled), and
        /// the re-cut is hoisted out of the loop because ReapplyCarves rewrites whole
        /// chunks - doing it per body would rewrite the same chunk once per river.
        /// </remarks>
        private void SettleCarvers(UniverseCreatorObject o)
        {
            // U-3: bring the tunnel/portal holes into line with the CutOpening requests FIRST, above the water-carver
            // early-out below -- a tunnel is not a water body, so a world with roads but no rivers must still get its
            // holes cut and its withdrawn ones filled. This works the holes map and the shells only, so it stands apart
            // from the height re-cut the `moved` flag drives and deliberately does not feed it.
            ReconcileTunnelOpenings(ShapeRequests);

            List<IUCTerrainCarver> carvers = WaterCarveRegistry.For(o);
            if (carvers.Count == 0)
            {
                return;
            }

            bool moved = false;

            // A dam request raises and clips the level body it impounds. Reconcile that first,
            // before the river re-fit below, so a reservoir whose level just changed has already
            // re-dug its basin when the single ReapplyCarves at the end re-derives the terrain it
            // sits in. Reversible: a body no longer matched by any request is released here and
            // rebuilt to its authored self. The count folds into the same "something moved" flag.
            if (DamReservoirReconciler.Reconcile(ShapeRequests, carvers) > 0) moved = true;

            for (int i = 0; i < carvers.Count; i++)
            {
                UCWaterBody body = carvers[i] as UCWaterBody;
                if (body == null) continue;

                bool refitted;
                try
                {
                    refitted = body.OnTerrainSettled();
                }
                catch (System.Exception e)
                {
                    readinessFailure = "Water re-fit failed on '" + body.name + "': " + e.Message; // UC-T09-03: logged failure cannot be certified as coherent output.
                    // A malformed spline must not take the whole pump down with it, or
                    // one bad river stops every chunk in the world from finishing.
                    Debug.LogError("Universe Creator: water re-fit failed on '" +
                                   body.name + "'. " + e.Message, body);
                    continue;
                }

                if (!refitted) continue;

                moved = true;

                // The channel moved, so the surface sitting on it has to move with it.
                // Both read the same solved course, so this is a mesh rebuild and not a
                // second solve.
                body.RebuildSurface();
            }

            if (moved) ReapplySettledCarves();

        }

        // UC-T02-04: this indivisible publication runs only after detached uploads and height synchronization finish.
        private void ApplyChunk(UniverseCreatorObject o, Chunk c, TerrainData prepared, float[,] pristineHeights,
            OutputBag retainedScatter, bool preserveSurface)
        {
            if (c.terrain == null) return;
            if (c.tile == null || !o.GenerationScheduler.IsCurrent(c.tile.RunId)) return; // UC-T02-01: final publication boundary.

            bool firstSurface = c.data == null;
            c.data = prepared;
            c.restoredAcceptedData = null; // UC Scene/Play repair: publication supersedes the saved native identity; rollback restores it.

            c.terrain.terrainData = c.data;
            TerrainCollider col = c.go.GetComponent<TerrainCollider>();

            bool wantCollider = WantsChunkCollision(o, c, o.ShouldRenderWholeWorld());
            if (col != null)
            {
                col.terrainData = c.data;
                col.enabled = wantCollider;

                // Friction/bounce for the terrain surface. Unity's default is
                // slippery enough that vehicles slide on mild slopes.
                col.sharedMaterial = o.terrainPhysicsMaterial;
            }

            // UC-T02-04: preparation kept this snapshot private until the native replacement was ready.
            c.graphHeights = pristineHeights;
            c.bakedThisSession = true;

            // UC-T02-04: publish edges only after the dependent-content operations below succeed.

            // Phase 4: this cell was already flushed inside ApplyOutputs (SyncHeightmap),
            // so it is drawn and collidable immediately. StitchGrid at settle time flushes
            // again - that pass is NOT redundant: it re-applies after SetNeighbors so the
            // seam welds between neighbours take. (T5-verified: two purposeful flushes, an
            // immediate per-cell one and a final seam-corrected one, not a stray double.)

#if UNITY_EDITOR
            if (c.terrain != null) UnityEditor.EditorUtility.SetDirty(c.terrain);
            if (c.data != null) UnityEditor.EditorUtility.SetDirty(c.data);
#endif

            // Only the visibility invariants. Pushing the full settings block here
            // would revert a hand edit every time the cell regenerated, which for a
            // streaming LOD cell is constantly.
            if (firstSurface)
            {
                // UC repair 37: the first graph commit now owns initial settings, including native grass wind.
                TerrainBuilder.ConfigureTerrain(c.terrain, o);
                if (c.presentationParked) c.savedDrawFoliage = o.drawTreesAndFoliage;
            }
            else TerrainBuilder.EnsureRenderable(c.terrain, o);

            // Fidelity for this cell. The LOD mechanism is now the acuity pixel-error
            // budget (L-49/L-50), not resolution: every cell keeps the same
            // heightmapResolution (SetNeighbors rejects any mismatch) and distance is
            // expressed as tolerated screen-space error instead. Changing it is free - no
            // re-bake, no reallocation, and no seam to repair - so a cell can change ring
            // every frame without cost.
            ApplyDensity(o, c);

            // UC-T08-15: native storage rounds the upload; capture must compare against what Unity actually retained.
            c.appliedHeights = c.data.GetHeights(0, 0, c.resolution, c.resolution);

            if (preserveSurface)
            {
                // UC-T09-04: border replacement retains existing native and scene placement ownership.
                SeamWelder.Capture(c.appliedHeights, c.edges);
                return; // Archive settlement completes the seams after all candidate cells are captured.
            }

            // UC-T06-12: terrain staging retains accepted scatter until its dependent-content publication succeeds.
            int scatterOwner = ScatterOwnerOf(c);
            UCVegetationSystemManager veg = EnsureVegetationManager();

            // Time the apply so the diagnostics panel can show what a rescatter costs
            // (V-52). Wall clock around the actual main-thread work is the only honest
            // figure - the registry times nothing itself, on purpose. Reported per
            // apply and replaced each time, the same grain as the missing-channel
            // report below.
            // Where spawned props hang in the hierarchy. Per cell by default, which is
            // what lets a cell parking itself take its props with it (V-56). The opt-in
            // escape hatch parents them under the vegetation manager instead - honoured
            // here, at the one place the parent is chosen, so the default path passes the
            // exact same Transform it always did and Apply's signature does not move. The
            // UC-T06-12: SetChunkLive also parks manager-parented renderers and colliders by their exact owner list.
            Transform scatterParent = c.go != null ? c.go.transform : null;
            if (veg != null && veg.parentUnderVegetationSystem) scatterParent = veg.transform;

            double scatterT0 = Time.realtimeSinceStartupAsDouble;
            c.pendingScatterCommit?.Dispose();
            c.pendingScatterCommit = ScatterApplier.PrepareReplacement(c.terrain, c.data, c.tile.outputs, o.scatterLibrary,
                                 scatterParent,
                                 o.enableGPUInstancing ? Instancing() : null,
                                 scatterOwner, veg,
                                 c.scatterObjects);
            c.scatterGroundDirty = false; // UC-T06-07: initial placement already uses the staged final terrain.
            if (veg != null)
                veg.ReportBuildMilliseconds(
                    (float)((Time.realtimeSinceStartupAsDouble - scatterT0) * 1000.0));

            // UC repair 30 / T-VEGLAW: retain the admitted scatter slice for library edits.
            // StageChunk keeps its readback/slice reservation on success; upload-only maps retire with c.tile.
            c.retainedScatter = retainedScatter;

            // Reconcile the registry's live flag against what the cell actually is.
            // A cell can be parked by the streaming pass between the moment its heights
            // were dispatched to a worker and the moment they land here, and Apply above
            // does not know that - it opens a registry entry either way. Without this,
            // an out-of-window cell would report its instances as drawing. SetChunkLive
            // owns the flag, so the reconciliation goes through it rather than calling
            // Suspend directly, and it is idempotent when nothing changed. (V-58)
            //
            // 4i.11-streaming #3 (reveal-gate): this is ALSO the reveal moment. The
            // streaming sweep only re-runs when the focus cell or a band changes, so a
            // window-edge bake landing under a stationary player would otherwise stay
            // hidden until they moved - a hole, not a feature. The cell just got its
            // surface (appliedHeights above), so the gate's readiness condition is now
            // true and "should it be visible?" collapses to "is it inside the loaded
            // window?" - exactly the parked-question SetChunkLive was already answering
            // here. The whole-world guard matters: edit mode runs ApplyChunk on every
            // cell with the world fully up, and the sweep's visibility decision must
            // not be second-guessed on the apply path.
            // UC-T02-04: reveal is deferred until wind, tunnel holes and shell work below is complete.

            // Hand the registry what this cell's graph failed to supply, so the
            // inspector's validation panel can name it (V-51). Read here rather than
            // inside the bake because this is the first main-thread moment the mask
            // exists, and a serialized field would outlive the graph that produced it.
            //
            // The sampler is per chunk and the mask is a property of the graph, so any
            // landed cell answers the question. Gated on IsBound: an unbound sampler
            // has an empty mask that means "never asked", not "nothing missing", and
            // reporting it would show a clean bill of health for a graph with no
            // ecology wired at all.
            if (veg != null && c.tile != null && c.tile.ecology != null &&
                c.tile.ecology.sampler != null && c.tile.ecology.sampler.IsBound)
            {
                veg.ReportMissingChannels(c.tile.ecology.sampler.MissingOutputs);
            }

            // No water step here. Water is not per-chunk any more: a lake that
            // straddles four cells is one UCWaterBody with one surface and one volume,
            // owned by the world's WaterSystem, and it re-fits itself to the ground in
            // SettleCarvers above once every cell has landed. What used to be here
            // built a throwaway slab per chunk per body, which is how a single lake
            // became four rectangles that did not line up.

            // Wind. Uploads whatever Wind Output baked for this cell, which is the
            // step that makes the sway maps visible instead of merely correct.
            ApplyWind(c);

            // Re-stamp tunnels last. A regeneration rewrites the holes map from the
            // graph, so without this every re-run would fill the tunnels back in.
            if (carves.Count > 0 || c.hasCarves) StampCarves(c);

            // The shells over this chunk now sit against a new heightfield, so their
            // wall tops no longer meet the surface. Mark them for rebuild.
            MarkShellsDirtyOver(ChunkWorldBounds(c));
            RebuildDirtyShells();

            SeamWelder.Capture(c.tile.outputs.heightmap, c.edges);
            ReweldNeighbours(c);
            // UC-T09-03: StageChunk reveals only after channel/scatter publication accepts;
            // a failed callback must never expose the candidate or remove its stand-in.
        }

        // =====================================================================
        //  WIND
        // =====================================================================

        // The world's wind manager, found once and cached. Null is a legitimate
        // state: a world whose graph has no wind branch never creates one.
        private UCWindManager windManager;

        /// <summary>
        /// Pushes this chunk's baked sway maps into the world's wind manager.
        ///
        /// Sway describes shelter - the lee of a ridge, the inside of a wood - and
        /// the graph bakes it per chunk, but the shader reads one global texture.
        /// So each chunk composites into its own rectangle of that texture rather
        /// than replacing it, which is what SetSwayRegion is for.
        ///
        /// A graph with no Wind Output leaves the arrays null and this returns
        /// immediately, having created nothing. That matters: worlds that predate
        /// the wind system must keep behaving exactly as they did.
        /// </summary>
        private void ApplyWind(Chunk c)
        {
            if (c == null || c.tile == null) return;

            OutputBag bag = c.tile.outputs;
            if (bag == null || bag.windSwayAmplitude == null) return;
            if (bag.windSwaySize.x < 2 || bag.windSwaySize.y < 2) return;

            UniverseCreatorObject o = Owner;
            if (o == null) return;

            UCWindManager wind = EnsureWindManager();
            if (wind == null) return;

            // The chunk's own rectangle, falling back to the cell's footprint when
            // Wind Output did not record one - an older graph, or a bake that ran
            // before SetFullWorld was called.
            Vector2 regionMin = bag.windSwayWorldMin;
            Vector2 regionSize = bag.windSwayWorldSize;

            if (regionSize.x <= 1e-3f || regionSize.y <= 1e-3f)
            {
                float cell = o.GetChunkSize();
                Vector3 min = o.GetTerrainGrid().CellCorner(c.cell);
                regionMin = new Vector2(min.x, min.z);
                regionSize = new Vector2(cell, cell);
            }

            Vector3 worldMin3 = WorldMinCorner(o);
            Vector3 worldSize3 = o.GetWorldSize();

            wind.SetSwayRegion(bag.windSwayAmplitude, bag.windSwayPhase,
                               bag.windSwaySize.x, bag.windSwaySize.y,
                               regionMin, regionSize,
                               new Vector2(worldMin3.x, worldMin3.z),
                               new Vector2(worldSize3.x, worldSize3.z));
        }

        /// <summary>
        /// Finds the world's wind manager, or makes one. Created on the world root
        /// and not on a child, so a user who wants to tune the wind finds it on the
        /// object they already have selected instead of hunting through the pool.
        ///
        /// Not hidden and not DontSave: unlike the generated meshes and textures,
        /// this is a settings component the user is meant to see, edit and keep.
        /// </summary>
        private UCWindManager EnsureWindManager()
        {
            if (windManager != null) return windManager;

            UniverseCreatorObject o = Owner;
            if (o == null) return null;

            // A Weather System Manager, when one exists, is the owner of wind: it
            // adopts an existing manager rather than creating a second one, and it
            // is where the wind settings are edited from. Keep that contract - this
            // fallback only fires for a world built before the manager existed.
            UCWeatherSystemManager weather = o.GetComponentInChildren<UCWeatherSystemManager>(true);
            if (weather != null)
            {
                windManager = weather.EnsureWind();
                if (windManager != null) return windManager;
            }

            windManager = o.GetComponentInChildren<UCWindManager>(true);
            if (windManager != null) return windManager;

            windManager = o.gameObject.AddComponent<UCWindManager>();
            return windManager;
        }


        // =====================================================================
        //  VEGETATION
        // =====================================================================

        // The world's vegetation manager, found once and cached. Null is a legitimate
        // state and stays one: a world with no vegetation manager scatters with
        // pre-Module-3 behaviour.
        private UCVegetationSystemManager vegetationManager;

        /// <summary>
        /// Finds the world's vegetation manager, or returns null. (V-54)
        ///
        /// Cached exactly like the wind manager above, and for the same reason: the
        /// lookup walks the hierarchy, the answer is a world fact that cannot differ
        /// from one cell to the next, and this is called every time a cell lands. The
        /// applier used to do this walk itself once per chunk; it now takes the result
        /// as a parameter, so there is one lookup per world instead of one per cell and
        /// exactly one place that knows where the manager lives.
        ///
        /// UNLIKE EnsureWindManager, THIS CREATES NOTHING. Wind has to exist for a
        /// shader to sample, so that one adds a component as a last resort. Vegetation
        /// does not: a world built before Module 3 has no vegetation manager and must
        /// keep scattering exactly as it did, and silently adding a component on the
        /// first regeneration would change every one of those worlds without asking.
        /// The manager is added by the user, or by the setup that builds the hierarchy.
        ///
        /// A null cache keeps searching rather than latching, so a manager added after
        /// the first cell has landed is picked up on the next one. A destroyed manager
        /// compares equal to null and is re-resolved the same way.
        /// </summary>
        private UCVegetationSystemManager EnsureVegetationManager()
        {
            if (vegetationManager != null) return vegetationManager;

            UniverseCreatorObject o = Owner;
            if (o == null) return null;

            vegetationManager = o.GetComponentInChildren<UCVegetationSystemManager>(true);
            return vegetationManager;
        }

        /// <summary>
        /// The identity a chunk is known by outside this manager: its GPU instancing
        /// owner and its vegetation registry key, which are deliberately the same
        /// number. Derived in one place so a release and an apply cannot disagree
        /// about which chunk they mean. (V-58)
        ///
        /// UC-T06-12: a nonreused process token avoids world/cell/entity hash collisions.
        /// Chunk publication owns its world/region/revision; recycling first retires
        /// that accepted resource set. Zero for a chunk with no object.
        /// </summary>
        private static int nextScatterResourceOwner = int.MinValue; // UC-T06-12: process-local tokens are never hashes of cells/world names.
        private static int ScatterOwnerOf(Chunk c)
        {
            if (c == null || c.go == null) return 0;
            if (c.scatterResourceOwner == 0)
            {
                if (nextScatterResourceOwner == -1) throw new System.InvalidOperationException("Scatter owner token space exhausted.");
                c.scatterResourceOwner = nextScatterResourceOwner++;
            }
            return c.scatterResourceOwner;
        }

        /// <summary>
        /// Activates or parks a cell, and tells the vegetation registry which it was.
        /// THE ONLY PLACE A CHUNK'S OBJECT IS ACTIVATED OR DEACTIVATED. (V-58)
        ///
        /// WHY THIS IS A CHOKE POINT AND NOT A CALL BESIDE EACH SetActive
        /// -------------------------------------------------------------
        /// Six places used to flip a cell: two in EnsurePool as a shrunk grid parks its
        /// surplus, one in HandleStreaming as the window moves, two in ApplyStreamWindow
        /// as the mode decides what is resident, and the mode switch itself. A registry
        /// call written next to each of them would be correct on the day it was written
        /// and wrong the first time a seventh appeared, and the symptom would be a
        /// diagnostics panel that slowly disagrees with the world - the least debuggable
        /// kind of wrong. With one door, the invariant is structural: a cell cannot
        /// change liveness without the registry hearing about it.
        ///
        /// The registry is SUSPENDED rather than released, because this manager destroys
        /// nothing. A parked cell keeps its TerrainData, its trees and its props; what
        /// it stops doing is drawing, colliding and batching. See SuspendChunk.
        ///
        /// The registry is told even when activeSelf already matches, and that is not
        /// waste: EnsurePool activates every live index unconditionally on a rebuild,
        /// and a cell that was parked by a previous smaller grid needs its tallies back
        /// whether or not its object needed touching. Suspend and Resume are both
        /// idempotent, so the redundant calls cost a dictionary lookup and a branch.
        /// </summary>
        private void SetChunkLive(Chunk c, bool live)
        {
            if (c == null || c.go == null) return;
            if (!live) DropRetainedProducts(c); // UC-T02-06: parked cells release eligible graph cache residency; accepted terrain remains explicitly pinned.

            if (c.go.activeSelf != live) c.go.SetActive(live);

            // UC-T09-03: water reads active native terrains. Withhold drawing/owned scatter, not accepted collision or ground sampling.
            var world = Owner;
            // UC Scene/Play repair: one policy owns independent visual/collision radii and dependent settlement.
            if (world != null) UpdateChunkCollision(world, c, live);
            bool present = CanPresentChunk(world, c, live);
            if (!present && !c.presentationParked)
            {
                if (c.terrain != null) { c.savedDrawHeightmap = c.terrain.drawHeightmap; c.savedDrawFoliage = c.terrain.drawTreesAndFoliage; }
                c.presentationParked = true;
            }
            else if (present && c.presentationParked)
            {
                if (c.terrain != null) { c.terrain.drawHeightmap = c.savedDrawHeightmap; c.terrain.drawTreesAndFoliage = c.savedDrawFoliage; }
                c.presentationParked = false;
            }
            if (c.presentationParked && c.terrain != null)
            {
                c.terrain.drawHeightmap = c.savedDrawHeightmap && CanPresentGround(world, c, live);
                c.terrain.drawTreesAndFoliage = false;
            }

            // UC-T06-12: hierarchy parenting cannot exempt owned resources; preserve intentional inactive prefab states.
            foreach (var instance in c.scatterObjects)
            {
                if (instance == null) continue;
                if (!c.scatterOwnership.TryGetValue(instance, out var tag))
                { tag = instance.GetComponent<UCScatterRegionResource>(); c.scatterOwnership.Add(instance, tag); }
                if (tag != null) { tag.SetLive(present); continue; } // UC-T06-12: saved parking state survives re-adoption; legacy resources use the retained flag map below.
                if (!present)
                {
                    if (!c.scatterParkedStates.ContainsKey(instance)) c.scatterParkedStates.Add(instance, instance.activeSelf);
                    instance.SetActive(false);
                }
                else if (c.scatterParkedStates.TryGetValue(instance, out bool wasActive)) instance.SetActive(wasActive);
            }
            if (present) c.scatterParkedStates.Clear();
            int owner = ScatterOwnerOf(c);
            if (instancing != null) instancing.SetOwnerLive(owner, present);

            UCVegetationSystemManager veg = EnsureVegetationManager();
            if (veg == null) return;

            if (present) veg.ResumeChunk(owner);
            else veg.SuspendChunk(owner);
        }


        // =====================================================================
        //  TUNNEL CARVING  (reached via the plugin CutOpening shape path)
        // =====================================================================

        /// <summary>
        /// Cuts a tunnel opening through the terrain and seals it with generated
        /// geometry. Called automatically when a tunnel prefab is placed on a road -
        /// the user never paints holes by hand.
        ///
        /// Three things happen, and all three are required for the opening to be
        /// usable rather than just visible:
        ///
        ///   1. The surface inside the box is removed from the holes map.
        ///   2. A wall skirt is generated around the cut edge, hanging down to the
        ///      tunnel floor. This is what stops you seeing into the terrain's
        ///      underside and what keeps a bored hill looking bored rather than
        ///      sliced open.
        ///   3. A floor with a collider is laid across the footprint, so the road and
        ///      anything on it has ground to rest on instead of falling through.
        ///
        /// The carve is remembered, so a later graph regeneration re-applies it and
        /// rebuilds the shell against the new surface rather than filling the tunnel
        /// back in. Returns a stable handle for ReleaseTunnelOpening.
        /// </summary>
        public int CarveTunnel(Bounds worldBounds)
        {
            return CarveTunnel(worldBounds, TunnelShellSettings.Default(worldBounds));
        }

        /// <summary>Carve with explicit shell settings (open faces, floor height).</summary>
        public int CarveTunnel(Bounds worldBounds, TunnelShellSettings settings)
        {
            Carve carve = new Carve();
            carve.id = nextCarveId++;
            carve.bounds = worldBounds;
            carve.settings = settings;
            carve.shellDirty = true;

            carves.Add(carve);

            RestampCarvesAll();
            RebuildDirtyShells();

            return carve.id;
        }

        /// <summary>Removes a carve by handle, re-fills the surface and drops its shell.</summary>
        public void ClearCarve(int handle)
        {
            if (!RemoveCarve(handle)) return;

            // Holes are subtractive-only: putting surface back means regenerating
            // the affected cells from the graph. This is the public/inspector path,
            // where a full regenerate is fine; the settle-safe tunnel reconcile
            // re-stamps instead, because it runs inside the async drain and must not
            // re-enter it.
            if (Owner != null) RebuildAll();
        }

        /// <summary> Takes a carve out of the list and drops its shell, WITHOUT refilling the surface -- the caller
        /// chooses how the ground comes back: <see cref="ClearCarve"/> regenerates from the graph, the tunnel reconcile
        /// re-stamps. Returns false when the handle is unknown. Split out so the two removal paths share one body and
        /// cannot drift on what "remove a carve" means. </summary>
        private bool RemoveCarve(int handle)
        {
            int index = IndexOfCarve(handle);
            if (index < 0) return false;

            DestroyShell(carves[index]);
            carves.RemoveAt(index);
            return true;
        }

        /// <summary>Removes every carve.</summary>
        public void ClearAllCarves()
        {
            if (carves.Count == 0) return;

            for (int i = 0; i < carves.Count; i++) DestroyShell(carves[i]);
            carves.Clear();

            RebuildAll();
        }

        /// <summary>Read-only view of the active carve volumes.</summary>
        public IList<Bounds> CarveVolumes
        {
            get
            {
                List<Bounds> list = new List<Bounds>(carves.Count);
                for (int i = 0; i < carves.Count; i++) list.Add(carves[i].bounds);
                return list.AsReadOnly();
            }
        }

        // =====================================================================
        //  TUNNEL OPENINGS  (U-3: the CutOpening half of the path-tool seam)
        //
        //  A path tool leaves CutOpening requests in the TerrainShapeInbox -- a
        //  tunnel or metro portal at a stated mouth and bore. This brings the actual
        //  holes into line with that set every settle, on the SAME carve mechanism
        //  B-18 exposes (CarveTunnel and the shared RemoveCarve), never a second one:
        //
        //    * an opening that is held but has no hole yet is cut,
        //    * a hole whose request was withdrawn is filled back in,
        //    * a hole whose mouth or bore moved is re-cut to the new box.
        //
        //  The sourceId->handle map (openingCarves) is not serialised and lives with
        //  `carves`, so after a domain reload both are empty and this re-cuts every
        //  still-held opening from the request set -- the reversible-sync discipline
        //  the dam reconcile follows, not a persisted edit. It works the holes map and
        //  the shells, never the heightfield, so it is independent of the height
        //  re-cut later in the settle and needs no ReapplyCarves to finish.
        // =====================================================================

        /// <summary> Brings the tunnel/portal holes into line with the <see cref="TerrainShapeKind.CutOpening"/>
        /// requests the inbox holds: cuts a newly-held opening, fills a withdrawn one back in, and re-cuts a moved one.
        /// Settle-safe -- withdrawal removes the carve and re-stamps (which puts the surface back) rather than calling
        /// <see cref="ClearCarve"/>'s async RebuildAll, so it is safe to run from inside the settle pass. Returns how
        /// many holes it opened or filled, a number a self test can read rather than a claim. </summary>
        private int ReconcileTunnelOpenings(IReadOnlyList<TerrainShapeRequest> requests)
        {
            // Which sources are asking for a hole this pass, and the box each wants. Built only when there is something
            // to track, so a world with no tunnels and none held walks the requests once and allocates nothing.
            Dictionary<string, Bounds> held = null;
            if (requests != null)
            {
                for (int i = 0; i < requests.Count; i++)
                {
                    TerrainShapeRequest r = requests[i];
                    if (r == null || r.kind != TerrainShapeKind.CutOpening || !r.HasWork) { continue; }
                    if (string.IsNullOrEmpty(r.sourceId)) { continue; }   // an anonymous cut cannot be tracked to withdraw
                    if (held == null) { held = new Dictionary<string, Bounds>(); }
                    held[r.sourceId] = r.opening;
                }
            }

            if (openingCarves.Count == 0 && held == null) { return 0; }

            int changed = 0;
            bool filledOnly = false;   // a hole was filled with nothing to re-cut it: a trailing re-stamp is owed

            // WITHDRAWALS AND MOVES first, so a moved opening frees its old box before the new one is cut and the two
            // never briefly coexist. Snapshot the keys, because the map is edited inside the loop.
            if (openingCarves.Count > 0)
            {
                openingReconcileKeys.Clear();
                foreach (KeyValuePair<string, int> kv in openingCarves) { openingReconcileKeys.Add(kv.Key); }

                for (int i = 0; i < openingReconcileKeys.Count; i++)
                {
                    string sourceId = openingReconcileKeys[i];
                    int handle = openingCarves[sourceId];

                    bool stillHeld = held != null && held.ContainsKey(sourceId);
                    if (stillHeld && SameOpening(CarveBounds(handle), held[sourceId])) { continue; }  // unchanged

                    // Withdrawn, moved, or the handle went stale (e.g. a debug Clear-all wiped the carve list). Take the
                    // old hole out. A move is re-cut by the held loop below, since it is no longer mapped after this, and
                    // that re-cut re-stamps the surface -- so only a pure withdrawal owes the trailing re-stamp.
                    if (RemoveCarve(handle)) { changed++; if (!stillHeld) { filledOnly = true; } }
                    openingCarves.Remove(sourceId);
                }
            }

            // NEW AND MOVED openings: cut anything held that is not currently mapped. CarveTunnel re-stamps and builds
            // its own shell, so the surface is opened here without the settle-unsafe RebuildAll.
            if (held != null)
            {
                foreach (KeyValuePair<string, Bounds> kv in held)
                {
                    if (openingCarves.ContainsKey(kv.Key)) { continue; }   // already cut and unchanged
                    openingCarves[kv.Key] = CarveTunnel(kv.Value);
                    changed++;
                }
            }

            // A pure withdrawal removed a carve and nothing above re-stamped after it. One RestampCarvesAll puts the
            // surface back over every filled hole; it is self-inverse, so a chunk that no longer overlaps any carve is
            // refilled solid. Gated so an unchanged pass, or one that only cut new holes, does no needless work.
            if (filledOnly) { RestampCarvesAll(); }

            return changed;
        }

        /// <summary> The world box a live carve was cut with, or a zero box when the handle is unknown -- which
        /// <see cref="SameOpening"/> reads as "not the same opening", so a stale handle is re-cut rather than trusted.
        /// </summary>
        private Bounds CarveBounds(int handle)
        {
            int index = IndexOfCarve(handle);
            return index >= 0 ? carves[index].bounds : default(Bounds);
        }

        /// <summary> True when two opening boxes match to within a centimetre in both centre and size, so a mouth that
        /// has not really moved is not re-cut every settle for sub-millimetre float noise. </summary>
        private static bool SameOpening(Bounds a, Bounds b)
        {
            const float eps = 0.01f;   // 1 cm, on both centre and extent
            return (a.center - b.center).sqrMagnitude <= eps * eps
                && (a.size - b.size).sqrMagnitude <= eps * eps;
        }

        // =====================================================================
        //  SLICE MAP
        //
        //  One permanent child holding one line mesh that maps the virtual chunk
        //  cuts across the whole terrain. It is created at edit time and then only
        //  ever refilled: play mode toggles and rebuilds it, never spawns or
        //  destroys it, so the hierarchy is identical before and after a play
        //  session and there is no churn on the boundary the player is crossing.
        // =====================================================================

        /// <summary>
        /// Guarantees the mapping child exists. Edit time only by contract - in play
        /// mode a missing child is reported rather than spawned, because a world that
        /// reaches play without one was built wrong and hiding that would only move
        /// the problem.
        /// </summary>
        public void EnsureSliceMap()
        {
            if (sliceMapObject == null && sliceMapFilter != null)
                sliceMapObject = sliceMapFilter.gameObject;

            if (sliceMapObject != null)
            {
                if (sliceMapFilter == null) sliceMapFilter = sliceMapObject.GetComponent<MeshFilter>();
                if (sliceMapRenderer == null) sliceMapRenderer = sliceMapObject.GetComponent<MeshRenderer>();
                if (sliceMapFilter != null && sliceMapRenderer != null) return;
            }

            if (Application.isPlaying)
            {
                Debug.LogWarning("Universe Creator: the chunk slice map child is missing. " +
                                 "It is an edit-time child and is not spawned during play.", this);
                return;
            }

            if (sliceMapObject == null)
            {
                sliceMapObject = new GameObject("SliceMap");
                sliceMapObject.transform.SetParent(transform, false);
            }

            if (sliceMapFilter == null) sliceMapFilter = sliceMapObject.GetComponent<MeshFilter>();
            if (sliceMapFilter == null) sliceMapFilter = sliceMapObject.AddComponent<MeshFilter>();

            if (sliceMapRenderer == null) sliceMapRenderer = sliceMapObject.GetComponent<MeshRenderer>();
            if (sliceMapRenderer == null) sliceMapRenderer = sliceMapObject.AddComponent<MeshRenderer>();

            // A map overlay must not light, shadow, or occlude anything.
            sliceMapRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            sliceMapRenderer.receiveShadows = false;
            sliceMapRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            sliceMapRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            sliceMapRenderer.allowOcclusionWhenDynamic = false;
        }

        /// <summary>
        /// Rebuilds the map mesh from the world's current chunk layout. Cheap enough to
        /// call on any settings commit: one line mesh for the whole world.
        /// </summary>
        public void RefreshSliceMap()
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return;

            EnsureSliceMap();
            if (sliceMapFilter == null || sliceMapRenderer == null) return;

            sliceMapRenderer.enabled = showSliceMap;
            if (!showSliceMap) return;

            if (sliceMapMaterial == null)
                sliceMapMaterial = ChunkSliceMap.CreateMaterial(sliceMapColour);

            // No unlit shader in this project means nothing to draw the lines with.
            // Fail quiet - the map is diagnostic, not load-bearing.
            if (sliceMapMaterial == null)
            {
                sliceMapRenderer.enabled = false;
                return;
            }

            if (sliceMapMaterial.HasProperty("_BaseColor")) sliceMapMaterial.SetColor("_BaseColor", sliceMapColour);
            if (sliceMapMaterial.HasProperty("_Color")) sliceMapMaterial.SetColor("_Color", sliceMapColour);
            sliceMapRenderer.sharedMaterial = sliceMapMaterial;

            Mesh mesh = sliceMapFilter.sharedMesh;
            if (mesh == null || mesh.name != "UC_SliceMap")
            {
                mesh = new Mesh();
                mesh.name = "UC_SliceMap";
                mesh.hideFlags = HideFlags.DontSave;
                sliceMapFilter.sharedMesh = mesh;
            }

            Vector3 worldMin = WorldMinCorner(o);

            // The holder sits on the world's min corner, so mesh vertices are local and
            // the map does not drift when the world root moves.
            sliceMapObject.transform.position = worldMin;
            sliceMapObject.transform.rotation = Quaternion.identity;
            sliceMapObject.transform.localScale = Vector3.one;

            System.Func<float, float, float> sampler = null;
            if (sliceMapFollowsSurface && built)
                sampler = SampleHeightAt;

            ChunkSliceMap.Build(mesh, worldMin, o.GetChunkSize(), o.TerrainCells.size,
                                sliceMapSamplesPerCell, sliceMapHeightOffset, sampler);
        }

        // =====================================================================
        //  WIREFRAME PREVIEW
        // =====================================================================

        // Task 37: show the active Editor cell even when its previous surface is still visible.
        private void ShowWireframe(UniverseCreatorObject o, Chunk c)
        {
            if (!o.showWireframePreview || c.go == null) return;

#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                // Task 37: show build progress for archived and inactive cells without a shader
                // or a scene object that could intercept terrain picking or render in Game view.
                c.wireframeVertices = ChunkWireframePreview.BuildSceneVertices(
                    HasAcceptedTerrain(o, c) ? c.data : null, o.GetChunkSize());
                if (!sceneWireframes.Contains(c))
                {
                    if (sceneWireframes.Count == 0) UnityEditor.SceneView.duringSceneGui += DrawSceneWireframes;
                    sceneWireframes.Add(c);
                }
                UnityEditor.SceneView.RepaintAll();
                return;
            }
#endif
            if (HasAcceptedTerrain(o, c) || !WantsChunkVisible(o, c, o.ShouldRenderWholeWorld())) return;

            if (wireframeMaterial == null)
                wireframeMaterial = ChunkWireframePreview.CreateFallbackMaterial(wireframePreviewColour);

            // No unlit shader in this project, so there is nothing to draw with. Fail
            // quiet rather than spamming: the preview is cosmetic.
            if (wireframeMaterial == null) return;

            if (c.wireframeFilter == null)
            {
                GameObject holder = new GameObject("WireframePreview");
                // UC repair 37: unbuilt native cells are inactive. The working preview must draw independently.
                holder.transform.SetParent(transform, false);
                holder.hideFlags = HideFlags.DontSave;

                c.wireframeFilter = holder.AddComponent<MeshFilter>();
                c.wireframeRenderer = holder.AddComponent<MeshRenderer>();
                c.wireframeRenderer.sharedMaterial = wireframeMaterial;

                // A placeholder must not contribute to lighting or shadows.
                c.wireframeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                c.wireframeRenderer.receiveShadows = false;
                c.wireframeRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;

                Mesh m = new Mesh();
                m.name = "UC_WireframePreview";
                m.hideFlags = HideFlags.DontSave;
                c.wireframeFilter.sharedMesh = m;

#if UNITY_EDITOR
                // The wireframe preview is a cosmetic overlay laid directly over the
                // terrain surface. Left pickable it intercepts every scene-view click on
                // the ground, so selecting a Terrain chunk to use the native Terrain tools
                // silently fails wherever the overlay covers it - the reported "can't click
                // the terrain, only works from some angles". Take it out of picking (same
                // as the water surface) so clicks fall through to the Terrain underneath.
                UnityEditor.SceneVisibilityManager.instance.DisablePicking(holder, false);
#endif
            }

            c.wireframeFilter.transform.SetPositionAndRotation(c.go.transform.position, c.go.transform.rotation);
            ChunkWireframePreview.Build(c.wireframeFilter.sharedMesh, null, o.GetChunkSize(), o.maxHeightMeters);
            c.wireframeRenderer.enabled = true;
        }

#if UNITY_EDITOR
        internal int SceneWireframeCount => sceneWireframes.Count;

        internal bool TryGetSceneWireframe(Coord cell, out IReadOnlyList<Vector3> vertices)
        {
            vertices = byCell.TryGetValue(cell, out Chunk chunk) ? chunk.wireframeVertices : null;
            return vertices != null;
        }

        private void DrawSceneWireframes(UnityEditor.SceneView view)
        {
            if (Event.current.type != EventType.Repaint || Application.isPlaying || Owner == null || !Owner.showWireframePreview) return;
            var previousDepth = UnityEditor.Handles.zTest;
            UnityEditor.Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
            try
            {
                foreach (Chunk chunk in sceneWireframes)
                {
                    if (chunk.go == null) continue;
                    using (new UnityEditor.Handles.DrawingScope(wireframePreviewColour, chunk.go.transform.localToWorldMatrix))
                        ChunkWireframePreview.DrawSceneGrid(chunk.wireframeVertices);
                }
            }
            finally { UnityEditor.Handles.zTest = previousDepth; }
        }
#endif

        private void HideWireframe(Chunk c)
        {
#if UNITY_EDITOR
            if (sceneWireframes.Remove(c))
            {
                if (sceneWireframes.Count == 0) UnityEditor.SceneView.duringSceneGui -= DrawSceneWireframes;
                c.wireframeVertices = null;
                UnityEditor.SceneView.RepaintAll();
            }
#endif
            if (c.wireframeFilter == null) return;
            GameObject holder = c.wireframeFilter.gameObject;
            Mesh mesh = c.wireframeFilter.sharedMesh;
            c.wireframeFilter = null;
            c.wireframeRenderer = null;
            holder.SetActive(false);
            if (Application.isPlaying) { Destroy(mesh); Destroy(holder); }
            else { DestroyImmediate(mesh); DestroyImmediate(holder); }
        }

        // =====================================================================
        //  MANUAL SCULPTING
        // =====================================================================

        /// <summary>
        /// Pulls any hand-sculpted changes out of the live terrains and into the world's
        /// override layer, so the next graph re-run reproduces them instead of erasing
        /// them. UniverseCreatorObject.RebuildChunks calls this for every regeneration
        /// path when captureManualEditsOnRegenerate is on; a tool that drives RebuildAll
        /// directly must call it itself. Returns the number of samples captured.
        /// </summary>
        /// <remarks>UC-T06-07: changed accepted ground also refreshes procedural contact through its existing legacy/companion owner; unowned transforms remain fixed.
        /// UC-T08-15: compares native readback using each chunk's actual sample spacing, including retained lower-resolution terrain. Returns zero for an unchanged stored surface.</remarks>
        public int CaptureManualEdits()
        {
#if UNITY_EDITOR
            // UC-T09-04: expansion already captured edits against the accepted revision.
            if (terrainGrowthRecovery != null) return 0;
#endif
            UniverseCreatorObject o = Owner;
            if (o == null || o.overrideLayer == null) return 0;

            float metresPerSample = o.GetMetersPerPixel();
            if (metresPerSample <= 0f) return 0;

            int captured = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.data == null || c.appliedHeights == null) continue;

                // A chunk mid-generation has no settled surface to compare against.
                if (!c.applied) continue;

                int resZ = c.appliedHeights.GetLength(0);
                int resX = c.appliedHeights.GetLength(1);

                // Resolution changed under us (LOD switch or a settings edit); the old
                // baseline no longer lines up, so there is nothing meaningful to diff.
                if (c.data.heightmapResolution != resX || resX != resZ) continue;

                Bounds bounds = ChunkWorldBounds(c);
                metresPerSample = bounds.size.x / (resX - 1); // UC-T08-15: captured keys and later reapplication must use the same native lattice.
                if (metresPerSample <= 0 || float.IsNaN(metresPerSample) || float.IsInfinity(metresPerSample)) continue;
                float[,] current = c.data.GetHeights(0, 0, resX, resZ);

                int changed = o.overrideLayer.CaptureDifference(current, c.appliedHeights,
                    bounds, metresPerSample); // UC-T06-07: no unchanged native edit may trigger a new scatter application.
                captured += changed;

                // The captured state is the new baseline. Without this, the same edit
                // would be captured again on the next call and applied twice.
                c.appliedHeights = current;
                if (changed > 0) { c.scatterGroundDirty = true; RefreshAcceptedGround(c); } // UC-T06-07: native brush edits use the existing accepted-ground callback.
            }

            return captured;
        }

        /// <summary>
        /// Mirrors the world's Terrain Settings onto every cell, but only when those
        /// world values have actually changed since the last push. Between changes the
        /// cells are left alone, so Pixel Error, tree distances, detail density and the
        /// rest stay editable per cell in Unity's native Terrain inspector instead of
        /// snapping back on the next layout pass. Returns the number of cells written.
        /// </summary>
        public int SyncTerrainSettings(bool force = false)
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return 0;

            int signature = TerrainBuilder.RenderSettingsSignature(o);
            if (!force && signature == pushedRenderSignature) return 0;

            int written = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.terrain == null) continue;

                TerrainBuilder.ConfigureTerrain(c.terrain, o);
                written++;
            }

            pushedRenderSignature = signature;
            return written;
        }

        /// <summary>
        /// Re-cuts every registered water dig into the terrain that is already on
        /// screen, without re-running the graph.
        ///
        /// WHY THIS EXISTS SEPARATELY FROM A FULL REBUILD
        /// ---------------------------------------------
        /// Dragging a river's width slider must show a wider channel now, and a full
        /// regeneration of every chunk to see it would take seconds and fight the
        /// 100ms debounce. This replays the last graph output through the same fold-in
        /// order ApplyChunk uses - dig, then sculpt - so the result is identical to
        /// what a rebuild would have produced, at the cost of one heightmap write per
        /// affected chunk instead of a whole generation pass.
        ///
        /// Chunks the digs cannot reach are skipped, so editing a pond in one corner
        /// of a large world touches one terrain.
        ///
        /// Returns the number of chunks rewritten.
        /// </summary>
        public int ReapplyCarves() => ReapplyCarves(stitch: true);

        // UC repair 37: the settlement pump waits for both native and archived cuts.
        internal void ReapplySettledCarves()
        {
#if UNITY_EDITOR
            if (TryGetArchiveSettlementBounds(out _))
            {
                StartArchiveWaterStep(ReapplyArchivedCarvesAsync);
                return;
            }
#endif
            ReapplyCarves();
        }

        private static bool HasAttachedTerrain(Chunk chunk) => chunk != null && chunk.data != null &&
            chunk.terrain != null && chunk.terrain.terrainData == chunk.data;

        // Task 38: reserve the candidate lattice over both footprints so moving a
        // course can fill its old cut and validate the new surface before either upload.
        internal bool TryApplyRiverCut(WaterCarveLayer layer, WaterCarveLayer previous,
            System.Func<IReadOnlyDictionary<Terrain, float[,]>, bool> accept, out string diagnostic)
        {
            diagnostic = string.Empty;
            var world = Owner;
            if (world == null) return false;
            var staged = new Dictionary<Terrain, float[,]>();
            var leases = new List<ProductMemoryBudget.Lease>();
            var requests = ShapeRequests;
            try
            {
                foreach (var chunk in pool)
                {
                    if (!chunk.applied || !HasAttachedTerrain(chunk)) continue;
                    Bounds bounds = ChunkWorldBounds(chunk);
                    if (!layer.AffectsRegion(bounds) &&
                        !(previous != null && previous.AffectsRegion(bounds))) continue;
#if UNITY_EDITOR
                    if (IsProtectedArchiveCell(chunk.cell))
                    { diagnostic = "River cut overlaps protected archived terrain."; return false; }
#endif
                    var baseline = chunk.graphHeights ?? (chunk.bakedThisSession ? chunk.appliedHeights : null);
                    if (baseline == null)
                    { diagnostic = "River cut needs accepted undug heights for the terrain it crosses."; return false; }
                    int resolution = chunk.data.heightmapResolution;
                    float spacing = bounds.size.x / (resolution - 1);
                    if (resolution < 2 || !(spacing > 0f) || float.IsInfinity(spacing))
                    { diagnostic = "River cut crosses a terrain cell with invalid sample spacing."; return false; }
                    try { leases.Add(world.ProductMemory.Reserve(64L + sizeof(float) * baseline.LongLength)); }
                    catch (System.InvalidOperationException error) { diagnostic = error.Message; return false; }
                    var heights = CloneHeights(baseline);
                    ApplyCarvesToHeights(world, chunk.cell, heights, bounds, spacing, requests);
                    staged.Add(chunk.terrain, heights);
                }
                if (staged.Count == 0)
                { diagnostic = "River has no editable native terrain in reach; build ground before applying the course."; return false; }
                if (!accept(staged)) return false;
                return ReapplyCarves(stitch: true, staged) > 0;
            }
            finally
            {
                foreach (var lease in leases) lease.Dispose();
            }
        }

        private int ReapplyCarves(bool stitch, IReadOnlyDictionary<Terrain, float[,]> staged = null)
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return 0;

            float metresPerSample = o.GetMetersPerPixel();
            if (metresPerSample <= 0f) return 0;

            // Resolved once for the whole pass: the same request set gates which cells
            // are worth rewriting and is folded into each. Null on a world with no tool.
            IReadOnlyList<TerrainShapeRequest> shapeRequests = ShapeRequests;

            int rewritten = 0;

            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (!c.applied || !HasAttachedTerrain(c)) continue;
#if UNITY_EDITOR
                if (IsProtectedArchiveCell(c.cell)) continue; // UC-T09-04: settlement keeps the accepted interior surface.
#endif
                float[,] heights = null;
                if (staged != null && !staged.TryGetValue(c.terrain, out heights)) continue;

                Bounds bounds = ChunkWorldBounds(c);
                metresPerSample = bounds.size.x / (c.data.heightmapResolution - 1); // UC-T04-03: re-cut the actual native LOD lattice, not the world's highest-resolution setting.
                if (metresPerSample <= 0f || float.IsNaN(metresPerSample) || float.IsInfinity(metresPerSample)) continue;

                // Nothing here now - but a body that used to be here and has just been
                // deleted or moved away still needs its old channel filled back in, and
                // the only record of where that was is c.graphHeights. Comparing the
                // live heights against it is what catches it. A road reaching this cell
                // counts the same as a river: it too must be re-derived from pristine and
                // re-conformed, and its scar filled back in once the road is withdrawn.
                // A chunk can be applied with no tile or no outputs held (recycled, or its job result already released), which
                // threw a NullReferenceException here whenever a water body rebuilt. The heights only sharpen the answer
                // for a daylight cut; without them Affects falls back to the chunk's own bounds.
                float[,] liveHeights = (c.tile != null && c.tile.outputs != null) ? c.tile.outputs.heightmap : null;
                bool affected = WaterCarveRegistry.CountAffecting(o, bounds) > 0
                                || TerrainShapeApplier.Affects(shapeRequests, bounds,
                                    liveHeights, o.maxHeightMeters, metresPerSample); // UC-T04-03: request bounds and excavation share the same accepted cell spacing.
                bool needsFill;
#if UNITY_EDITOR
                bool archived = archiveCapture != null && archiveCapture.Run.Equals(c.publicationRun);
                needsFill = !affected && (archived ? c.archiveCarveOrShape : ChunkDiffersFromGraph(c));
#else
                needsFill = !affected && ChunkDiffersFromGraph(c);
#endif
                if (!affected && !needsFill) continue;

                // FIRST CUT INTO A CELL NO BODY HAD REACHED BEFORE.
                //
                // A body that has just been dragged into this cell finds no snapshot,
                // because the last bake had nothing to carve here. What is on the
                // surface right now is therefore already undug ground, so it IS the
                // pristine record and is adopted as one. Cloned rather than aliased:
                // appliedHeights must keep describing what is on the terrain until the
                // new write replaces it, and the carve below mutates its argument.
                if (c.graphHeights == null)
                {
                    if (!affected || c.appliedHeights == null) continue;

                    // Refused on a cell this session has not baked. Its surface was read
                    // back off a terrain that may already carry a channel, and adopting a
                    // trench as "undug ground" is how a river digs itself deeper on every
                    // spline nudge. The cell is left alone until a real bake gives it a
                    // snapshot; the next Build restores full re-fit behaviour.
                    if (!c.bakedThisSession) continue;

                    c.graphHeights = CloneHeights(c.appliedHeights);
                }

                // Re-derived from unaltered ground every time, which is what stops each
                // pass from cutting the channel deeper into the channel it cut last
                // time. The snapshot is never written to - only ever copied from.
                if (heights == null)
                {
                    heights = CloneHeights(c.graphHeights);
                    ApplyCarvesToHeights(o, c.cell, heights, bounds, metresPerSample, shapeRequests);
                }

                c.data.SetHeightsDelayLOD(0, 0, heights);
                TerrainBuilder.SyncHeightmap(c.data, IsGrowthBorder(c.cell), o);

                // The new baseline, so a later CaptureManualEdits does not read the
                // dig itself as something the user sculpted by hand.
                c.appliedHeights = c.data.GetHeights(0, 0, c.data.heightmapResolution, c.data.heightmapResolution); // UC-T08-15: exclude native upload rounding from later sculpt capture.
#if UNITY_EDITOR
                if (archived)
                {
                    c.archiveCarveOrShape = affected;
                    SeamWelder.Capture(c.appliedHeights, c.edges); // Neighbours must see the new water cut along this edge.
                }
                MarkArchiveSurfaceChanged(c);
#endif
                c.scatterGroundDirty = true; // UC-T06-07: water/plugin re-cuts change final contact without reseeding placement.
                RefreshAcceptedGround(c); // UC-T03-10: water/path/sculpt re-cuts cannot leave stale channel bed or normal metadata.

                // The last body left this cell and its channel has just been filled in,
                // so there is no longer anything to restore and the snapshot is dead
                // weight. Releasing it also settles the loop: with it gone, both tests
                // above are false next time and the cell stops being rewritten on every
                // drain. If a body is dragged back in later, the adopt above rebuilds it.
#if UNITY_EDITOR
                if (!affected && !archived) c.graphHeights = null;
#else
                if (!affected) c.graphHeights = null;
#endif

                rewritten++;
            }

            if (rewritten > 0 && stitch) StitchGrid();

            return rewritten;
        }

        // UC repair 37: replay the native bake order for both resident and saved ground.
        private void ApplyCarvesToHeights(UniverseCreatorObject world, Coord cell, float[,] heights,
            Bounds bounds, float metresPerSample, IReadOnlyList<TerrainShapeRequest> shapeRequests)
        {
            WaterCarveRegistry.ApplyAll(world, heights, bounds, metresPerSample);
            if (shapeRequests != null)
                TerrainShapeApplier.ApplyAll(shapeRequests, heights, bounds, metresPerSample, world.maxHeightMeters);
            var overrides = world.overrideLayer;
#if UNITY_EDITOR
            overrides = terrainGrowthRecovery?.Overrides ?? overrides;
#endif
            if (overrides != null && !overrides.IsEmpty)
                overrides.ApplyTo(heights, bounds, metresPerSample);
            HeightGuard.Guard(heights, metresPerSample, world.maxHeightMeters,
                "the chunk at cell " + cell.x + "," + cell.z + " during a water re-cut", world);
        }

        /// <summary>True when the live terrain no longer matches the undug ground it was
        /// built from, which means a dig is still cut into it.</summary>
        /// <remarks>
        /// Reads the snapshot rather than c.tile. The pump drops the tile immediately
        /// after applying it, so by the time any re-fit runs this test always saw a null
        /// tile and always returned false - which is what made the "fill an abandoned
        /// channel back in" case silently impossible.
        /// </remarks>
        private bool ChunkDiffersFromGraph(Chunk c)
        {
            if (c.appliedHeights == null || c.graphHeights == null) return false;

            float[,] generated = c.graphHeights;

            int resZ = c.appliedHeights.GetLength(0);
            int resX = c.appliedHeights.GetLength(1);

            if (generated.GetLength(0) != resZ || generated.GetLength(1) != resX) return false;

            // Sparse walk: a carve covers many contiguous samples, so checking every
            // fourth row and column finds one without reading a million floats.
            for (int z = 0; z < resZ; z += 4)
            {
                for (int x = 0; x < resX; x += 4)
                {
                    if (Mathf.Abs(c.appliedHeights[z, x] - generated[z, x]) > 1e-5f) return true;
                }
            }

            return false;
        }

        private static float[,] CloneHeights(float[,] source)
        {
            int resZ = source.GetLength(0);
            int resX = source.GetLength(1);

            float[,] copy = new float[resZ, resX];
            System.Array.Copy(source, copy, resZ * resX);

            return copy;
        }

        /// <summary>
        /// Discards every manual edit and rebuilds, returning the world to pure graph
        /// output.
        /// </summary>
        public void ClearManualEdits()
        {
            UniverseCreatorObject o = Owner;
            if (o == null || o.overrideLayer == null) return;
            if (o.overrideLayer.IsEmpty) return;

            o.overrideLayer.ClearAll();

            // Drop the stale baselines too, or the next capture would read the cleared
            // edits back in as fresh differences. The undug-ground snapshot goes with
            // them: it is only ever meaningful alongside the baseline it was taken with,
            // and RebuildAll below retakes both.
            for (int i = 0; i < pool.Count; i++)
            {
                pool[i].appliedHeights = null;
                pool[i].graphHeights = null;
            }

            RebuildAll();
        }

        private int IndexOfCarve(int handle)
        {
            for (int i = 0; i < carves.Count; i++)
                if (carves[i].id == handle) return i;
            return -1;
        }

        // Re-applies every carve to every live chunk. Cheap enough to run on
        // placement because it only touches chunks the volumes actually overlap.
        private void RestampCarvesAll()
        {
            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.go == null || !c.go.activeSelf || c.data == null) continue;
                StampCarves(c);
            }
        }

        // =====================================================================
        //  TUNNEL SHELLS  (walls + floor that close the cut)
        // =====================================================================

        private void MarkShellsDirtyOver(Bounds region)
        {
            for (int i = 0; i < carves.Count; i++)
                if (carves[i].bounds.Intersects(region)) carves[i].shellDirty = true;
        }

        private void RebuildDirtyShells()
        {
            for (int i = 0; i < carves.Count; i++)
            {
                Carve carve = carves[i];
                if (!carve.shellDirty) continue;
                BuildShell(carve);
                carve.shellDirty = false;
            }
        }

        private Transform ShellRoot()
        {
            if (shellRoot != null) return shellRoot;

            Transform existing = transform.Find("TunnelShells");
            if (existing != null) { shellRoot = existing; return shellRoot; }

            GameObject go = new GameObject("TunnelShells");
            go.transform.SetParent(transform, false);
            shellRoot = go.transform;
            return shellRoot;
        }

        private void BuildShell(Carve carve)
        {
            // Shells are recycled exactly like chunks: the mesh is cleared and
            // refilled in place rather than allocating a new one per regeneration.
            if (carve.shell == null)
            {
                carve.shell = new GameObject("TunnelShell_" + carve.id);
                carve.shell.transform.SetParent(ShellRoot(), false);

                carve.mesh = new Mesh();
                carve.mesh.name = "TunnelShell_" + carve.id;

                // Generated at runtime and never saved; without this it leaks into
                // the scene as an orphaned asset on play-mode exit.
                carve.mesh.hideFlags = HideFlags.DontSave;

                carve.shell.AddComponent<MeshFilter>().sharedMesh = carve.mesh;
                carve.shell.AddComponent<MeshRenderer>();
                carve.collider = carve.shell.AddComponent<MeshCollider>();
            }

            // Sampling the terrain here is safe: shells are only ever built from
            // ApplyChunk or a carve request, both of which are on the main thread.
            TunnelShellBuilder.Build(carve.mesh, carve.bounds, carve.settings,
                                     SampleSurfaceForShell);

            // A MeshCollider caches the mesh, so it has to be re-assigned after the
            // vertices change or the collider keeps the old shape.
            if (carve.collider != null)
            {
                carve.collider.sharedMesh = null;
                carve.collider.sharedMesh = carve.mesh;
            }

            MeshRenderer renderer = carve.shell.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                Material mat = tunnelShellMaterial;
                if (mat == null && Owner != null) mat = Owner.terrainMaterial;
                if (mat != null) renderer.sharedMaterial = mat;
            }
        }

        // Terrain height for the shell's top edge. Falls back to the carve ceiling
        // where no chunk is loaded, so a wall is still produced rather than a
        // zero-height sliver.
        private float SampleSurfaceForShell(float worldX, float worldZ)
        {
            Chunk c = ChunkAtWorld(worldX, worldZ);
            if (c == null || c.data == null) return 0f;
            return SampleHeightAt(worldX, worldZ);
        }

        private void DestroyShell(Carve carve)
        {
            if (carve.shell != null)
            {
                if (Application.isPlaying) Destroy(carve.shell);
                else DestroyImmediate(carve.shell);
                carve.shell = null;
            }

            if (carve.mesh != null)
            {
                if (Application.isPlaying) Destroy(carve.mesh);
                else DestroyImmediate(carve.mesh);
                carve.mesh = null;
            }

            carve.collider = null;
        }

        // Writes the holes map for one chunk from the carve volumes overlapping it.
        // Unity stores true = surface, false = hole, and the map is per-quad, so it
        // is one smaller than the heightmap on each axis.
        private void StampCarves(Chunk c)
        {
            if (c.data == null) return;
#if UNITY_EDITOR
            if (IsProtectedArchiveCell(c.cell) || IsGrowthBorder(c.cell)) return; // UC-T09-04: keep the accepted holes map.
#endif

            int res = c.data.holesResolution;
            if (res < 1) return;

            Bounds chunkBounds = ChunkWorldBounds(c);

            // Collect only the volumes that touch this chunk.
            List<Bounds> hits = null;
            for (int i = 0; i < carves.Count; i++)
            {
                if (!carves[i].bounds.Intersects(chunkBounds)) continue;
                if (hits == null) hits = new List<Bounds>();
                hits.Add(carves[i].bounds);
            }

            // Nothing overlaps: make sure the surface is whole again.
            if (hits == null)
            {
                if (!c.hasCarves) return;
                bool[,] solid = new bool[res, res];
                for (int z = 0; z < res; z++)
                    for (int x = 0; x < res; x++)
                        solid[z, x] = true;

                c.data.SetHoles(0, 0, solid);
#if UNITY_EDITOR
                MarkArchiveSurfaceChanged(c);
#endif
                c.hasCarves = false;
                return;
            }

            Vector3 min = chunkBounds.min;
            float sizeX = chunkBounds.size.x;
            float sizeZ = chunkBounds.size.z;

            bool[,] map = new bool[res, res];

            for (int z = 0; z < res; z++)
            {
                // Sample at quad centres: (i + 0.5) / res across the chunk span.
                float wz = min.z + (z + 0.5f) / res * sizeZ;

                for (int x = 0; x < res; x++)
                {
                    float wx = min.x + (x + 0.5f) / res * sizeX;

                    bool cut = false;
                    for (int i = 0; i < hits.Count; i++)
                    {
                        Bounds b = hits[i];
                        if (wx >= b.min.x && wx <= b.max.x && wz >= b.min.z && wz <= b.max.z)
                        {
                            cut = true;
                            break;
                        }
                    }

                    map[z, x] = !cut;   // true = surface
                }
            }

            c.data.SetHoles(0, 0, map);
#if UNITY_EDITOR
            MarkArchiveSurfaceChanged(c);
#endif
            c.hasCarves = true;
        }

        // =====================================================================
        //  WORLD QUERIES  (the plugin height/normal sampler surface)
        // =====================================================================

        /// <summary>
        /// World-space terrain height at (x, z), or 0 if the point is outside the
        /// world or its chunk has not generated yet.
        /// </summary>
        public float SampleHeightAt(float worldX, float worldZ)
        {
            Chunk c = ChunkAtWorld(worldX, worldZ);
            if (c == null || c.terrain == null || c.data == null) return 0f;

            return c.terrain.SampleHeight(new Vector3(worldX, 0f, worldZ)) +
                   c.go.transform.position.y;
        }

        /// <summary>World-space surface normal at (x, z), or up if unavailable.</summary>
        public Vector3 SampleNormalAt(float worldX, float worldZ)
        {
            Chunk c = ChunkAtWorld(worldX, worldZ);
            if (c == null || c.data == null) return Vector3.up;

            Bounds b = ChunkWorldBounds(c);
            float u = Mathf.Clamp01((worldX - b.min.x) / Mathf.Max(0.0001f, b.size.x));
            float v = Mathf.Clamp01((worldZ - b.min.z) / Mathf.Max(0.0001f, b.size.z));

            return c.data.GetInterpolatedNormal(u, v);
        }

        /// <summary>World bounds of every live chunk.</summary>
        public List<Bounds> GetLoadedChunkBounds()
        {
            List<Bounds> result = new List<Bounds>();
            for (int i = 0; i < pool.Count; i++)
            {
                Chunk c = pool[i];
                if (c.go == null || !c.go.activeSelf || c.data == null) continue;
                result.Add(ChunkWorldBounds(c));
            }
            return result;
        }

        // =====================================================================
        //  IPCGDataProvider  (PLG-5)
        //
        //  The six-member surface an external tool reads the world through. It used
        //  to be implemented by RoadCityMasterLinker - a MonoBehaviour named for one
        //  product that had to be adopted as a child of the UC world. That component
        //  is gone; the surface is published HERE instead, because the chunk manager
        //  already owns every one of these six operations and is a legitimate part of
        //  UC's own hierarchy rather than a bridge to somebody else's.
        //
        //  So there is no linker to add, nothing to wire by hand, and no product name
        //  anywhere in the chain: a tool is handed (or entered into a socket with) the
        //  chunk manager and reads the world through the contract.
        // =====================================================================

        /// <summary>World height in metres at (x, z). <see cref="IPCGDataProvider"/>.</summary>
        public float SampleHeight(float worldX, float worldZ) { return SampleHeightAt(worldX, worldZ); }

        /// <summary>Surface normal at (x, z). <see cref="IPCGDataProvider"/>.</summary>
        public Vector3 SampleNormal(float worldX, float worldZ) { return SampleNormalAt(worldX, worldZ); }

        /// <summary>Bounds of the chunks currently loaded. <see cref="IPCGDataProvider"/>.</summary>
        public List<Bounds> GetActiveChunkBounds() { return GetLoadedChunkBounds(); }

        /// <summary>
        /// Records that a tool has cut terrain in this box. There is no terrain work to
        /// do (the continent is resident and only its LOD varies), but vegetation must
        /// know: a cut is a fact only the cutting system has, and recording it is what
        /// keeps the next scatter bake off a carriageway.
        /// </summary>
        public void NotifyCutRegion(Bounds worldBounds)
        {
            UniverseCreator.Ecology.CutRegionRegistry.Shared.Add(worldBounds);
        }

        /// <summary>Opens a tunnel/portal hole and returns its handle. <see cref="IPCGDataProvider"/>.</summary>
        public int RequestTunnelOpening(Bounds worldBounds) { return CarveTunnel(worldBounds); }

        /// <summary>Fills a previously opened hole back in. <see cref="IPCGDataProvider"/>.</summary>
        public void ReleaseTunnelOpening(int handle) { ClearCarve(handle); }

        // Which chunk covers a world XZ point, or null if outside the world.
        private Chunk ChunkAtWorld(float worldX, float worldZ)
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return null;

            TerrainGridLayout layout = o.GetTerrainGrid();
            Coord cell = layout.CellAt(worldX, worldZ, Mathf.Max(0.0001f, layout.CellSize));
            if (!layout.Cells.Contains(cell))
                return null;

            Chunk c;
            byCell.TryGetValue(cell, out c);
            return c;
        }

        private Bounds ChunkWorldBounds(Chunk c)
        {
            UniverseCreatorObject o = Owner;
            float cellSize = o != null ? o.GetChunkSize() : 0f;
            float height = o != null ? o.maxHeightMeters : 0f;

            Vector3 pos = c.go != null ? c.go.transform.position : Vector3.zero;
            Vector3 size = new Vector3(cellSize, height, cellSize);
            Vector3 centre = pos + new Vector3(cellSize * 0.5f, height * 0.5f, cellSize * 0.5f);

            return new Bounds(centre, size);
        }

        /// <summary>
        /// Ground elevation at a world XZ as the GRAPH made it, before any water dig
        /// was cut into it. False when this world holds no undug record of that spot.
        /// </summary>
        /// <remarks>
        /// A river works out its own course by asking how high the ground is under it.
        /// Ask the live terrain and the answer already contains the channel this river
        /// cut on the previous pass, so the water surface it derives comes back one
        /// channel-depth lower, and the bed one depth below that. Repeat per settling
        /// chunk and the river walks itself down into the world.
        ///
        /// Ask here and the answer is the same on every pass until the cell is
        /// genuinely re-baked - which is the only moment a re-fit is actually owed.
        ///
        /// Returns false rather than guessing. A caller that cannot get a pristine
        /// answer must decline to move, not fall back to the dug surface.
        /// </remarks>
        public bool TrySampleGraphHeight(float worldX, float worldZ, out float worldY)
        {
            worldY = 0f;

            UniverseCreatorObject o = Owner;
            if (o == null) return false;

            float cellSize = o.GetChunkSize();
            if (cellSize <= 0f) return false;

            // UC repair 37: water fitting reads many points in the same grid. Use the
            // cell index for interiors and keep the existing pool order for shared edges.
            Chunk indexed = ChunkAtWorld(worldX, worldZ);
            if (TrySampleChunkGraphHeight(indexed, worldX, worldZ, cellSize, o.maxHeightMeters, true, out worldY))
                return true;

            for (int i = 0; i < pool.Count; i++)
                if (TrySampleChunkGraphHeight(pool[i], worldX, worldZ, cellSize, o.maxHeightMeters, false, out worldY))
                    return true;

            return false;
        }

        private static bool TrySampleChunkGraphHeight(Chunk chunk, float worldX, float worldZ,
            float cellSize, float maxHeight, bool interiorOnly, out float worldY)
        {
            worldY = 0f;
            float[,] heights = chunk?.graphHeights;
            if (heights == null || chunk.go == null || heights.GetLength(0) < 2 || heights.GetLength(1) < 2) return false;

            Vector3 origin = chunk.go.transform.position;
            float u = (worldX - origin.x) / cellSize;
            float v = (worldZ - origin.z) / cellSize;
            if (!(u >= 0f && u <= 1f && v >= 0f && v <= 1f)) return false;
            if (interiorOnly && (u == 0f || u == 1f || v == 0f || v == 1f)) return false;

            float span = chunk.data != null ? chunk.data.size.y : maxHeight;
            worldY = origin.y + SampleHeightLattice(heights, u, v) * span;
            return true;
        }

        internal static float SampleHeightLattice(float[,] heights, float u, float v, bool encodeNative = false)
        {
            int resZ = heights.GetLength(0);
            int resX = heights.GetLength(1);
            float fx = u * (resX - 1);
            float fz = v * (resZ - 1);
            int x0 = Mathf.Min((int)fx, resX - 2);
            int z0 = Mathf.Min((int)fz, resZ - 2);
            float tx = fx - x0;
            float tz = fz - z0;

            // Keep the same bilinear sampling as the native surface when comparing
            // the pristine graph and a carved riverbed.
            float Read(int z, int x)
            {
                float value = heights[z, x];
                return encodeNative ? SeamWelder.EncodeNativeHeight(value) : value;
            }
            return Mathf.Lerp(Mathf.Lerp(Read(z0, x0), Read(z0, x0 + 1), tx),
                Mathf.Lerp(Read(z0 + 1, x0), Read(z0 + 1, x0 + 1), tx), tz);
        }

        // =====================================================================
        //  HELPERS
        // =====================================================================

        // The "Terrain" child of the world root - where the native Terrain cells live.
        // Created on demand so a hand-built world (or one from an older scene that
        // never had the child) still works instead of throwing.
        // Instanced-draw sink for dense object scatter. Created on the world root the
        // first time something asks for it, so a world with no instanced prototypes
        // never carries the component or its LateUpdate.
        private Optimization.GPUInstancingManager instancing;

        private Optimization.GPUInstancingManager Instancing()
        {
            if (instancing != null) return instancing;

            UniverseCreatorObject o = Owner;
            GameObject host = o != null ? o.gameObject : gameObject;

            instancing = host.GetComponent<Optimization.GPUInstancingManager>();
            if (instancing == null)
                instancing = host.AddComponent<Optimization.GPUInstancingManager>();

            return instancing;
        }

        private Transform TerrainRoot()
        {
            UniverseCreatorObject o = Owner;
            if (o == null) return transform;

            Transform existing = o.transform.Find("Terrain");
            if (existing != null) return existing;

            GameObject host = new GameObject("Terrain");
            host.transform.SetParent(o.transform, false);
            return host.transform;
        }

        /// <summary>
        /// The single place a cell's heightmap pixel error is decided (L-49/L-50). Replaces
        /// the old authored x1/2/4 LOD ladder: the tolerated screen error is derived from the
        /// live view distance, camera field of view and render-target height, floored at the
        /// source field's Nyquist limit and the world's hard pixel-error floor, then written
        /// only when it crosses the per-cell hysteresis band. Whole-world render (the
        /// edit-mode preview) resolves at zero distance, which collapses the budget to its
        /// finest uniform value so every cell shows full fidelity.
        /// </summary>
        private void ApplyDensity(UniverseCreatorObject o, Chunk c)
        {
            if (o == null || c == null || c.terrain == null || c.data == null) return;

            ResolveView(out Vector3 viewPos, out float fovDeg, out int screenHeight);

            // Zero distance in whole-world preview => Max(acuity, floor), the finest uniform
            // budget; otherwise the straight-line range from the view to the cell centre.
            float distance = o.ShouldRenderWholeWorld()
                ? 0f
                : Vector3.Distance(viewPos, CellCentreWorld(o, c));

            float texel = Geometry.AngularError.TexelMetres(o.GetChunkSize(), c.data.heightmapResolution);

            if (_density.TryResolve(c.cell.x, c.cell.z, o.acuityPixels, texel,
                                    distance, fovDeg, screenHeight, o.pixelErrorFloor,
                                    o.densityHysteresis, out float pixelError))
            {
                c.terrain.heightmapPixelError = pixelError;
            }
        }

        /// <summary>
        /// Resolves the live view the density budget is computed against: the focus (or main
        /// camera) position, that camera's vertical field of view and target pixel height.
        /// A noncamera focus retains the main-camera lens fallback. With no camera, uses
        /// 60 degrees and the screen height (1080 pixels when unavailable).
        /// </summary>
        private void ResolveView(out Vector3 position, out float fovDeg, out int screenHeightPixels)
        {
            Transform view = ResolveFocus();
            position = view != null ? view.position : Vector3.zero;

            if (!densityFocusResolved || densityFocus != view ||
                densityFocusCamera == null && !ReferenceEquals(densityFocusCamera, null))
            {
                densityFocus = view;
                densityFocusCamera = view != null ? view.GetComponent<Camera>() : null;
                densityFocusResolved = true;
            }
            Camera cam = densityFocusCamera != null ? densityFocusCamera : focus != null ? Camera.main : null;
            fovDeg = cam != null ? cam.fieldOfView : 60f;
            screenHeightPixels = cam != null && cam.pixelHeight > 0 ? cam.pixelHeight : Screen.height > 0 ? Screen.height : 1080;
        }

        /// <summary>World-space centre of a cell, for the view-to-cell distance.</summary>
        private Vector3 CellCentreWorld(UniverseCreatorObject o, Chunk c)
        {
            TerrainGridLayout layout = o.GetTerrainGrid();
            return layout.Anchor + new Vector3((c.cell.x + 0.5f) * layout.CellSize, 0f,
                (c.cell.z + 0.5f) * layout.CellSize);
        }

        // World-space corner of the first cell in the current extent.
        private Vector3 WorldMinCorner(UniverseCreatorObject o) => o.GetTerrainGrid().MinCorner;

        // Which cell the focus point currently sits over, clamped to the world.
        private Coord FocusCell(UniverseCreatorObject o)
        {
            TerrainGridLayout layout = o.GetTerrainGrid();
            Coord min = layout.Cells.offset;
            Coord max = layout.Cells.Max;
            Transform f = ResolveFocus();
            if (f == null)
                return new Coord(min.x + (layout.Cells.size.x - 1) / 2, min.z + (layout.Cells.size.z - 1) / 2);

            Vector3 position = f.position;
            Coord cell = layout.CellAt(position.x, position.z, Mathf.Max(0.0001f, layout.CellSize));
            return new Coord(Mathf.Clamp(cell.x, min.x, max.x - 1), Mathf.Clamp(cell.z, min.z, max.z - 1));
        }

        private Transform ResolveFocus()
        {
            if (focus != null) return focus;
            Camera main = Camera.main;
            return main != null ? main.transform : null;
        }

        /// <summary>UC-T02-01: cancels this bake's world revision and local workers, without cancelling a newer revision.</summary>
        public void CancelAll()
        {
            generationCompletionPending = false; // UC repair 35: cancellation/replacement cannot announce a retired build as complete.
#if UNITY_EDITOR
            sceneArchiveRestorePending = false;
#endif
            DisposeResidencyCommit(); // UC-T09-04: retire detached uploads before cancelling their holder's generation.
            DisposeFarCommit();
            CancelLanding(landingId); // UC-T09-03: a rebuild/rebind cannot silently reuse a previous landing contract.
            CancelRegionDemands(); // UC-T09-04: no spatial request may survive ownership replacement.
            readinessBindings = null;
            readinessBindingResolved = false;
            if (bakeScheduler != null) bakeScheduler.Cancel(bakeRun); // UC-T02-01: never cancels an already-started replacement revision.
            RetireBakeSnapshot();
            for (int i = 0; i < pool.Count; i++)
            {
                lock (pool[i])
                {
                    if (pool[i].stop != null) pool[i].stop.RequestStop();
                    DisposeCommit(pool[i]); // UC-T02-04: cancellation releases unpublished native staging data.
                    pool[i].pendingScatterCommit?.Dispose(); pool[i].pendingScatterCommit = null; // UC-T06-12
                    if (pool[i].tile != null) pool[i].tile.ReleaseProductMemory();
                    pool[i].tile = null;
                }

                Chunk chunk = pool[i];
                HideWireframe(chunk);
                // UC repair 37: recover the draw flag left by a retired preview while
                // respecting the independent dependency hold.
                if (chunk.terrain != null && !chunk.presentationParked)
                    chunk.terrain.drawHeightmap = true;
            }
            pending.Clear();
#if UNITY_EDITOR
            RetireArchiveCapture();
            RestoreTerrainGrowthLayout(); // Setup can be cancelled before the archive exists.
#endif
            ClearPendingScatter(); // UC-T06-12: cancel only pending replacements; accepted outputs/resources and user edits survive.
            waitingAdmission.Clear(); // UC-T02-08: cancellation must not retain retired cells through demand refresh bookkeeping.

            // A staged settle in flight is abandoned with the work it was finishing; the
            // next real build re-arms it from the top. Leaving it non-zero would let an
            // idle pump resume welding a grid that a cancel just invalidated.
            settlePhase = 0;
        }

        /// <summary>
        /// Requests every generation stop and then blocks until the worker threads have
        /// actually left, or until the timeout expires.
        ///
        /// This is the one place a deliberate main-thread block is correct. A domain
        /// reload tears down the managed heap these workers are reading from, and Unity
        /// will not begin one while it cannot prove the reload is safe - it just posts
        /// the "Hold on… Application.Tick" modal and waits, which is the hang the user
        /// sees after a script edit mid-bake. Requesting a stop is not enough on its own,
        /// because RequestStop only sets a flag the evaluator checks between nodes: the
        /// thread is still live for however long the current node takes.
        ///
        /// The timeout is the safety valve. A node that ignores the stop flag entirely
        /// would otherwise trade a reload hang for a permanent one, so after the budget
        /// expires we give up waiting and let the reload proceed - the worker's results
        /// are discarded either way, since StopRequested gates the assignment to c.tile.
        /// </summary>
        public void CancelAndDrain(int timeoutMs = 2000)
        {
            CancelAll();

            List<Task> live = new List<Task>();
            // UC-T02-02: c.task only names the latest dispatch; include superseded workers still holding real admissions.
            if (bakeScheduler != null) live.AddRange(bakeScheduler.GetOutstandingWorkerTasks());
            for (int i = 0; i < pool.Count; i++)
            {
                Task t = pool[i].task;
                if (t != null && !t.IsCompleted && !live.Contains(t)) live.Add(t);
            }

            if (live.Count > 0)
            {
                try
                {
                    Task.WaitAll(live.ToArray(), timeoutMs);
                }
                catch (System.AggregateException)
                {
                    // A worker that threw already logged it. We are only here to be sure
                    // it is no longer running.
                }
            }

            // Nothing may land after this point: the pool references are about to be
            // wiped by the reload, and a half-applied cell would be adopted next load
            // with generated heights it never actually received.
            for (int i = 0; i < pool.Count; i++)
            {
                pool[i].workerDone = false;
                if (pool[i].tile != null) pool[i].tile.ReleaseProductMemory();
                pool[i].tile = null;

                // The slot accounting is zeroed just below, so every cell must give up
                // its claim to one here or the next build starts already believing a
                // worker is out - which is the stuck-unit freeze all over again.
                pool[i].inFlight = false;
                pool[i].runId++;
            }

            activeWorkers = 0;
        }
    }
}
