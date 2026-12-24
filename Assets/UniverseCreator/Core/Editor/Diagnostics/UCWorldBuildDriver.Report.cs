// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Report.cs - world_clear, overlay, terrain stats, river
//  connectivity report (+ PNG maps outside the project), node dump, self test.
// -----------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEditor;
using UnityEditor.SceneManagement;
using UniverseCreator;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Selectors;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        // ------------------------------------------------------------------
        //  world_clear - wipe every generated chunk, the saved terrain archive
        //  and stray terrain objects, then save.
        // ------------------------------------------------------------------

        public static void WorldClear()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] world: refused, Editor is in Play mode."); return; }
            Scene scene = SceneManager.GetActiveScene();
            if (scene.path != ScenePath && File.Exists(ScenePath))
            {
                if (scene.isDirty && !string.IsNullOrEmpty(scene.path)) { EditorSceneManager.SaveScene(scene); }
                scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            }
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.LogWarning("[GWTS] world: clear: no world in active scene."); return; }
            pendingGenerate = false;
            RemoveGenHook();
            int poolBefore = 0, chunksDestroyed = 0, dataDestroyed = 0, holdersDestroyed = 0, extrasDestroyed = 0;
            string problems = string.Empty;
            ChunkManager cm = creator.Chunks;
            if (cm != null)
            {
                try { cm.CancelAndDrain(2000); } catch (Exception e) { Debug.LogWarning("[GWTS] world: clear cancel: " + e.Message); }
                try { Debug.Log("[GWTS] world: clear busy flags " + ResetBusyFlags(cm)); }
                catch (Exception e) { problems += " busy: " + e.Message; }
                Type cmType = typeof(ChunkManager);
                const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                try
                {
                    FieldInfo memField = cmType.GetField("acceptedArchiveMemory", any);
                    object memory = memField != null ? memField.GetValue(cm) : null;
                    if (memory != null)
                    {
                        FieldInfo cellsField = memory.GetType().GetField("Cells", any);
                        IDictionary cells = cellsField != null ? cellsField.GetValue(memory) as IDictionary : null;
                        if (cells != null)
                        {
                            foreach (DictionaryEntry entry in cells)
                            {
                                object value = entry.Value;
                                FieldInfo item2 = value != null ? value.GetType().GetField("Item2", any) : null;
                                IDisposable lease = item2 != null ? item2.GetValue(value) as IDisposable : null;
                                if (lease != null) { try { lease.Dispose(); } catch (Exception) { } }
                            }
                        }
                        memField.SetValue(cm, null);
                    }
                    FieldInfo acceptedField = cmType.GetField("acceptedTerrainArchive", any);
                    object accepted = acceptedField != null ? acceptedField.GetValue(cm) : null;
                    if (accepted != null)
                    {
                        FieldInfo holdersField = accepted.GetType().GetField("Holders", any);
                        GameObject holders = holdersField != null ? holdersField.GetValue(accepted) as GameObject : null;
                        if (holders != null) { UnityEngine.Object.DestroyImmediate(holders); holdersDestroyed++; }
                        acceptedField.SetValue(cm, null);
                    }
                    FieldInfo sceneArch = cmType.GetField("sceneTerrainArchive", any);
                    if (sceneArch != null) { sceneArch.SetValue(cm, null); }
                    FieldInfo sceneCells = cmType.GetField("sceneTerrainCells", any);
                    if (sceneCells != null) { sceneCells.SetValue(cm, null); }
                    FieldInfo pendingFlag = cmType.GetField("sceneArchiveRestorePending", any);
                    if (pendingFlag != null && pendingFlag.FieldType == typeof(bool)) { pendingFlag.SetValue(cm, false); }
                    for (int i = cm.transform.childCount - 1; i >= 0; i--)
                    {
                        Transform child = cm.transform.GetChild(i);
                        if (child != null && child.name.StartsWith("UC Terrain Archive", StringComparison.Ordinal))
                        {
                            UnityEngine.Object.DestroyImmediate(child.gameObject);
                            holdersDestroyed++;
                        }
                    }
                }
                catch (Exception e) { problems += " archive: " + e.Message; }
                try
                {
                    FieldInfo poolField = cmType.GetField("pool", any);
                    IList pool = poolField != null ? poolField.GetValue(cm) as IList : null;
                    MethodInfo dropRetained = cmType.GetMethod("DropRetainedProducts", BindingFlags.Static | BindingFlags.NonPublic);
                    MethodInfo retireScatter = cmType.GetMethod("RetireChunkScatter", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (pool != null)
                    {
                        poolBefore = pool.Count;
                        for (int i = 0; i < pool.Count; i++)
                        {
                            object chunk = pool[i];
                            if (chunk == null) { continue; }
                            Type chunkType = chunk.GetType();
                            try { if (dropRetained != null) { dropRetained.Invoke(null, new object[] { chunk }); } } catch (Exception) { }
                            try { if (retireScatter != null) { retireScatter.Invoke(cm, new object[] { chunk }); } } catch (Exception e) { problems += " scatter: " + e.Message; }
                            FieldInfo goF = chunkType.GetField("go", any);
                            FieldInfo terF = chunkType.GetField("terrain", any);
                            FieldInfo dataF = chunkType.GetField("data", any);
                            GameObject go = goF != null ? goF.GetValue(chunk) as GameObject : null;
                            Terrain terrain = terF != null ? terF.GetValue(chunk) as Terrain : null;
                            TerrainData data = dataF != null ? dataF.GetValue(chunk) as TerrainData : null;
                            if (terrain != null) { try { terrain.SetNeighbors(null, null, null, null); terrain.terrainData = null; } catch (Exception) { } }
                            if (go != null) { UnityEngine.Object.DestroyImmediate(go); chunksDestroyed++; }
                            if (data != null) { UnityEngine.Object.DestroyImmediate(data); dataDestroyed++; }
                        }
                        pool.Clear();
                    }
                    ClearCollection(cmType, cm, "byCell", any);
                    ClearCollection(cmType, cm, "sceneWireframes", any);
                    ClearCollection(cmType, cm, "pending", any);
                    ClearCollection(cmType, cm, "rescatterQueue", any);
                    ClearCollection(cmType, cm, "waitingAdmission", any);
                    ClearCollection(cmType, cm, "pendingAfterSettle", any);
                    FieldInfo builtField = cmType.GetField("built", any);
                    if (builtField != null && builtField.FieldType == typeof(bool)) { builtField.SetValue(cm, false); }
                }
                catch (Exception e) { problems += " pool: " + e.Message; }
            }
            Transform host = root.transform.Find("Terrain");
            if (host != null)
            {
                Terrain[] strays = host.GetComponentsInChildren<Terrain>(true);
                for (int i = 0; i < strays.Length; i++)
                {
                    Terrain t = strays[i];
                    if (t == null) { continue; }
                    TerrainData d = t.terrainData;
                    GameObject g = t.gameObject;
                    try { t.SetNeighbors(null, null, null, null); t.terrainData = null; } catch (Exception) { }
                    if (g != null) { UnityEngine.Object.DestroyImmediate(g); extrasDestroyed++; }
                    if (d != null) { UnityEngine.Object.DestroyImmediate(d); dataDestroyed++; }
                }
                for (int i = host.childCount - 1; i >= 0; i--)
                {
                    Transform child = host.GetChild(i);
                    if (child != null) { UnityEngine.Object.DestroyImmediate(child.gameObject); extrasDestroyed++; }
                }
            }
            // D42 (GWTS, owner 2026-12-22): a fresh world also drops the old auto-generated
            // Ocean N / Lake N bodies. They were placed for a previous terrain; pushed into the
            // solve as lake footprints they cut every drainage tree and blocked the new lakes
            // from spawning. Hand-placed and placement-saved bodies survive (RemoveAllGenerated).
            int waterRemoved = 0;
            try { waterRemoved = HydrologyGenerator.RemoveAllGenerated(creator); }
            catch (Exception e) { problems += " water: " + e.Message; }
            ResetSavedTerrainGrid(creator);
            EditorUtility.SetDirty(creator);
            if (cm != null) { EditorUtility.SetDirty(cm); }
            EditorSceneManager.MarkSceneDirty(scene);
            bool saved = EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.SaveAssets();
            string msg = "[GWTS] world: clear done poolBefore=" + poolBefore + " chunksDestroyed=" + chunksDestroyed +
                         " dataDestroyed=" + dataDestroyed + " archiveHolders=" + holdersDestroyed + " strays=" + extrasDestroyed +
                         " waterRemoved=" + waterRemoved + " saved=" + saved + " hasArchive=" + (cm != null ? ReadPrivate(cm, typeof(ChunkManager), "HasAcceptedTerrainArchive", true) : "False") +
                         " problems=" + (problems.Length == 0 ? "none" : problems.Trim());
            if (problems.Length == 0) { Debug.Log(msg); } else { Debug.LogWarning(msg); }
            WriteStatus("cleared " + msg);
        }

        // ------------------------------------------------------------------
        //  world_overlay [on|off|status] [through]
        // ------------------------------------------------------------------

        private const string PrefOverlayShow = "UniverseCreator.River.NetworkOverlay";
        private const string PrefOverlayThrough = "UniverseCreator.River.NetworkOverlay.Through";

        public static void WorldOverlay(string[] parts)
        {
            string mode = parts.Length > 1 ? parts[1].ToLowerInvariant() : "on";
            bool show = EditorPrefs.GetBool(PrefOverlayShow, true);
            bool through = EditorPrefs.GetBool(PrefOverlayThrough, false);
            if (mode == "on") { show = true; }
            else if (mode == "off") { show = false; }
            else if (mode == "through") { show = true; through = true; }
            else if (mode == "flat") { through = false; }
            EditorPrefs.SetBool(PrefOverlayShow, show);
            EditorPrefs.SetBool(PrefOverlayThrough, through);
            // Re-read the static flags in the overlay window (its Hook() is [InitializeOnLoadMethod], private).
            try
            {
                MethodInfo hook = typeof(UCRiverNetworkOverlayWindow).GetMethod("Hook", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (hook != null) { hook.Invoke(null, null); }
            }
            catch (Exception e) { Debug.LogWarning("[GWTS] overlay: hook: " + e.Message); }
            try { SceneView.RepaintAll(); } catch (Exception) { }
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            Debug.Log("[GWTS] overlay: show=" + show + " through=" + through + " snapshot=" + (snap != null ? ("cells=" + snap.maskCells + " reaches=" + snap.reachCount + " source=" + snap.nodeId) : "none"));
        }

        // ------------------------------------------------------------------
        //  world_terrain_stats - relief / cliff / layer audit of the live terrains
        // ------------------------------------------------------------------

        public static void WorldTerrainStats()
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.Log("[GWTS] terrain stats: no world in active scene."); return; }
            Terrain[] terrains = root.GetComponentsInChildren<Terrain>(true);
            float maxH = creator.maxHeightMeters;
            float seaY = SeaLevel * maxH;
            int terrainsCounted = 0;
            long samples = 0, landSamples = 0, waterSamples = 0;
            float minH = float.MaxValue, maxHeight = float.MinValue; double sumH = 0;
            double[] slopeBins = new double[4]; // >=30, >=40, >=50, >=60 degrees
            float worstSlope = 0f;
            double[] layerSel = new double[8];
            long splatSamples = 0;
            double snowSum = 0, grassSum = 0, forestSum = 0, rockSum = 0, cliffSum = 0, sandSum = 0, mudSum = 0;
            for (int ti = 0; ti < terrains.Length; ti++)
            {
                Terrain t = terrains[ti];
                if (t == null || !t.gameObject.activeSelf || t.terrainData == null) { continue; }
                TerrainData d = t.terrainData;
                int res = d.heightmapResolution;
                if (res < 8) { continue; }
                terrainsCounted++;
                float[,] h = d.GetHeights(0, 0, res, res);
                float mpp = d.size.x / (res - 1);
                int stride = Mathf.Max(1, (res - 1) / 128);
                for (int z = 0; z < res; z += stride)
                {
                    for (int x = 0; x < res; x += stride)
                    {
                        float v = h[z, x] * maxH;
                        samples++;
                        if (v < minH) { minH = v; }
                        if (v > maxHeight) { maxHeight = v; }
                        sumH += v;
                        if (v <= seaY) { waterSamples++; continue; }
                        landSamples++;
                        int x0 = Mathf.Max(0, x - 1), x1 = Mathf.Min(res - 1, x + 1), z0 = Mathf.Max(0, z - 1), z1 = Mathf.Min(res - 1, z + 1);
                        float gx = (h[z, x1] - h[z, x0]) * maxH / ((x1 - x0) * mpp);
                        float gz = (h[z1, x] - h[z0, x]) * maxH / ((z1 - z0) * mpp);
                        float slope = Mathf.Atan(Mathf.Sqrt(gx * gx + gz * gz)) * Mathf.Rad2Deg;
                        if (slope > worstSlope) { worstSlope = slope; }
                        if (slope >= 30f) { slopeBins[0]++; }
                        if (slope >= 40f) { slopeBins[1]++; }
                        if (slope >= 50f) { slopeBins[2]++; }
                        if (slope >= 60f) { slopeBins[3]++; }
                    }
                }
                int alphares = d.alphamapResolution;
                int layers = d.alphamapLayers;
                if (layers > 0 && alphares > 0)
                {
                    float[,,] a = d.GetAlphamaps(0, 0, alphares, alphares);
                    int astride = Mathf.Max(1, alphares / 48);
                    for (int z = 0; z < alphares; z += astride)
                        for (int x = 0; x < alphares; x += astride)
                        {
                            splatSamples++;
                            float snow = layers > 4 ? a[z, x, 4] : 0f;
                            for (int l = 0; l < layers && l < 8; l++) { layerSel[l] += a[z, x, l]; }
                            snowSum += snow;
                            if (layers > 6) grassSum += a[z, x, 6];
                            if (layers > 7) forestSum += a[z, x, 7];
                            if (layers > 0) rockSum += a[z, x, 0];
                            if (layers > 1) cliffSum += a[z, x, 1];
                            if (layers > 2) mudSum += a[z, x, 2];
                            if (layers > 3) sandSum += a[z, x, 3];
                        }
                }
            }
            var sb = new StringBuilder("[GWTS] terrain stats:\n");
            sb.AppendLine("  terrains=" + terrainsCounted + " maxHeightM=" + N(maxH) + " seaY=" + N(seaY) + " samples=" + samples);
            if (samples > 0)
            {
                sb.AppendLine("  height min=" + N(minH) + " max=" + N(maxHeight) + " mean=" + N((float)(sumH / samples)) + " land=" + (100.0 * landSamples / samples).ToString("0.0", CultureInfo.InvariantCulture) + "% water=" + (100.0 * waterSamples / samples).ToString("0.0", CultureInfo.InvariantCulture) + "%");
                if (landSamples > 0)
                {
                    sb.AppendLine("  land slope: >=30deg " + (100.0 * slopeBins[0] / landSamples).ToString("0.0", CultureInfo.InvariantCulture) + "% >=40deg " + (100.0 * slopeBins[1] / landSamples).ToString("0.0", CultureInfo.InvariantCulture) +
                                  "% >=50deg " + (100.0 * slopeBins[2] / landSamples).ToString("0.0", CultureInfo.InvariantCulture) + "% >=60deg(cliff) " + (100.0 * slopeBins[3] / landSamples).ToString("0.0", CultureInfo.InvariantCulture) + "% worst=" + N(worstSlope) + "deg");
                }
            }
            if (splatSamples > 0)
            {
                sb.AppendLine("  layer mean weight (samples=" + splatSamples + "): 0 Rock=" + N((float)(rockSum / splatSamples)) + " 1 Cliff=" + N((float)(cliffSum / splatSamples)) + " 2 Mud=" + N((float)(mudSum / splatSamples)) +
                              " 3 Sand=" + N((float)(sandSum / splatSamples)) + " 4 Snow=" + N((float)(snowSum / splatSamples)) + " 6 Grass=" + N((float)(grassSum / splatSamples)) + " 7 Forest=" + N((float)(forestSum / splatSamples)));
            }
            Debug.Log(sb.ToString());
            WriteStatus(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  world_river_report - connectivity audit of the last river solve + PNG maps
        // ------------------------------------------------------------------

        private static void EnsureReportsDir()
        {
            try { if (!Directory.Exists(ReportsDir)) { Directory.CreateDirectory(ReportsDir); } } catch (Exception) { }
        }

        private static float SampleGroundM(RiverNetworkDiagnostics.Snapshot snap, float wx, float wz)
        {
            if (snap == null || snap.ground == null || snap.resX <= 0) { return 0f; }
            float fx = (wx - snap.groundOriginX) / Mathf.Max(1e-3f, snap.groundCellX);
            float fz = (wz - snap.groundOriginZ) / Mathf.Max(1e-3f, snap.groundCellZ);
            int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, snap.resX - 1), z0 = Mathf.Clamp(Mathf.FloorToInt(fz), 0, snap.resZ - 1);
            int x1 = Mathf.Min(snap.resX - 1, x0 + 1), z1 = Mathf.Min(snap.resZ - 1, z0 + 1);
            float tx = Mathf.Clamp01(fx - x0), tz = Mathf.Clamp01(fz - z0);
            int rz = snap.resX;
            if (snap.ground.Length < snap.resX * snap.resZ) { return 0f; }
            float a = Mathf.Lerp(snap.ground[z0 * rz + x0], snap.ground[z0 * rz + x1], tx);
            float b = Mathf.Lerp(snap.ground[z1 * rz + x0], snap.ground[z1 * rz + x1], tx);
            float n = Mathf.Lerp(a, b, tz);
            return n * snap.groundWorldHeight + snap.groundOriginY;
        }

        private static void ExportGroundMap(RiverNetworkDiagnostics.Snapshot snap, string fileName)
        {
            if (snap == null || snap.ground == null || snap.resX <= 0) { return; }
            const int S = 640;
            float ox = snap.groundOriginX, oz = snap.groundOriginZ;
            float worldW = (snap.resX - 1) * snap.groundCellX, worldD = (snap.resZ - 1) * snap.groundCellZ;
            float wh = snap.groundWorldHeight;
            float seaM = snap.groundOriginY + SeaLevel * wh;
            Color32[] px = new Color32[S * S];
            Vector3 light = new Vector3(-0.5f, 0.7071f, 0.5f).normalized;
            float dx = snap.groundCellX, dz = snap.groundCellZ;
            for (int py = 0; py < S; py++)
            {
                float wz = oz + (1f - (py + 0.5f) / S) * worldD;
                for (int pxi = 0; pxi < S; pxi++)
                {
                    float wx = ox + (pxi + 0.5f) / S * worldW;
                    float h = SampleGroundM(snap, wx, wz);
                    Color c;
                    if (h <= seaM)
                    {
                        float depth = Mathf.Clamp01((seaM - h) / (0.06f * wh));
                        c = Color.Lerp(new Color(0.16f, 0.36f, 0.56f), new Color(0.03f, 0.10f, 0.25f), depth);
                    }
                    else
                    {
                        float gx = (SampleGroundM(snap, wx + dx, wz) - SampleGroundM(snap, wx - dx, wz)) / (2f * dx);
                        float gz = (SampleGroundM(snap, wx, wz + dz) - SampleGroundM(snap, wx, wz - dz)) / (2f * dz);
                        Vector3 n = new Vector3(-gx, 1f, -gz).normalized;
                        float shade = Mathf.Clamp01(Vector3.Dot(n, light));
                        float e = Mathf.Clamp01((h - seaM) / Mathf.Max(1f, wh - seaM));
                        Color land;
                        if (e < 0.22f) { land = Color.Lerp(new Color(0.25f, 0.42f, 0.24f), new Color(0.42f, 0.50f, 0.28f), e / 0.22f); }
                        else if (e < 0.50f) { land = Color.Lerp(new Color(0.42f, 0.50f, 0.28f), new Color(0.58f, 0.52f, 0.36f), (e - 0.22f) / 0.28f); }
                        else if (e < 0.78f) { land = Color.Lerp(new Color(0.58f, 0.52f, 0.36f), new Color(0.66f, 0.58f, 0.50f), (e - 0.50f) / 0.28f); }
                        else { land = Color.Lerp(new Color(0.66f, 0.58f, 0.50f), new Color(0.90f, 0.90f, 0.93f), (e - 0.78f) / 0.22f); }
                        float k = 0.35f + 0.65f * shade;
                        c = new Color(land.r * k, land.g * k, land.b * k);
                    }
                    px[py * S + pxi] = c;
                }
            }
            Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
            tex.SetPixels32(px); tex.Apply();
            EnsureReportsDir();
            File.WriteAllBytes(Path.Combine(ReportsDir, fileName), tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);
        }

        public static void WorldRiverReport()
        {
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            if (snap == null || snap.channelWorld == null || snap.channelWorld.Length == 0 || snap.resX <= 0)
            {
                Debug.LogWarning("[GWTS] river report: no river snapshot in this Editor session (run world_generate first).");
                return;
            }
            int resX = snap.resX, resZ = snap.resZ, count = resX * resZ;
            float cs = snap.cellSize > 1e-4f ? snap.cellSize : 1f;
            Vector3 bmin = snap.maskBounds.center - snap.maskBounds.size * 0.5f;
            int n = snap.channelWorld.Length / 3;
            int[] grid = new int[count];
            for (int i = 0; i < count; i++) { grid[i] = -1; }
            int[] ids = new int[n];
            int uniq = 0;
            for (int k = 0; k < n; k++)
            {
                int ix = Mathf.RoundToInt((snap.channelWorld[k * 3] - bmin.x) / cs);
                int iz = Mathf.RoundToInt((snap.channelWorld[k * 3 + 2] - bmin.z) / cs);
                if (ix < 0 || iz < 0 || ix >= resX || iz >= resZ) { continue; }
                int id = iz * resX + ix;
                if (grid[id] < 0) { grid[id] = uniq; ids[uniq] = id; uniq++; }
            }
            int[] parent = new int[uniq];
            for (int i = 0; i < uniq; i++) { parent[i] = i; }
            Func<int, int> find = null;
            find = delegate (int a) { while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; } return a; };
            for (int i = 0; i < uniq; i++)
            {
                int id = ids[i], ix = id % resX, iz = id / resX;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dz == 0) { continue; }
                        int nx = ix + dx, nz = iz + dz;
                        if (nx < 0 || nz < 0 || nx >= resX || nz >= resZ) { continue; }
                        int j = grid[nz * resX + nx];
                        if (j < 0) { continue; }
                        int ra = find(i), rb = find(j);
                        if (ra != rb) { parent[ra] = rb; }
                    }
            }
            int[] compSize = new int[uniq];
            int[] compMinX = new int[uniq], compMaxX = new int[uniq], compMinZ = new int[uniq], compMaxZ = new int[uniq];
            for (int i = 0; i < uniq; i++)
            {
                int r = find(i);
                compSize[r]++;
                int id = ids[i], ix = id % resX, iz = id / resX;
                if (compSize[r] == 1) { compMinX[r] = compMaxX[r] = ix; compMinZ[r] = compMaxZ[r] = iz; }
                else
                {
                    if (ix < compMinX[r]) compMinX[r] = ix; if (ix > compMaxX[r]) compMaxX[r] = ix;
                    if (iz < compMinZ[r]) compMinZ[r] = iz; if (iz > compMaxZ[r]) compMaxZ[r] = iz;
                }
            }
            var comps = new List<int>();
            for (int i = 0; i < uniq; i++) { if (parent[i] == i && compSize[i] > 0) { comps.Add(i); } }
            comps.Sort((a, b) => compSize[b].CompareTo(compSize[a]));
            var sb = new StringBuilder();
            sb.AppendLine("cells=" + uniq + " components=" + comps.Count + " cellSize=" + N(cs) + " m (total channel length ~" + N(uniq * cs / 1000f) + " km) reaches=" + snap.reachCount + " maxOrder=" + snap.maxOrder +
                          " carvedCells=" + snap.carvedCells + " deepestCutM=" + N(snap.deepestCutM) + " widestM=" + N(snap.widestM));
            int shown = Mathf.Min(16, comps.Count);
            for (int i = 0; i < shown; i++)
            {
                int r = comps[i];
                float spanX = (compMaxX[r] - compMinX[r] + 1) * cs / 1000f, spanZ = (compMaxZ[r] - compMinZ[r] + 1) * cs / 1000f;
                float cx = bmin.x + (compMinX[r] + compMaxX[r]) * 0.5f * cs, cz = bmin.z + (compMinZ[r] + compMaxZ[r]) * 0.5f * cs;
                sb.AppendLine("  #" + (i + 1) + " cells=" + compSize[r] + " length~" + N(compSize[r] * cs / 1000f) + " km span=" + N(spanX) + "x" + N(spanZ) + " km centre=(" + N(cx) + "," + N(cz) + ")");
            }
            int big = 0, bigCells = 0;
            foreach (int r in comps) { if (compSize[r] >= 241) { big++; bigCells += compSize[r]; } }
            sb.AppendLine("components>=241 cells: " + big + " holding " + (uniq > 0 ? (100f * bigCells / uniq).ToString("0.0", CultureInfo.InvariantCulture) : "0") + "% of channel cells");
            try
            {
                const int S = 640;
                Color32[] px = new Color32[S * S];
                for (int i = 0; i < px.Length; i++) { px[i] = new Color32(10, 14, 22, 255); }
                int[] rank = new int[uniq];
                for (int i = 0; i < comps.Count; i++) { rank[comps[i]] = i; }
                for (int i = 0; i < uniq; i++)
                {
                    int id = ids[i], ix = id % resX, iz = id / resX;
                    int r = find(i);
                    int px0 = ix * S / resX, py0 = (resZ - 1 - iz) * S / resZ;
                    Color32 c;
                    if (compSize[r] >= 241)
                    {
                        int rk = rank[r];
                        byte g = (byte)(255 - Mathf.Min(7, rk) * 26);
                        c = new Color32((byte)(255 - Mathf.Min(7, rk) * 22), g, 60, 255);
                    }
                    else { c = new Color32(70, 170, 255, 255); }
                    int step = Mathf.Max(1, S / resX);
                    for (int dy = 0; dy < step; dy++) for (int dx = 0; dx < step; dx++) { int yy = py0 + dy, xx = px0 + dx; if (xx >= 0 && xx < S && yy >= 0 && yy < S) { px[yy * S + xx] = c; } }
                }
                Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
                tex.SetPixels32(px); tex.Apply();
                EnsureReportsDir();
                string path = Path.Combine(ReportsDir, "river_map.png");
                File.WriteAllBytes(path, tex.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(tex);
                sb.AppendLine("map: " + path + " (yellow = big systems >=241 cells, cyan = small; top = +z, right = +x)");
                if (snap.ground != null && snap.ground.Length >= count)
                {
                    ExportGroundMap(snap, "terrain_ground.png");
                    sb.AppendLine("terrain map: " + Path.Combine(ReportsDir, "terrain_ground.png") + " (" + snap.resX + "x" + snap.resZ + " cells, " + N(snap.groundCellX) + " m/cell, worldHeight " + N(snap.groundWorldHeight) + " m)");
                }
            }
            catch (Exception ex) { sb.AppendLine("map export skipped: " + ex.Message); }
            Debug.Log("[GWTS] river report:\n" + sb);
        }

        // ------------------------------------------------------------------
        //  world_dump_nodes - catalogue of every UC graph node class
        // ------------------------------------------------------------------

        private const string NodesDumpPath = "Temp/uc_nodes.txt";

        private static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType(fullName, false);
                if (t != null) { return t; }
            }
            return null;
        }

        public static void DumpNodes()
        {
            Type generatorType = FindType("UniverseCreator.Nodes.Generator");
            Type portType = FindType("UniverseCreator.Nodes.Port");
            if (generatorType == null || portType == null) { Debug.LogError("[GWTS] DumpNodes: Generator / Port not found."); return; }
            FieldInfo portName = portType.GetField("name");
            FieldInfo portDataType = portType.GetField("type");
            MethodInfo getInputs = generatorType.GetMethod("GetInputs");
            MethodInfo getOutputs = generatorType.GetMethod("GetOutputs");
            var sb = new StringBuilder();
            int count = 0;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name != "UniverseCreator") { continue; }
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types; }
                foreach (Type t in types)
                {
                    if (t == null || t.IsAbstract || !generatorType.IsAssignableFrom(t)) { continue; }
                    object node;
                    try { node = Activator.CreateInstance(t, true); } catch (Exception) { continue; }
                    var inputs = (Array)getInputs.Invoke(node, null);
                    var outputs = (Array)getOutputs.Invoke(node, null);
                    var line = new StringBuilder();
                    line.Append("NODE | ").Append(t.FullName).Append(" | in:");
                    for (int i = 0; i < inputs.Length; i++) { object p = inputs.GetValue(i); line.Append(" [").Append(i).Append("]").Append(portName.GetValue(p)).Append(':').Append(portDataType.GetValue(p)); }
                    line.Append(" | out:");
                    for (int i = 0; i < outputs.Length; i++) { object p = outputs.GetValue(i); line.Append(" [").Append(i).Append("]").Append(portName.GetValue(p)).Append(':').Append(portDataType.GetValue(p)); }
                    line.Append(" | fields:");
                    for (Type cur = t; cur != null && cur != generatorType && cur != typeof(object); cur = cur.BaseType)
                    {
                        foreach (FieldInfo f in cur.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        {
                            if (f.IsInitOnly || f.IsLiteral) { continue; }
                            if (f.Name == "editorPosition" || f.Name == "displayName" || f.Name == "id" || f.Name == "version" || f.Name == "disabled" || f.Name == "contentHash") { continue; }
                            line.Append(' ').Append(f.Name).Append(':').Append(f.FieldType.Name);
                        }
                    }
                    sb.AppendLine(line.ToString());
                    count++;
                }
            }
            File.WriteAllText(NodesDumpPath, sb.ToString());
            Debug.Log("[GWTS] DumpNodes: wrote " + count + " node classes to " + NodesDumpPath);
        }

        // ------------------------------------------------------------------
        //  world_selftest - validate the bound graphs without generating
        // ------------------------------------------------------------------

        public static void WorldSelfTest()
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.Log("[GWTS] selftest: no world in active scene."); return; }
            var sb = new StringBuilder("[GWTS] selftest:\n");
            foreach (Graph g in new[] { creator.graph, root.GetComponent<UCWorldGraphBindings>() != null ? root.GetComponent<UCWorldGraphBindings>().LightingGraph : null })
            {
                if (g == null) { sb.AppendLine("  graph: null"); continue; }
                GraphValidationReport rep = GraphValidationReport.Analyze(g, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
                sb.AppendLine("  graph '" + g.name + "' domain=" + g.Domain + " nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " valid=" + rep.IsValid + " diagnostics=" + rep.Diagnostics.Count);
                int shown = 0;
                foreach (GraphDiagnostic d in rep.Diagnostics) { if (shown++ >= 25) { break; } sb.AppendLine("    [" + d.Severity + "] " + d.Code + " " + d.Message); }
            }
            ChunkManager cm = creator.Chunks;
            sb.AppendLine("  chunkManager=" + (cm != null) + " generating=" + creator.IsGenerating + " chunksPerSide=" + creator.chunkCountPerSide + " chunkRes=" + creator.GetChunkResolution() + " cells=" + ReadPrivate(creator, typeof(UniverseCreatorObject), "savedTerrainCells"));
            sb.AppendLine("  RecommendedProductMemoryMiB=" + creator.RecommendedProductMemoryMiB() + " budgetMiB=" + ReadPrivate(creator, typeof(UniverseCreatorObject), "productMemoryBudgetMiB"));
            Debug.Log(sb.ToString());
            WriteStatus(sb.ToString());
        }
    }
}
