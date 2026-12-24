// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Placement.cs - D45 live-Editor placement verbs.
//
//  world_rehydrate_rivers : re-solves the procedural river network from the
//      EXISTING terrains (no terrain regeneration) into RiverChannelRegistry so
//      the overlay, report and read-mode river water objects work after a
//      relaunch. Uses the engine's own GenerationSnapshot / GraphEvaluator /
//      RiverChannelSnapshot / RiverChannelRegistry objects.
//  world_place_lakes [minDepthM] [maxCount] : finds closed basins on the
//      native terrain and places the remaining lakes with the engine's own
//      HydrologyGenerator.SolveLakeContour + UniverseCreatorMenus.SpawnWater.
//  world_place_rivers [role|long|trunk|stray|all] [maxReaches] : hand-places
//      river water objects on the procedural trenches with the engine's own
//      SpawnWater (River preset) + UCRiverPlacementTool.AppendNode in
//      ReadProceduralTrench mode (no dig; depth averaged by the river object).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEditor;
using UniverseCreator;
using UniverseCreator.Editor.Utilities;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Selectors;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        // ------------------------------------------------------------------
        //  world_rehydrate_rivers
        // ------------------------------------------------------------------

        private static Task<bool> pendingRehydrateTask;
        private static GenerationSnapshot pendingRehydrateSnapshot;
        private static TileData pendingRehydrateTile;
        private static GenerationRunId pendingRehydrateRun;
        private static UniverseCreatorObject pendingRehydrateWorld;
        private static double pendingRehydrateStart;
        private static string pendingRehydrateError;
        private static volatile string pendingRehydrateStage = "idle";

        internal static bool PlacementBusy => pendingRehydrateTask != null;

        // Live readiness of the saved world right after a reopen: which cells are accepted, resident and actually drawn.
        public static void WorldReveal()
        {
            GameObject root;
            UniverseCreatorObject world = FindWorld(out root);
            if (world == null) { Debug.LogWarning("[GWTS] place: no world."); return; }
            ChunkManager cm = world.Chunks;
            if (cm == null) { Debug.LogWarning("[GWTS] place: no chunk manager."); return; }
            var sb = new StringBuilder("world_reveal: ");
            int resident = 0, accepted = 0, visible = 0, collReady = 0, depReady = 0, withData = 0, drawn = 0;
            sb.Append("HasWork=" + cm.HasWork + " generating=" + cm.IsGenerating + " hasArchive=" + cm.HasAcceptedTerrainArchive + " diag='" + cm.ReadinessDiagnostic + "' diagRes='" + cm.TerrainResidencyDiagnostic + "' | ");
            {
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                System.Type t = typeof(ChunkManager);
                System.Func<string, object> f = name => { var fi = t.GetField(name, flags); return fi != null ? fi.GetValue(cm) : "?"; };
                object pendingList = f("pending"), rescatter = f("rescatterQueue");
                sb.Append("INT rebuild=" + f("setupDepth") + "/" + cm.IsRebuildingAll + " settle=" + f("settlePhase") + " workers=" + f("activeWorkers") +
                          " pending=" + ((System.Collections.ICollection)pendingList == null ? "?" : ((System.Collections.ICollection)pendingList).Count.ToString()) +
                          " rescatter=" + ((System.Collections.ICollection)rescatter == null ? "?" : ((System.Collections.ICollection)rescatter).Count.ToString()) +
                          " appear=" + f("appearanceWorkPending") + " readRefresh=" + f("readinessRefreshPending") +
                          " residChunk=" + (f("residencyChunk") != null) + " archPending=" + f("sceneArchiveRestorePending") + " built=" + f("built") +
                          " pool=" + ((System.Collections.ICollection)f("pool") == null ? "?" : ((System.Collections.ICollection)f("pool")).Count.ToString()) +
                          " byCell=" + ((System.Collections.IDictionary)f("byCell") == null ? "?" : ((System.Collections.IDictionary)f("byCell")).Count.ToString()) +
                          " archive=" + (f("acceptedTerrainArchive") != null) + " dormant=" + cm.DormantTerrainCount + " | ");
            }
            for (int z = 0; z < 10; z++)
                for (int x = 0; x < 10; x++)
                {
                    ChunkReadinessState st;
                    if (!cm.TryGetChunkReadiness(new Coord(x, z), out st)) continue;
                    if (st.Resident) resident++;
                    if (st.TerrainAccepted) accepted++;
                    if (st.Visible) visible++;
                    if (st.CollisionReady) collReady++;
                    if (st.DependentsReady) depReady++;
                }
            Terrain[] terrains = root.GetComponentsInChildren<Terrain>(true);
            for (int i = 0; i < terrains.Length; i++)
            {
                Terrain t = terrains[i];
                if (t.terrainData != null) withData++;
                if (t.enabled && t.gameObject.activeInHierarchy && t.drawHeightmap) drawn++;
            }
            sb.Append("cells resident=" + resident + " accepted=" + accepted + " visible=" + visible + " collision=" + collReady + " dependents=" + depReady +
                      " | terrains=" + terrains.Length + " withData=" + withData + " drawn=" + drawn);
            Debug.Log("[GWTS] " + sb);
            WriteStatus(sb.ToString());
        }

        internal static void PlacementTick()
        {
            if (pendingRehydrateTask == null) return;
            double elapsed = EditorApplication.timeSinceStartup - pendingRehydrateStart;
            if (!pendingRehydrateTask.IsCompleted)
            {
                WriteStatus("running world_rehydrate_rivers elapsed=" + N((float)elapsed) + "s stage=" + (pendingRehydrateStage ?? ""));
                return;
            }
            Task<bool> task = pendingRehydrateTask;
            pendingRehydrateTask = null;
            FinishRehydrate(task, elapsed);
        }

        public static void WorldRehydrateRivers()
        {
            if (Busy) { Debug.LogWarning("[GWTS] place: editor busy, rehydrate not started."); return; }
            GameObject root;
            UniverseCreatorObject world = FindWorld(out root);
            if (world == null || world.graph == null) { Debug.LogWarning("[GWTS] place: no world/graph in the active scene."); return; }

            pendingRehydrateStart = EditorApplication.timeSinceStartup;
            pendingRehydrateError = null;
            pendingRehydrateStage = "capture";
            try
            {
                // Engine snapshot of the authored graph; the copy is detached so clearing the
                // pushed lake/course inputs below never touches the scene or the graph asset.
                GenerationSnapshot snapshot = GenerationSnapshot.CaptureForDomains(world.graph,
                    NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu, world, false);
                pendingRehydrateSnapshot = snapshot;
                Graph copy = snapshot.Graph;
                int riverNodes = 0;
                for (int i = 0; i < copy.nodes.Count; i++)
                {
                    Generator node = copy.nodes[i];
                    if (node is RiverNetworkNode rn) { rn.SetLakeFootprints(null); riverNodes++; }
                    else if (node is HeightOutputNode ho) ho.SetLakeFootprints(null);
                    if (node is RiverCourseInputNode rc) rc.SetManualCourses(null);
                }
                if (riverNodes == 0)
                {
                    pendingRehydrateStage = "no River Network node in graph";
                    pendingRehydrateSnapshot = null;
                    snapshot.Release();
                    pendingRehydrateTask = Task.FromResult(false);
                    EnsureMonitor();
                    Debug.LogWarning("[GWTS] place: " + pendingRehydrateStage);
                    return;
                }

                GenerationSettings st = snapshot.Settings;
                float worldSpanX = Mathf.Max(1f, st.worldSize.x), worldSpanZ = Mathf.Max(1f, st.worldSize.z);
                float worldHeight = st.worldSize.y > 1f ? st.worldSize.y : st.maxHeightMeters;
                int res = 1024;
                pendingRehydrateRun = world.GenerationScheduler.CurrentRun;
                TileData tile = new TileData(new Coord(0, 0), new CoordRect(0, 0, res, res),
                    new Vector3(st.worldPos.x, st.worldPos.y, st.worldPos.z),
                    new Vector3(worldSpanX, worldHeight, worldSpanZ), worldHeight);
                tile.SetFullWorld(st.worldPos, new Vector3(worldSpanX, worldHeight, worldSpanZ));
                tile.AssignRun(pendingRehydrateRun);
                tile.AttachMemory(world.ProductMemory);
                tile.Bind(new GraphEvaluator(copy));
                pendingRehydrateTile = tile;
                pendingRehydrateWorld = world;

                RiverNetworkNode river = null;
                for (int i = 0; i < copy.nodes.Count; i++) if (copy.nodes[i] is RiverNetworkNode rn) { river = rn; break; }
                pendingRehydrateStage = "river solve " + res + "x" + res;
                Task<bool> work = Task.Run(() =>
                {
                    try
                    {
                        new GraphEvaluator(copy).PullNode(river, 0, tile, new StopToken());
                        pendingRehydrateStage = "solve returned";
                        return true;
                    }
                    catch (Exception error)
                    {
                        pendingRehydrateError = error.ToString();
                        return false;
                    }
                });
                pendingRehydrateTask = work;
                EnsureMonitor();
                Debug.Log("[GWTS] place: world_rehydrate_rivers started (snapshot captured, river node '" + river.id +
                          "' solving " + res + "x" + res + " on a worker; no terrain is touched).");
                WriteStatus("running world_rehydrate_rivers elapsed=0s stage=" + pendingRehydrateStage);
            }
            catch (Exception error)
            {
                pendingRehydrateError = error.ToString();
                pendingRehydrateSnapshot = null;
                pendingRehydrateTile = null;
                pendingRehydrateTask = Task.FromResult(false);
                EnsureMonitor();
                Debug.LogError("[GWTS] place: rehydrate capture failed: " + error);
            }
        }

        private static void FinishRehydrate(Task<bool> task, double elapsed)
        {
            UniverseCreatorObject world = pendingRehydrateWorld;
            TileData tile = pendingRehydrateTile;
            GenerationSnapshot snapshot = pendingRehydrateSnapshot;
            pendingRehydrateTile = null; pendingRehydrateSnapshot = null; pendingRehydrateWorld = null;
            try
            {
                string fail = pendingRehydrateError;
                if (task.IsFaulted) fail = task.Exception != null ? task.Exception.GetBaseException().ToString() : "faulted";
                if (fail != null || !task.IsCompleted || task.IsCanceled || !task.Result)
                {
                    Debug.LogError("[GWTS] place: rehydrate worker failed: " + (fail ?? "canceled"));
                    WriteStatus("done world_rehydrate_rivers FAILED\n" + (fail ?? "canceled"));
                    return;
                }
                if (world == null || tile == null || snapshot == null) { Debug.LogWarning("[GWTS] place: rehydrate lost state."); return; }

                tile.FinishPublications();
                ChannelGraphPublication[] channels = tile.outputs.channelPublications;
                if (channels == null || channels.Length == 0)
                {
                    Debug.LogWarning("[GWTS] place: rehydrate solved no channel publication.");
                    WriteStatus("done world_rehydrate_rivers NO_CHANNELS");
                    return;
                }
                ChannelGraphPublication primary = channels[0];
                for (int i = 0; i < channels.Length; i++) if (channels[i].HasChannelCoverage) { primary = channels[i]; break; }
                Rect bounds = new Rect(primary.OriginX, primary.OriginZ, primary.ResolutionX * primary.CellX, primary.ResolutionZ * primary.CellZ);
                // publicationBounds uses tile.worldPos/worldSize; the publication grid is the authoritative full-world coverage.
                float maxHeight = snapshot.Settings.maxHeightMeters;
                // GWTS D46: publish accepted ground per terrain cell ("chunk:x:z") with the world channel grid.
                // A single whole-world owner shadowed the engine's per-cell companion ground (Texture Graph
                // capture requires ground bounds == terrain bounds and the chunk's own publication key),
                // which left the texture bake Pending after every reopen.
                RiverChannelRegistry.WithdrawOwner(world, "0:rehydrated");
                // GWTS D49: persist the solved channel grid beside the overlay so a later Editor
                // session restores river trenches without a 20-minute re-solve.
                RiverChannelPublicationArchive.Save(world, channels);
                int publishedChunks = 0;
                long bytes = 0L;
                string publishFailure = null;
                Terrain[] cellTerrains = world.GetComponentsInChildren<Terrain>(true);
                for (int i = 0; i < cellTerrains.Length && publishFailure == null; i++)
                {
                    Terrain cell = cellTerrains[i];
                    if (cell == null || cell.terrainData == null || cell.GetComponentInParent<UniverseCreatorObject>(true) != world) continue;
                    int cx, cz;
                    if (!TryParseTerrainCellName(cell.name, out cx, out cz)) { publishFailure = "unnamed terrain '" + cell.name + "'"; break; }
                    Vector3 pos = cell.transform.position, size = cell.terrainData.size;
                    Rect cellBounds = new Rect(pos.x, pos.z, size.x, size.z);
                    int res = cell.terrainData.heightmapResolution;
                    float[,] cellHeights = cell.terrainData.GetHeights(0, 0, res, res);
                    bool[,] cellSurface = cell.terrainData.GetHoles(0, 0, cell.terrainData.holesResolution, cell.terrainData.holesResolution);
                    float[,] cellRelief = BuildCellTrenchRelief(primary, cellBounds, pos.y, size.y, cellHeights, res, maxHeight);
                    long cellBytes = ((long)cellHeights.LongLength + (cellRelief != null ? cellRelief.LongLength : 0L)) * (sizeof(float) + sizeof(bool)) + (cellSurface != null ? cellSurface.LongLength : 0L);
                    ProductMemoryBudget.Lease cellMemory = GraphPublicationCommit.PrepareGround(world, channels, cellBytes);
                    string key = "chunk:" + cx + ":" + cz;
                    RiverChannelSnapshot cellSnapshot = new RiverChannelSnapshot(pendingRehydrateRun, key, cellBounds, channels,
                        cellHeights, pos.y, size.y, cellSurface, cellRelief);
                    if (!RiverChannelRegistry.ReplaceOwned(world.GenerationScheduler, pendingRehydrateRun, key, cellBounds, channels, cellMemory, cellSnapshot, world, world.graph))
                    { publishFailure = "scheduler rejected '" + key + "'"; break; }
                    bytes += cellBytes;
                    publishedChunks++;
                }
                bool accepted = publishFailure == null && publishedChunks > 0;

                // Verification: count how many overlay reach stations now resolve a committed trench section.
                RiverNetworkDiagnostics.Snapshot diag = RiverNetworkDiagnostics.EnsureLoaded();
                int reachStations = 0, validStations = 0;
                if (diag != null && diag.reachStarts != null && diag.reachStarts.Length > 1)
                {
                    int count = diag.reachStarts.Length - 1;
                    int step = Mathf.Max(1, count / 400);
                    for (int r = 0; r < count; r += step)
                    {
                        int a = diag.reachStarts[r], b = diag.reachStarts[r + 1];
                        if (b - a < 2) continue;
                        for (int s = a; s < b; s += Mathf.Max(1, (b - a) / 4))
                        {
                            reachStations++;
                            if (RiverChannelRegistry.TrySampleCommitted(world, diag.reachWorld[s * 3], diag.reachWorld[s * 3 + 2], 0, out _, out _)) validStations++;
                        }
                    }
                }
                var sb = new StringBuilder();
                sb.AppendLine("world_rehydrate_rivers " + (accepted ? "OK" : (publishFailure != null ? "REJECTED (" + publishFailure + ")" : "REJECTED")) + " elapsed=" + N((float)elapsed) + "s");
                sb.AppendLine("bounds=" + N(bounds.xMin) + ".." + N(bounds.xMax) + " x " + N(bounds.yMin) + ".." + N(bounds.yMax) + " channels=" + channels.Length + " publishedChunks=" + publishedChunks + " bytes=" + bytes);
                if (diag != null)
                    sb.AppendLine("overlay: reaches=" + diag.reachStarts.Length + " long=" + diag.longRivers + " stray=" + diag.strayRivers + " side=" + diag.sideRivers + " streams=" + diag.streamCount + " delta=" + diag.deltaCount +
                                  " reachWorldPts=" + (diag.reachWorld != null ? diag.reachWorld.Length / 3 : 0) + " carvedCells=" + diag.carvedCells + " deepestCut=" + N(diag.deepestCutM) + " widest=" + N(diag.widestM));
                sb.AppendLine("verified stations=" + validStations + "/" + reachStations);
                Debug.Log("[GWTS] place: " + sb.ToString().Replace("\r", ""));
                WriteStatus(sb.ToString());
            }
            catch (Exception error)
            {
                Debug.LogError("[GWTS] place: rehydrate commit failed: " + error);
                WriteStatus("done world_rehydrate_rivers FAILED\n" + error);
            }
            finally
            {
                if (tile != null) tile.ReleaseProductMemory();
                if (snapshot != null) snapshot.Release();
            }
        }

        private static long GroundBytes(float[,] heights)
        {
            return heights == null ? 0L : (long)heights.LongLength * (sizeof(float) + sizeof(bool));
        }

        // Parses "Terrain_<x>_<z>" (the same cell naming the engine's AdoptExistingCells uses).
        private static bool TryParseTerrainCellName(string name, out int cx, out int cz)
        {
            cx = 0; cz = 0;
            if (string.IsNullOrEmpty(name) || !name.StartsWith("Terrain_")) return false;
            string body = name.Substring(8);
            int split = body.IndexOf('_');
            if (split <= 0 || split >= body.Length - 1) return false;
            return int.TryParse(body.Substring(0, split), out cx) && int.TryParse(body.Substring(split + 1), out cz);
        }

        // GWTS D46: per-cell surviving trench relief, sampled from the rehydrated solver's reference
        // ground and channel depths so river water objects can reconcile the actual cut. Normalized to
        // the world height, matching HeightOutputNode's trenchRelief convention.
        private static float[,] BuildCellTrenchRelief(ChannelGraphPublication channel, Rect cellBounds, float baseY, float height, float[,] cellHeights, int res, float maxHeight)
        {
            if (channel == null || channel.ReferenceGround == null || cellHeights == null || res < 2) return null;
            float[,] relief = new float[res, res];
            float scale = 1f / Mathf.Max(1f, maxHeight);
            bool any = false;
            for (int zi = 0; zi < res; zi++)
            {
                float z = cellBounds.yMin + cellBounds.height * zi / (res - 1);
                for (int xi = 0; xi < res; xi++)
                {
                    float x = cellBounds.xMin + cellBounds.width * xi / (res - 1);
                    float gx = (x - channel.OriginX) / Mathf.Max(1e-6f, channel.CellX), gz = (z - channel.OriginZ) / Mathf.Max(1e-6f, channel.CellZ);
                    int ix = Mathf.Clamp(Mathf.RoundToInt(gx), 0, channel.ResolutionX - 1), iz = Mathf.Clamp(Mathf.RoundToInt(gz), 0, channel.ResolutionZ - 1);
                    int c = iz * channel.ResolutionX + ix;
                    float reference = channel.ReferenceOriginY + channel.ReferenceGround[c] * channel.ReferenceHeight;
                    float ground = baseY + cellHeights[zi, xi] * height;
                    float cut = reference - ground;
                    if (cut > 0.25f) { relief[zi, xi] = Mathf.Clamp01(cut * scale); any = true; }
                }
            }
            return any ? relief : null;
        }

        private static Dictionary<long, Terrain> WorldTerrainMap(UniverseCreatorObject world)
        {
            var map = new Dictionary<long, Terrain>();
            if (world == null) return map;
            float chunk = Mathf.Max(1f, world.GetChunkSize());
            Terrain[] all = Terrain.activeTerrains;
            for (int i = 0; i < all.Length; i++)
            {
                Terrain t = all[i];
                if (t == null || t.terrainData == null || t.GetComponentInParent<UniverseCreatorObject>(true) != world) continue;
                Vector3 p = t.transform.position;
                long key = ((long)Mathf.RoundToInt(p.x / chunk) << 32) ^ (uint)Mathf.RoundToInt(p.z / chunk);
                map[key] = t;
            }
            return map;
        }

        private static bool TryWorldGround(Dictionary<long, Terrain> map, float chunk, float x, float z, out float y)
        {
            y = 0f;
            if (map == null || map.Count == 0) return false;
            long key = ((long)Mathf.FloorToInt(x / chunk) << 32) ^ (uint)Mathf.FloorToInt(z / chunk);
            if (!map.TryGetValue(key, out Terrain t) || t == null) return false;
            Vector3 origin = t.transform.position, size = t.terrainData.size;
            if (x < origin.x || z < origin.z || x > origin.x + size.x || z > origin.z + size.z) return false;
            y = origin.y + t.terrainData.GetInterpolatedHeight((x - origin.x) / size.x, (z - origin.z) / size.z);
            return !float.IsNaN(y) && !float.IsInfinity(y);
        }

        private static float[,] BuildNativeHeightsGrid(UniverseCreatorObject world, Rect bounds, int res, float maxHeight)
        {
            float[,] grid = new float[res, res];
            Dictionary<long, Terrain> map = WorldTerrainMap(world);
            float chunk = Mathf.Max(1f, world.GetChunkSize());
            for (int zi = 0; zi < res; zi++)
            {
                float z = bounds.yMin + bounds.height * zi / (res - 1);
                for (int xi = 0; xi < res; xi++)
                {
                    float x = bounds.xMin + bounds.width * xi / (res - 1);
                    float y;
                    grid[zi, xi] = TryWorldGround(map, chunk, x, z, out y) ? Mathf.Clamp01(y / Mathf.Max(1f, maxHeight)) : 0f;
                }
            }
            return grid;
        }

        // ------------------------------------------------------------------
        //  world_place_lakes [minDepthM] [maxCount]
        // ------------------------------------------------------------------

        public static void WorldPlaceLakes(string[] parts)
        {
            if (Busy) { Debug.LogWarning("[GWTS] place: editor busy, lakes not placed."); return; }
            GameObject root;
            UniverseCreatorObject world = FindWorld(out root);
            if (world == null) { Debug.LogWarning("[GWTS] place: no world in the active scene."); return; }
            float minDepth = F(parts, 1, 0.04f * WorldMaxHeightMetres);
            int maxCount = Mathf.Max(0, Mathf.RoundToInt(F(parts, 2, 10f)));
            float minArea = Mathf.Max(10000f, F(parts, 3, 150000f));
            const float maxArea = 900000f;
            float maxHeight = Mathf.Max(1f, world.maxHeightMeters);
            float seaLevelM = SeaLevel * maxHeight;
            Dictionary<long, Terrain> map = WorldTerrainMap(world);
            float chunk = Mathf.Max(1f, world.GetChunkSize());
            if (map.Count == 0) { Debug.LogWarning("[GWTS] place: no live terrains under the world."); return; }
            Vector3 worldMin = world.transform.position;
            Vector3 worldSize = world.GetWorldSize();
            float spanX = worldSize.x, spanZ = worldSize.z;
            Bounds worldBounds = new Bounds(new Vector3(worldMin.x + spanX * 0.5f, worldMin.y + maxHeight * 0.5f, worldMin.z + spanZ * 0.5f),
                new Vector3(spanX, maxHeight, spanZ));
            HydrologyGenerator.GroundSampler ground = (x, z) =>
            {
                float y;
                return TryWorldGround(map, chunk, x, z, out y) ? y : float.PositiveInfinity;
            };

            Transform waterRoot = world.transform.Find("WaterSystem");
            var existingRings = new List<Vector2[]>();
            var existingBoxes = new List<Bounds>();
            int highestLakeIndex = 0;
            if (waterRoot != null)
            {
                UCWaterBody[] bodies = waterRoot.GetComponentsInChildren<UCWaterBody>(true);
                for (int i = 0; i < bodies.Length; i++)
                {
                    UCWaterBody b = bodies[i];
                    if (b == null || b.kind != WaterBodyKind.Lake) continue;
                    if (b.name.StartsWith("Lake ", StringComparison.Ordinal))
                    {
                        int index;
                        if (int.TryParse(b.name.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
                            highestLakeIndex = Mathf.Max(highestLakeIndex, index);
                    }
                    Vector2[] ring; Bounds box;
                    if (b.TryGetWorldFootprint(out ring, out box) && ring != null && ring.Length >= 3)
                    { existingRings.Add(ring); existingBoxes.Add(box); }
                }
            }
            if (highestLakeIndex == 0 && existingRings.Count > 0) highestLakeIndex = existingRings.Count;

            // Closed basins on the native terrain: priority-flood depression fill, then components of ponded depth.
            const int GridN = 256;
            float cell = Mathf.Min(spanX, spanZ) / GridN;
            float ox = worldMin.x + (spanX - cell * GridN) * 0.5f, oz = worldMin.z + (spanZ - cell * GridN) * 0.5f;
            float[] h = new float[GridN * GridN];
            for (int j = 0; j < GridN; j++)
                for (int i = 0; i < GridN; i++)
                {
                    float x = ox + (i + 0.5f) * cell, z = oz + (j + 0.5f) * cell;
                    float y;
                    h[j * GridN + i] = TryWorldGround(map, chunk, x, z, out y) ? y : 0f;
                }
            float[] filled = PriorityFlood(h, GridN);

            bool[] seen = new bool[GridN * GridN];
            var seeds = new List<BasinSeed>();
            int[] queue = new int[GridN * GridN];
            for (int start = 0; start < h.Length; start++)
            {
                if (seen[start] || filled[start] - h[start] <= 1f) continue;
                int head = 0, tail = 0; queue[tail++] = start; seen[start] = true;
                float fillMax = float.MinValue, lowest = float.MaxValue; int lowestIndex = start, count = 0; bool edge = false;
                while (head < tail)
                {
                    int c = queue[head++]; count++;
                    int ci = c % GridN, cj = c / GridN;
                    if (ci <= 0 || cj <= 0 || ci >= GridN - 1 || cj >= GridN - 1) edge = true;
                    if (filled[c] > fillMax) fillMax = filled[c];
                    if (h[c] < lowest) { lowest = h[c]; lowestIndex = c; }
                    for (int k = 0; k < 4; k++)
                    {
                        int ni = ci + (k == 0 ? -1 : k == 1 ? 1 : 0), nj = cj + (k == 2 ? -1 : k == 3 ? 1 : 0);
                        if (ni < 0 || nj < 0 || ni >= GridN || nj >= GridN) continue;
                        int n = nj * GridN + ni;
                        if (!seen[n] && filled[n] - h[n] > 1f) { seen[n] = true; queue[tail++] = n; }
                    }
                }
                if (edge) continue;
                if (fillMax <= seaLevelM + 1f) continue;
                float area = count * cell * cell;
                if (area < minArea * 0.4f || area > maxArea * 8f) continue;
                seeds.Add(new BasinSeed
                {
                    x = ox + (lowestIndex % GridN + 0.5f) * cell, z = oz + (lowestIndex / GridN + 0.5f) * cell,
                    ground = lowest, spill = fillMax, approxArea = area, depth = fillMax - lowest
                });
            }
            seeds.Sort((a, b) => b.depth.CompareTo(a.depth));

            var report = new StringBuilder();
            report.AppendLine("world_place_lakes candidates=" + seeds.Count + " existingLakes=" + existingRings.Count + " minDepth=" + N(minDepth) + " sea=" + N(seaLevelM));
            int placed = 0;
            int rejectedSmall = 0, rejectedLarge = 0, rejectedShallow = 0, rejectedOverlap = 0, rejectedNoContour = 0, rejectedRim = 0;
            for (int s = 0; s < seeds.Count && placed < maxCount; s++)
            {
                BasinSeed seed = seeds[s];
                Vector3 centre = new Vector3(seed.x, seed.ground, seed.z);
                float fillLevel, area;
                Polyline outline = HydrologyGenerator.SolveLakeContour(ground, worldBounds, centre, maxArea, out fillLevel, out area);
                string label = "seed (" + N(seed.x) + "," + N(seed.z) + ") ground " + N(seed.ground) + " spill " + N(seed.spill) + " approxArea " + Mathf.RoundToInt(seed.approxArea);
                if (outline == null || outline.Count < 3) { rejectedNoContour++; report.AppendLine("  reject no contour: " + label); continue; }
                if (area < minArea) { rejectedSmall++; report.AppendLine("  reject small " + Mathf.RoundToInt(area) + " m2: " + label); continue; }
                if (area > maxArea) { rejectedLarge++; report.AppendLine("  reject large " + Mathf.RoundToInt(area) + " m2: " + label); continue; }
                if (fillLevel <= seaLevelM + 1f) { rejectedRim++; report.AppendLine("  reject at/below sea " + N(fillLevel) + ": " + label); continue; }

                var ring = new Vector2[outline.Count];
                var box = new Bounds(new Vector3(centre.x + outline.points[0].x, 0f, centre.z + outline.points[0].z), Vector3.zero);
                float deepest = float.MaxValue;
                for (int p = 0; p < ring.Length; p++)
                {
                    float wx = centre.x + outline.points[p].x, wz = centre.z + outline.points[p].z;
                    ring[p] = new Vector2(wx, wz);
                    box.Encapsulate(new Vector3(wx, 0f, wz));
                }
                // Water never floats: the ground just OUTSIDE the shore ring must be at the waterline or above it.
                // Ring vertices sit on the wet-cell boundary (ground below fill inside), so probe a short step outward.
                float rimMin = float.MaxValue;
                for (int p = 0; p < ring.Length; p++)
                {
                    float dx = ring[p].x - centre.x, dz = ring[p].y - centre.z;
                    float len = Mathf.Sqrt(dx * dx + dz * dz);
                    if (len < 1e-3f) continue;
                    float rim; if (TryWorldGround(map, chunk, ring[p].x + dx / len * 12f, ring[p].y + dz / len * 12f, out rim)) rimMin = Mathf.Min(rimMin, rim);
                }
                if (float.IsInfinity(rimMin)) rimMin = fillLevel;
                for (int gz = 0; gz < 24; gz++)
                    for (int gx = 0; gx < 24; gx++)
                    {
                        float wx = Mathf.Lerp(box.min.x, box.max.x, (gx + 0.5f) / 24f), wz = Mathf.Lerp(box.min.z, box.max.z, (gz + 0.5f) / 24f);
                        if (!SplineOperations.ContainsXZ(outline, wx - centre.x, wz - centre.z)) continue;
                        float gy; if (TryWorldGround(map, chunk, wx, wz, out gy)) deepest = Mathf.Min(deepest, gy);
                    }
                if (float.IsInfinity(deepest)) deepest = seed.ground;
                float basinDepth = fillLevel - deepest;
                // D48: the contour solver's fill level comes from a coarse grid and can sit a few metres
                // above the native ground just outside the traced shore. Water must never float, so lower
                // the water plane to the lowest rim contact (max 15 m and never below the depth gate)
                // instead of rejecting a real basin with a slightly coarse rim.
                float originalFill = fillLevel;
                if (rimMin < fillLevel - 1.5f)
                {
                    float maxDrop = Mathf.Min(15f, basinDepth - minDepth);
                    float drop = fillLevel - rimMin;
                    if (drop > 0f && drop <= maxDrop && maxDrop > 0f) { fillLevel = rimMin - 0.25f; basinDepth = fillLevel - deepest; }
                }
                if (basinDepth < minDepth) { rejectedShallow++; report.AppendLine("  reject shallow depth " + N(basinDepth) + " m, area " + Mathf.RoundToInt(area) + " m2, fill " + N(fillLevel) + ": " + label); continue; }
                // Water never floats: after any rim adjustment the ground all along the shore ring is at the waterline or above it.
                if (rimMin < fillLevel - 1.5f) { rejectedRim++; report.AppendLine("  reject rim below level (" + N(rimMin) + " < " + N(fillLevel) + "): " + label); continue; }
                if (originalFill - fillLevel > 0.01f) label += " (level lowered " + N(originalFill - fillLevel) + " m to rim)";
                bool overlaps = false;
                for (int e = 0; e < existingRings.Count && !overlaps; e++)
                {
                    if (!BoxesOverlap2D(box, existingBoxes[e])) continue;
                    if (SplineOperations.ContainsXZ(outline, existingBoxes[e].center.x - centre.x, existingBoxes[e].center.z - centre.z)) overlaps = true;
                    for (int e2 = 0; e2 < existingRings[e].Length && !overlaps; e2 += Mathf.Max(1, existingRings[e].Length / 24))
                        if (SplineOperations.ContainsXZ(outline, existingRings[e][e2].x - centre.x, existingRings[e][e2].y - centre.z)) overlaps = true;
                }
                if (overlaps) { rejectedOverlap++; continue; }

                int lakeNumber = highestLakeIndex + 1;
                UCWaterBody lake = UniverseCreatorMenus.SpawnWater(UniverseCreatorMenus.WaterPreset.Lake, waterRoot);
                if (lake == null) { report.AppendLine("  spawn returned null"); continue; }
                lake.name = "Lake " + lakeNumber;
                lake.SetKindOnce(WaterBodyKind.Lake);
                lake.digTerrain = false;
                lake.onRegenerate = UCWaterBody.ProceduralResponse.HoldPlacement;
                lake.placementSaved = true;
                lake.outline = outline;
                float spanA = Mathf.Max(0.5f, box.size.x), spanB = Mathf.Max(0.5f, box.size.z);
                lake.lakeFormation = LakeFormationMath.Select(world.seed, centre, basinDepth, area,
                    Mathf.Max(spanA, spanB) / Mathf.Min(spanA, spanB), false);
                lake.digDepthMetres = Mathf.Max(lake.digDepthMetres, basinDepth);
                lake.transform.SetParent(waterRoot != null ? waterRoot : lake.transform.parent, false);
                lake.transform.position = new Vector3(centre.x, fillLevel - lake.surfaceOffsetMetres, centre.z);
                lake.gameObject.SetActive(true);
                lake.Rebuild();
                highestLakeIndex = lakeNumber;
                placed++;
                existingRings.Add(ring); existingBoxes.Add(box);
                float surfaceY = lake.SurfaceWorldY();
                report.AppendLine("  PLACED " + lake.name + " surface " + N(surfaceY) + " m fill " + N(fillLevel) + " m area " + Mathf.RoundToInt(area) +
                                  " m2 depth " + N(basinDepth) + " m formation " + lake.lakeFormation + " pos (" + N(centre.x) + "," + N(centre.z) + ") rimMin " + N(rimMin));
            }
            report.AppendLine("placed=" + placed + " rejected noContour=" + rejectedNoContour + " small=" + rejectedSmall + " large=" + rejectedLarge +
                              " shallow=" + rejectedShallow + " rim=" + rejectedRim + " overlap=" + rejectedOverlap);
            Debug.Log("[GWTS] place: " + report.ToString().Replace("\r", ""));
            WriteStatus(report.ToString());
        }

        private struct BasinSeed
        {
            public float x, z, ground, spill, approxArea, depth;
        }

        private static bool BoxesOverlap2D(Bounds a, Bounds b)
        {
            return a.min.x <= b.max.x && a.max.x >= b.min.x && a.min.z <= b.max.z && a.max.z >= b.min.z;
        }

        // Barnes priority-flood: fills every depression to its spill level; filled > ground exactly inside closed depressions.
        private static float[] PriorityFlood(float[] h, int n)
        {
            int count = n * n;
            float[] filled = new float[count];
            bool[] closed = new bool[count];
            for (int i = 0; i < count; i++) filled[i] = float.MaxValue;
            int[] heapCell = new int[count];
            float[] heapKey = new float[count];
            int size = 0;
            Action<int> push = c =>
            {
                int i = size++;
                heapCell[i] = c; heapKey[i] = filled[c];
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (heapKey[parent] <= heapKey[i]) break;
                    int tc = heapCell[parent]; float tk = heapKey[parent];
                    heapCell[parent] = heapCell[i]; heapKey[parent] = heapKey[i];
                    heapCell[i] = tc; heapKey[i] = tk;
                    i = parent;
                }
            };
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                {
                    if (x != 0 && z != 0 && x != n - 1 && z != n - 1) continue;
                    int c = z * n + x;
                    if (closed[c]) continue;
                    closed[c] = true; filled[c] = h[c]; push(c);
                }
            while (size > 0)
            {
                int c = heapCell[0];
                size--;
                if (size > 0)
                {
                    heapCell[0] = heapCell[size]; heapKey[0] = heapKey[size];
                    int i = 0;
                    while (true)
                    {
                        int l = i * 2 + 1, r = l + 1, m = i;
                        if (l < size && heapKey[l] < heapKey[m]) m = l;
                        if (r < size && heapKey[r] < heapKey[m]) m = r;
                        if (m == i) break;
                        int tc = heapCell[m]; float tk = heapKey[m];
                        heapCell[m] = heapCell[i]; heapKey[m] = heapKey[i];
                        heapCell[i] = tc; heapKey[i] = tk;
                        i = m;
                    }
                }
                int ci = c % n, cj = c / n;
                for (int k = 0; k < 4; k++)
                {
                    int ni = ci + (k == 0 ? -1 : k == 1 ? 1 : 0), nj = cj + (k == 2 ? -1 : k == 3 ? 1 : 0);
                    if (ni < 0 || nj < 0 || ni >= n || nj >= n) continue;
                    int nb = nj * n + ni;
                    if (closed[nb]) continue;
                    closed[nb] = true;
                    filled[nb] = Mathf.Max(h[nb], filled[c]);
                    push(nb);
                }
            }
            return filled;
        }

        // ------------------------------------------------------------------
        //  world_trench_probe [maxDetail] [roleFilter]
        //  GWTS D50 diagnostic: compares the committed/archived channel grid with the
        //  saved native terrain at every overlay station. Tells a narrow-bank relief
        //  miss (terrain cut exists, banks close to bed) from a terrain/solve mismatch
        //  (no cut at the station at all).
        // ------------------------------------------------------------------
        public static void WorldTrenchProbe(string[] parts)
        {
            if (Busy) { Debug.LogWarning("[GWTS] place: editor busy, probe skipped."); return; }
            GameObject root;
            UniverseCreatorObject world = FindWorld(out root);
            if (world == null) { Debug.LogWarning("[GWTS] place: no world in the active scene."); return; }
            RiverNetworkDiagnostics.Snapshot diag = RiverNetworkDiagnostics.EnsureLoaded();
            if (diag == null || diag.reachStarts == null || diag.reachStarts.Length < 2 || diag.reachWorld == null)
            {
                Debug.LogWarning("[GWTS] place: no river overlay snapshot in this Editor session.");
                return;
            }
            int maxDetail = Mathf.Max(0, Mathf.RoundToInt(F(parts, 1, 12f)));
            int roleFilter = Mathf.RoundToInt(F(parts, 2, 0f));
            ChannelGraphPublication[] archive = RiverChannelPublicationArchive.TryGet(world);
            bool hasArchive = false;
            if (archive != null) for (int i = 0; i < archive.Length; i++) if (archive[i] != null && archive[i].HasChannelCoverage && archive[i].ReferenceGround != null) { hasArchive = true; break; }
            Dictionary<long, Terrain> map = WorldTerrainMap(world);
            float chunk = Mathf.Max(1f, world.GetChunkSize());

            int[] totalByRole = new int[8], validByRole = new int[8];
            int total = 0, valid = 0, noChannel = 0, noTrench = 0, missing = 0, outlet = 0, other = 0;
            int cutPresent = 0, cutNone = 0, flatFloor = 0, profileNone = 0, terraMissing = 0;
            int[] wideOk = new int[4];
            var sb = new StringBuilder();
            sb.AppendLine("world_trench_probe archive=" + hasArchive + " roleFilter=" + roleFilter);
            int reaches = diag.reachStarts.Length - 1;
            int detail = 0;
            for (int r = 0; r < reaches; r++)
            {
                int role = diag.reachRoles != null && r < diag.reachRoles.Length ? diag.reachRoles[r] : 0;
                if (roleFilter != 0 && role != roleFilter) continue;
                int a = diag.reachStarts[r], b = diag.reachStarts[r + 1];
                if (b - a < 2) continue;
                for (int s = a; s < b; s++)
                {
                    float x = diag.reachWorld[s * 3], z = diag.reachWorld[s * 3 + 2];
                    total++;
                    if (role >= 0 && role < 8) totalByRole[role]++;
                    if (RiverChannelRegistry.TrySampleCommitted(world, x, z, 0, out _, out RiverChannelValidity v))
                    {
                        valid++;
                        if (role >= 0 && role < 8) validByRole[role]++;
                        continue;
                    }
                    if (v == RiverChannelValidity.NoChannel) { noChannel++; continue; }
                    if (v == RiverChannelValidity.MissingGround) { missing++; continue; }
                    if (v == RiverChannelValidity.OutletLevelMismatch) { outlet++; continue; }
                    if (v != RiverChannelValidity.NoTrench) { other++; continue; }
                    noTrench++;
                    RiverChannelSnapshot snap = null;
                    if (!RiverChannelRegistry.TryGetCommittedSnapshot(world, x, z, out snap) || snap == null) { profileNone++; continue; }
                    if (!snap.FindProfile(x, z, 0f, out RiverChannelSnapshot.Candidate prof)) { profileNone++; continue; }
                    float terrainC;
                    if (!TryWorldGround(map, chunk, x, z, out terrainC)) { terraMissing++; continue; }
                    float nx = -prof.Direction.y, nz = prof.Direction.x;
                    float terrainL, terrainR, terrainL1, terrainR1;
                    bool hasL = TryWorldGround(map, chunk, x + nx * prof.Width, z + nz * prof.Width, out terrainL);
                    bool hasR = TryWorldGround(map, chunk, x - nx * prof.Width, z - nz * prof.Width, out terrainR);
                    float cellM = 19.55f;
                    bool hasL1 = TryWorldGround(map, chunk, x + nx * cellM, z + nz * cellM, out terrainL1);
                    bool hasR1 = TryWorldGround(map, chunk, x - nx * cellM, z - nz * cellM, out terrainR1);
                    float relief = hasL && hasR ? Mathf.Min(terrainL, terrainR) - terrainC : 0f;
                    float relief1 = hasL1 && hasR1 ? Mathf.Min(terrainL1, terrainR1) - terrainC : 0f;
                    float cutC = prof.ReferenceY - terrainC;
                    float cutBank = hasL && hasR ? prof.ReferenceY - Mathf.Min(terrainL, terrainR) : 0f;
                    if (cutC > 0.25f) cutPresent++; else cutNone++;
                    if (relief <= 0.01f) flatFloor++;
                    // GWTS D50: does a wider bank footprint close? (how wide is the real trench)
                    float[] kw = { 10f, 20f, 40f, 60f };
                    for (int q = 0; q < kw.Length; q++)
                    {
                        float gl, gr;
                        bool hl = TryWorldGround(map, chunk, prof.Centre.x + nx * kw[q], prof.Centre.y + nz * kw[q], out gl);
                        bool hr = TryWorldGround(map, chunk, prof.Centre.x - nx * kw[q], prof.Centre.y - nz * kw[q], out gr);
                        if (hl && hr && Mathf.Min(gl, gr) - terrainC > 1e-4f) { wideOk[q]++; break; }
                    }
                    if (detail < maxDetail)
                    {
                        detail++;
                        snap.TryRelief(x, z, out float surv);
                        RiverChannelRegistry.TrySampleGround(world, x, z, out float bedCommitted, out _);
                        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                            "  r{0} s{1} ({2:0.0},{3:0.0}) role={4} w={5:0.00} d={6:0.00} ref={7:0.00} fix={8} terrC={9:0.00} cutC={10:0.00} bankCut={11:0.00} relief={12:0.000} relief19={13:0.000} survCut={14:0.000} bedCommitted={15:0.00} relCommitted={16:0.000}",
                            r + 1, s - a, x, z, role, prof.Width, prof.Depth, prof.ReferenceY,
                            RiverChannelSnapshot.Finite(prof.FixedSurface) ? prof.FixedSurface.ToString("0.00", CultureInfo.InvariantCulture) : "nan",
                            terrainC, cutC, cutBank, relief, relief1, surv, bedCommitted, Mathf.Min(terrainL, terrainR) - bedCommitted));
                        if (detail <= 3)
                        {
                            var xs = new StringBuilder("    cross cut@[");
                            float[] offs = { -30f, -19.55f, -12f, -8f, -4f, -2f, -1f, 0f, 1f, 2f, 4f, 8f, 12f, 19.55f, 30f };
                            for (int q = 0; q < offs.Length; q++)
                            {
                                float o = offs[q];
                                float g;
                                if (TryWorldGround(map, chunk, prof.Centre.x + nx * o, prof.Centre.y + nz * o, out g))
                                    xs.Append(string.Format(CultureInfo.InvariantCulture, "{0}:{1:0.00} ", o, prof.ReferenceY - g));
                                else xs.Append(o.ToString("0.#", CultureInfo.InvariantCulture)).Append(":-- ");
                            }
                            xs.Append("] centre=(" + prof.Centre.x.ToString("0.0", CultureInfo.InvariantCulture) + "," + prof.Centre.y.ToString("0.0", CultureInfo.InvariantCulture) + ")");
                            sb.AppendLine(xs.ToString());
                            if (detail <= 3)
                            {
                                // Where is the deepest actual cut nearby (coarse-cell centres, 5x5)?
                                const float org = -10000f, cell = 19.55034f;
                                int cix = Mathf.RoundToInt((x - org) / cell), ciz = Mathf.RoundToInt((z - org) / cell);
                                float bestCut = float.MinValue; int bdx = 0, bdz = 0;
                                for (int dz = -2; dz <= 2; dz++) for (int dx = -2; dx <= 2; dx++)
                                {
                                    float gx = org + (cix + dx) * cell, gz = org + (ciz + dz) * cell, g;
                                    if (!TryWorldGround(map, chunk, gx, gz, out g)) continue;
                                    float cut = prof.ReferenceY - g;
                                    if (cut > bestCut) { bestCut = cut; bdx = dx; bdz = dz; }
                                }
                                float f1, f2;
                                TryWorldGround(map, chunk, x + nx * 100f, z + nz * 100f, out f1);
                                TryWorldGround(map, chunk, x - nx * 100f, z - nz * 100f, out f2);
                                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                                    "    trench centre search: best cut={0:0.00} at cell centre offset ({1},{2}) = {3:0.0} m from station; cut@+100m={4:0.00} cut@-100m={5:0.00}",
                                    bestCut, bdx, bdz, Mathf.Sqrt(bdx * bdx + bdz * bdz) * cell, prof.ReferenceY - f1, prof.ReferenceY - f2));
                            }
                        }
                    }
                }
            }
            sb.AppendLine("stations total=" + total + " valid=" + valid + " noChannel=" + noChannel + " noTrench=" + noTrench + " missingGround=" + missing + " outlet=" + outlet + " other=" + other);
            sb.AppendLine("noTrench breakdown: cutPresent=" + cutPresent + " cutNone=" + cutNone + " flatFloor=" + flatFloor + " profileNone=" + profileNone + " terrainMissing=" + terraMissing);
            sb.AppendLine("wide-closure (bank at +-k higher than bed): k10=" + wideOk[0] + " k20=" + wideOk[1] + " k40=" + wideOk[2] + " k60=" + wideOk[3]);
            var roles = new StringBuilder("roles:");
            for (int k = 1; k < 8; k++) if (totalByRole[k] > 0) roles.Append(" r").Append(k).Append("=").Append(validByRole[k]).Append("/").Append(totalByRole[k]);
            sb.AppendLine(roles.ToString());
            Debug.Log("[GWTS] place: " + sb.ToString().Replace("\r", ""));
            WriteStatus(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  world_place_rivers [long|trunk|stray|side|stream|delta|all] [maxReaches] [nodeSpacingM]
        // ------------------------------------------------------------------

        public static void WorldPlaceRivers(string[] parts)
        {
            if (Busy) { Debug.LogWarning("[GWTS] place: editor busy, rivers not placed."); return; }
            GameObject root;
            UniverseCreatorObject world = FindWorld(out root);
            if (world == null) { Debug.LogWarning("[GWTS] place: no world in the active scene."); return; }
            RiverNetworkDiagnostics.Snapshot diag = RiverNetworkDiagnostics.EnsureLoaded();
            if (diag == null || diag.reachStarts == null || diag.reachStarts.Length < 2 || diag.reachWorld == null || diag.reachWorld.Length < 6)
            {
                Debug.LogWarning("[GWTS] place: no river overlay snapshot in this Editor session. Run world_rehydrate_rivers first.");
                return;
            }
            string mode = parts.Length > 1 ? parts[1].ToLowerInvariant() : "long";
            int maxReaches = Mathf.Max(1, Mathf.RoundToInt(F(parts, 2, 4f)));
            // GWTS D49: overlay stations are adjacent solve cells (~19.55 m). A wider spacing makes the
            // spline cut across bends and leave the carved trench, so the default follows every station;
            // the minimum is 5 m (the river tessellation step) rather than 60 m.
            float spacing = Mathf.Max(5f, F(parts, 3, 15f));
            int wantRole = mode == "long" ? 2 : mode == "trunk" ? 1 : mode == "stray" ? 6 : mode == "side" ? 3 : mode == "stream" ? 4 : mode == "delta" ? 5 : 0;
            Transform waterRoot = world.transform.Find("WaterSystem");
            float chunk = Mathf.Max(1f, world.GetChunkSize());
            Dictionary<long, Terrain> map = WorldTerrainMap(world);

            var report = new StringBuilder();
            report.AppendLine("world_place_rivers mode=" + mode + " spacing=" + N(spacing) + " m");
            int reaches = diag.reachStarts.Length - 1;
            int placed = 0, failed = 0;
            for (int r = 0; r < reaches && placed + failed < maxReaches; r++)
            {
                int role = diag.reachRoles != null && r < diag.reachRoles.Length ? diag.reachRoles[r] : 0;
                if (wantRole != 0 && role != wantRole) continue;
                int a = diag.reachStarts[r], b = diag.reachStarts[r + 1];
                if (b - a < 2) continue;
                float length = 0f;
                for (int s = a + 1; s < b; s++)
                {
                    float dx = diag.reachWorld[s * 3] - diag.reachWorld[(s - 1) * 3], dz = diag.reachWorld[s * 3 + 2] - diag.reachWorld[(s - 1) * 3 + 2];
                    length += Mathf.Sqrt(dx * dx + dz * dz);
                }
                if (length < spacing) continue;
                UCWaterBody river = UniverseCreatorMenus.SpawnWater(UniverseCreatorMenus.WaterPreset.River, waterRoot);
                if (river == null) { failed++; continue; }
                river.name = "River " + (r + 1) + " (role " + role + ")";
                river.SetRiverTerrainMode(RiverTerrainMode.ReadProceduralTrench);
                river.meander = 0f; river.ruggedness = 0f;
                // D49: collect node positions first, then append them in ONE batch so the river rebuilds once.
                var points = new List<Vector3>(Mathf.Min(256, b - a));
                float sinceLast = spacing; bool ok = true;
                for (int s = a; s < b && ok; s++)
                {
                    if (s > a)
                    {
                        float dx = diag.reachWorld[s * 3] - diag.reachWorld[(s - 1) * 3], dz = diag.reachWorld[s * 3 + 2] - diag.reachWorld[(s - 1) * 3 + 2];
                        sinceLast += Mathf.Sqrt(dx * dx + dz * dz);
                    }
                    bool last = s == b - 1;
                    if (s != a && !last && sinceLast < spacing) continue;
                    float px = diag.reachWorld[s * 3], pz = diag.reachWorld[s * 3 + 2];
                    float groundY;
                    if (!RiverChannelRegistry.TrySampleGround(world, px, pz, out groundY, out _))
                    {
                        if (!TryWorldGround(map, chunk, px, pz, out groundY)) { ok = false; break; }
                    }
                    points.Add(new Vector3(px, groundY, pz));
                    sinceLast = 0f;
                }
                // D49: the first/last stations of a reach can be a spring (zero relief) or a lake/sea
                // cell that owns its own bed; trim those ends so the river starts and ends on a
                // committed trench section instead of failing on station 0.
                int nChannel = 0, nTrench = 0, nGround = 0, nOutlet = 0, nValid = 0;
                for (int s = 0; s < points.Count; s++)
                {
                    if (RiverChannelRegistry.TrySampleCommitted(world, points[s].x, points[s].z, 0, out _, out var v)) { nValid++; continue; }
                    if (v == RiverChannelValidity.NoChannel) nChannel++; else if (v == RiverChannelValidity.NoTrench) nTrench++;
                    else if (v == RiverChannelValidity.MissingGround) nGround++; else if (v == RiverChannelValidity.OutletLevelMismatch) nOutlet++;
                }
                int trimHead = 0, trimTail = points.Count;
                RiverChannelValidity headValidity = RiverChannelValidity.Valid, tailValidity = RiverChannelValidity.Valid;
                while (trimHead < trimTail && !RiverChannelRegistry.TrySampleCommitted(world, points[trimHead].x, points[trimHead].z, 0, out _, out headValidity)) trimHead++;
                while (trimTail > trimHead && !RiverChannelRegistry.TrySampleCommitted(world, points[trimTail - 1].x, points[trimTail - 1].z, 0, out _, out tailValidity)) trimTail--;
                int trimmed = 0;
                if (trimHead < trimTail) { trimmed = trimHead + (points.Count - trimTail); points.RemoveRange(trimTail, points.Count - trimTail); points.RemoveRange(0, trimHead); }
                else points.Clear();
                int nodes = points.Count;
                if (ok && nodes >= 2) UCRiverPlacementTool.AppendNodes(river, points);
                string trimNote = trimmed > 0 ? " trimmed=" + trimmed + "(" + headValidity + "/" + tailValidity + ")" : "";
                trimNote += " stations valid=" + nValid + " noChannel=" + nChannel + " noTrench=" + nTrench + " missingGround=" + nGround + " outlet=" + nOutlet;
                bool fitted = ok && river.CarveLayer == null && river.LastChannelValidity == RiverChannelValidity.Valid &&
                    river.TryGetFittedRiverProfile(out _, out _, out _, out _);
                Transform surface = river.transform.Find("UC Water Surface");
                MeshRenderer renderer = surface != null ? surface.GetComponent<MeshRenderer>() : null;
                bool rendered = river.LastBuild != null && renderer != null && renderer.enabled && renderer.sharedMaterial != null;
                if (fitted && rendered) placed++; else failed++;
                report.AppendLine((fitted && rendered ? "  OK " : "  FAIL ") + river.name + " length " + Mathf.RoundToInt(length) + " m nodes " + nodes + trimNote +
                                  " validity " + river.LastChannelValidity + " carve=" + (river.CarveLayer != null) + " build=" + (river.LastBuild != null) +
                                  (string.IsNullOrEmpty(river.RiverSurfaceDiagnostic) ? "" : " diag=" + river.RiverSurfaceDiagnostic));
            }
            report.AppendLine("placed=" + placed + " failed=" + failed);
            finalizeRivers();
            Debug.Log("[GWTS] place: " + report.ToString().Replace("\r", ""));
            WriteStatus(report.ToString());

            void finalizeRivers()
            {
                UCRiverPlacementTool.FlushPendingEdits();
            }
        }
    }
}
