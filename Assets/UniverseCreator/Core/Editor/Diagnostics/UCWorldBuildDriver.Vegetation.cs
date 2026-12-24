// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Vegetation.cs - GWTS vegetation path (UC V6.5 recipe pp. 52-59):
//    world_vegetation status      report graph / prototypes / bindings status
//    world_vegetation prototypes  assign licensed SampleNatural prefabs to creator.scatterLibrary
//    world_vegetation build       author the Vegetation graph (GrandWorld_Vegetation.asset, V01-V06)
//    world_vegetation validate    GraphValidationReport + prototype / world-input checks
//    world_vegetation apply       bind + run RunVegetationAsync() against accepted ground
//  Graph contract (guide): V01/V02 WorldGraphInput (biome masks), V03 Rock, V04 Tree,
//  V05 Shrub, V06 Grass detail; 6 nodes, 7 wires, domain Vegetation.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator;
using UniverseCreator.Ecology;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Biome;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Scatter;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        public const string VegetationGraphName = "GrandWorld_Vegetation";
        private const string ScatterContentRoot = "Assets/UniverseCreator/Content";

        private static bool vegMonActive;
        private static GameObject vegMonRoot;
        private static UCWorldGraphBindings vegMonBindings;
        private static DateTime vegMonStart;
        private static DateTime vegMonLastLog;
        private static DateTime vegMonLastFile;
        private static string vegMonLastStatus = string.Empty;

        public static void WorldVegetation(string[] parts)
        {
            string sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "status";
            switch (sub)
            {
                case "status": VegetationStatusReport(); break;
                case "prototypes": VegetationAssignPrototypes(); break;
                case "build": VegetationBuildGraph(); break;
                case "validate": VegetationValidate(); break;
                case "apply": VegetationApply(parts); break;
                case "cancel": VegetationCancel(); break;
                case "monitor": VegetationMonitorReport(); break;
                default:
                    Debug.LogWarning("[GWTS] world_vegetation: unknown sub-command '" + sub + "' (status|prototypes|build|validate|apply|cancel|monitor)");
                    break;
            }
        }

        // ------------------------------------------------------------------
        //  prototypes: licensed SampleNatural content -> creator.scatterLibrary
        // ------------------------------------------------------------------

        private static GameObject LoadScatterPrefab(string channel, string file)
        {
            string path = ScatterContentRoot + "/" + channel + "/SampleNatural/" + file;
            GameObject go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (go == null) { Debug.LogWarning("[GWTS] vegetation prototypes: prefab missing: " + path); }
            return go;
        }

        private static Mesh LoadScatterMesh(string channel, string file)
        {
            string path = ScatterContentRoot + "/" + channel + "/SampleNatural/" + file;
            Mesh m = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (m == null) { Debug.LogWarning("[GWTS] vegetation prototypes: mesh missing: " + path); }
            return m;
        }

        private static void VegetationAssignPrototypes()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] vegetation prototypes: refused in Play mode."); return; }
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] vegetation prototypes: no UniverseCreatorObject in the active scene."); return; }
            if (creator.scatterLibrary == null) { creator.scatterLibrary = new ScatterPrototypeLibrary(); }

            ScatterPrototypeLibrary lib = creator.scatterLibrary;
            lib.trees.Clear(); lib.shrubs.Clear(); lib.details.Clear(); lib.objects.Clear();
            var sb = new StringBuilder("[GWTS] vegetation prototypes -> creator.scatterLibrary:\n");

            // Trees: climate-appropriate mix (palm for warm coasts, cherry for temperate, bamboo handled as shrub).
            string[] trees = { "DatePalm_01_Prefab.prefab", "DatePalm_02_Prefab.prefab", "SagoPalm_01_Prefab.prefab", "Cherry_tree_01.prefab", "PalmBushGrou_Prefab.prefab" };
            foreach (string f in trees)
            {
                GameObject go = LoadScatterPrefab("Trees", f);
                if (go == null) { continue; }
                TreePrototypeDef d = new TreePrototypeDef { prefab = go, weight = 1f, bendFactor = 0.35f, minAltitude = 0f, maxAltitude = 0.95f, maxSlope = 42f };
                lib.trees.Add(d);
                sb.AppendLine("  tree[" + (lib.trees.Count - 1) + "] " + f);
            }

            // Shrubs
            string[] shrubs = { "Bamboo_Group.prefab", "Bamboo_Seedling.prefab", "BushGroup_Prefab.prefab", "Cherry_shrub_01.prefab", "Holly_Shrub_01.prefab" };
            foreach (string f in shrubs)
            {
                GameObject go = LoadScatterPrefab("Shrubs", f);
                if (go == null) { continue; }
                ShrubPrototypeDef d = new ShrubPrototypeDef { prefab = go, weight = 1f };
                lib.shrubs.Add(d);
                sb.AppendLine("  shrub[" + (lib.shrubs.Count - 1) + "] " + f);
            }

            // Grass / detail (Unity detail prototype: prefabMesh + billboard optional)
            string[] details = { "LongGrass_01_Prefab.prefab", "LongGrass_02_Prefab.prefab", "LargeGrass_01_Prefab.prefab", "SmallGrass_01_Prefab.prefab", "GrassGroup_Prefab.prefab" };
            foreach (string f in details)
            {
                GameObject go = LoadScatterPrefab("Grass", f);
                if (go == null) { continue; }
                // prefabMesh is the render source; a missing mesh falls back to the prefab's first mesh if needed.
                DetailPrototypeDef d = new DetailPrototypeDef { prefabMesh = go, densityPerSquareMetre = 4f, maxSlope = 45f, minAltitude = 0f, maxAltitude = 1f };
                lib.details.Add(d);
                sb.AppendLine("  detail[" + (lib.details.Count - 1) + "] " + f);
            }

            // Rocks / objects
            string[] rocks = { "Rock_01_Prefab.prefab", "Rock_02_Prefab.prefab", "Rock_03_Prefab.prefab", "BigRock_01_Prefab.prefab", "Cliff_01_Prefab.prefab" };
            foreach (string f in rocks)
            {
                GameObject go = LoadScatterPrefab("Rocks", f);
                if (go == null) { continue; }
                ObjectPrototypeDef d = new ObjectPrototypeDef { prefab = go, weight = 1f };
                lib.objects.Add(d);
                sb.AppendLine("  object[" + (lib.objects.Count - 1) + "] " + f);
            }

            EditorUtility.SetDirty(creator);
            AssetDatabase.SaveAssets();
            MarkSceneDirty(root);
            sb.AppendLine("  totals: trees=" + lib.trees.Count + " shrubs=" + lib.shrubs.Count + " details=" + lib.details.Count + " objects=" + lib.objects.Count + " (scene marked dirty - run world_save)");
            Debug.Log(sb.ToString());
        }

        private static void MarkSceneDirty(GameObject root)
        {
            if (root != null) { EditorSceneManager.MarkSceneDirty(root.scene); }
        }

        // ------------------------------------------------------------------
        //  build: 6-node / 7-wire vegetation graph bound to the accepted terrain graph
        // ------------------------------------------------------------------

        private static void VegetationBuildGraph()
        {
            Graph terrain = AssetDatabase.LoadAssetAtPath<Graph>(GraphsFolder + "/" + TerrainGraphName + ".asset");
            if (terrain == null) { Debug.LogWarning("[GWTS] vegetation build: terrain graph asset missing: " + GraphsFolder + "/" + TerrainGraphName + ".asset"); }
            Graph g = CreateOrReplaceGraph(UCGraphDomain.Vegetation, GraphsFolder, VegetationGraphName);
            if (g == null) { Debug.LogError("[GWTS] vegetation build: graph was not created."); return; }

            // V01: warm/humid biome mask (trees, shrubs, rocks) - TropicalRainforest is the broad warm humid belt.
            WorldGraphInputNode v01 = Add<WorldGraphInputNode>(g, new Vector2(40f, 120f));
            v01.selectedBiome = BiomeType.TropicalRainforest;
            v01.mainGraph = terrain;
            // V02: grass / meadow biome mask - TemperateGrassland (plus Savanna via the classifier's warm band).
            WorldGraphInputNode v02 = Add<WorldGraphInputNode>(g, new Vector2(40f, 360f));
            v02.selectedBiome = BiomeType.TemperateGrassland;
            v02.mainGraph = terrain;

            // V03: rocks (altitude-tolerant, slope 55)
            RockScatterNode v03 = Add<RockScatterNode>(g, new Vector2(420f, 40f));
            v03.density = 1200f; v03.minSpacing = 4f; v03.maxSlope = 55f; v03.embedDepth = 0.2f; v03.seed = 65003;

            // V04: trees (tall canopy, gentle slopes, shoreline clearance)
            TreeScatterNode v04 = Add<TreeScatterNode>(g, new Vector2(420f, 220f));
            v04.prototypeIndex = 0; v04.density = 12000f; v04.minSpacing = 6f; v04.maxSlope = 32f; v04.shoreClearanceMetres = 4f; v04.seed = 64773;

            // V05: shrubs (denser understory)
            ShrubScatterNode v05 = Add<ShrubScatterNode>(g, new Vector2(420f, 400f));
            v05.prototypeIndex = 0; v05.density = 18000f; v05.minSpacing = 3f; v05.maxSlope = 35f; v05.shoreClearanceMetres = 2f; v05.seed = 64881;

            // V06: grass detail (dense fine cover on grass biome)
            GrassDetailScatterNode v06 = Add<GrassDetailScatterNode>(g, new Vector2(420f, 580f));
            v06.detailLayerIndex = 0; v06.density = 120000f; v06.minSpacing = 0.7f; v06.maxDensityPerCell = 8; v06.maxSlope = 35f; v06.seed = 64991;

            // 7 wires: height -> port 0, biome membership mask -> port 1
            Connect(g, v01, 0, v04, 0);
            Connect(g, v01, 0, v05, 0);
            Connect(g, v01, 0, v06, 0);
            Connect(g, v01, 0, v03, 0);
            Connect(g, v01, 10, v04, 1);
            Connect(g, v01, 10, v05, 1);
            Connect(g, v02, 10, v06, 1);

            SaveGraph(g);
            Debug.Log("[GWTS] vegetation build: " + GraphsFolder + "/" + VegetationGraphName + ".asset nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " domain=" + g.Domain + " terrainGraph=" + (terrain != null ? terrain.name : "null"));
        }

        // ------------------------------------------------------------------
        //  validate: GraphValidationReport + library / world-input checks
        // ------------------------------------------------------------------

        private static void VegetationValidate()
        {
            string path = GraphsFolder + "/" + VegetationGraphName + ".asset";
            Graph g = AssetDatabase.LoadAssetAtPath<Graph>(path);
            if (g == null) { Debug.LogError("[GWTS] vegetation validate: graph asset missing: " + path); return; }
            GraphValidationReport report = GraphValidationReport.Analyze(g, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[GWTS] vegetation validate: valid=" + report.IsValid + " nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " domain=" + g.Domain + " supportedMetadata=" + g.HasSupportedDomainMetadata + " diagnostics=" + report.Diagnostics.Count);
            if (g.DomainDiagnostic.Length > 0) { sb.AppendLine("  domainDiagnostic=" + g.DomainDiagnostic); }
            foreach (GraphDiagnostic d in report.Diagnostics)
            {
                sb.AppendLine("  " + d.Severity + " " + d.Code + " node=" + (d.Node != null ? d.Node.NodeName : "(none)") + " slot=" + d.NodeSlot + " port=" + d.PortIndex + ": " + d.Message);
            }
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { sb.AppendLine("  world: none in the active scene."); Debug.Log(sb.ToString()); return; }
            ScatterPrototypeLibrary lib = creator.scatterLibrary;
            if (lib == null) { sb.AppendLine("  library: null (run world_vegetation prototypes)"); }
            else
            {
                sb.AppendLine("  library: trees=" + lib.trees.Count + " shrubs=" + lib.shrubs.Count + " details=" + lib.details.Count + " objects=" + lib.objects.Count + " hasTrees=" + lib.HasTrees + " hasShrubs=" + lib.HasShrubs + " hasDetails=" + lib.HasDetails);
                foreach (TreePrototypeDef t in lib.trees) { if (t.prefab == null) { sb.AppendLine("  ISSUE tree: prefab null"); continue; } if (t.prefab.GetComponentInChildren<SkinnedMeshRenderer>(true) != null) { sb.AppendLine("  ISSUE tree: skinned renderer unsupported: " + t.prefab.name); } }
                foreach (DetailPrototypeDef d in lib.details) { if (d.prefabMesh == null) { sb.AppendLine("  ISSUE detail: prefabMesh null"); continue; } if (d.prefabMesh.GetComponentInChildren<SkinnedMeshRenderer>(true) != null) { sb.AppendLine("  ISSUE detail: skinned renderer unsupported: " + d.prefabMesh.name); } }
            }
            Graph terrain = AssetDatabase.LoadAssetAtPath<Graph>(GraphsFolder + "/" + TerrainGraphName + ".asset");
            foreach (Generator node in g.nodes)
            {
                WorldGraphInputNode wgi = node as WorldGraphInputNode;
                if (wgi != null)
                {
                    if (wgi.mainGraph == null) { sb.AppendLine("  ISSUE " + wgi.NodeName + ": mainGraph is null (set to terrain graph before apply)."); }
                    else if (terrain != null && wgi.mainGraph != terrain) { sb.AppendLine("  ISSUE " + wgi.NodeName + ": mainGraph is not " + terrain.name); }
                    else { sb.AppendLine("  ok " + wgi.NodeName + ": mainGraph=" + wgi.mainGraph.name + " biome=" + wgi.selectedBiome); }
                }
                ScatterNodeBase sn = node as ScatterNodeBase;
                if (sn != null && !sn.disabled)
                {
                    bool hasHeight = g.connections.Exists(c => c.targetNodeId == sn.id && c.targetPortIndex == 0);
                    if (!hasHeight) { sb.AppendLine("  ISSUE " + sn.NodeName + ": port 0 (Height) has no connection."); }
                }
            }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  apply: bind + run accepted-terrain vegetation, monitor status
        // ------------------------------------------------------------------

        private static void VegetationApply(string[] parts)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] vegetation apply: refused, Editor is in Play mode."); return; }
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] vegetation apply: no UniverseCreatorObject in the active scene."); return; }
            string path = GraphsFolder + "/" + VegetationGraphName + ".asset";
            Graph graph = AssetDatabase.LoadAssetAtPath<Graph>(path);
            if (graph == null) { Debug.LogError("[GWTS] vegetation apply: graph asset missing: " + path + " (run world_vegetation build)"); return; }
            GraphValidationReport report = GraphValidationReport.Analyze(graph, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
            if (!report.IsValid)
            {
                StringBuilder bad = new StringBuilder("[GWTS] vegetation apply: graph invalid:\n");
                foreach (GraphDiagnostic d in report.Diagnostics) { bad.AppendLine("  " + d.Severity + " " + d.Code + " node=" + (d.Node != null ? d.Node.NodeName : "(none)") + ": " + d.Message); }
                Debug.LogError(bad.ToString());
                return;
            }
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            if (bindings == null) { Debug.LogError("[GWTS] vegetation apply: root has no UCWorldGraphBindings."); return; }
            if (!bindings.IsVegetationRunning)
            {
                try { if (bindings.VegetationGraph != graph) { bindings.VegetationGraph = graph; EditorUtility.SetDirty(bindings); } }
                catch (Exception e) { Debug.LogError("[GWTS] vegetation apply: bind failed: " + e.Message); return; }
                Scene scene = SceneManager.GetActiveScene();
                if (scene.isDirty) { bool saved = EditorSceneManager.SaveScene(scene); Debug.Log("[GWTS] vegetation apply: scene saved with bound vegetation graph = " + saved); }
                var task = bindings.RunVegetationAsync();
                Debug.Log("[GWTS] vegetation apply: RunVegetationAsync started status=" + bindings.VegetationStatus);
            }
            else { Debug.Log("[GWTS] vegetation apply: already running status=" + bindings.VegetationStatus); }

            vegMonActive = true; vegMonRoot = root; vegMonBindings = bindings; vegMonStart = DateTime.Now; vegMonLastLog = DateTime.MinValue; vegMonLastFile = DateTime.MinValue; vegMonLastStatus = string.Empty;
            EditorApplication.update -= VegetationMonitorTick;
            EditorApplication.update += VegetationMonitorTick;
        }

        private static void VegetationCancel()
        {
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] vegetation cancel: no UniverseCreatorObject in the active scene."); return; }
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            if (bindings != null) { bindings.CancelVegetation(); }
            vegMonActive = false;
            EditorApplication.update -= VegetationMonitorTick;
            Debug.Log("[GWTS] vegetation cancel: requested.");
        }

        private static void VegetationMonitorReport()
        {
            Debug.Log("[GWTS] vegetation monitor: active=" + vegMonActive + " lastStatus=" + (vegMonBindings != null ? vegMonBindings.VegetationStatus : "(none)"));
        }

        private static void VegetationMonitorTick()
        {
            if (!vegMonActive) { EditorApplication.update -= VegetationMonitorTick; return; }
            DateTime now = DateTime.Now;
            if ((now - vegMonLastLog).TotalSeconds < 2.0) { return; }
            vegMonLastLog = now;
            string status = vegMonBindings != null ? vegMonBindings.VegetationStatus : "(no binding)";
            long rev = vegMonBindings != null ? vegMonBindings.VegetationRevision : 0;
            bool running = vegMonBindings != null && vegMonBindings.IsVegetationRunning;
            int ws = 0;
            try { ws = (int)(System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)); } catch (Exception) { }
            double elapsed = (now - vegMonStart).TotalSeconds;
            bool changed = status != vegMonLastStatus;
            if (changed || (now - vegMonLastFile).TotalSeconds >= 5.0)
            {
                vegMonLastStatus = status;
                vegMonLastFile = now;
                string line = "[GWTS] vegetation monitor t=" + elapsed.ToString("0", CultureInfo.InvariantCulture) + "s rev=" + rev + " running=" + running + " ws=" + ws + "MB status=" + status;
                try { File.AppendAllText("Temp/gwts_vegetation_monitor.txt", now.ToString("HH:mm:ss") + " " + line + "\n"); } catch (Exception) { }
                WriteStatus(line);
                if (changed) { Debug.Log(line); }
            }
            bool failed = status.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0;
            bool done = (!running && vegMonBindings != null && elapsed > 1.0) || failed;
            if (done)
            {
                string line = "[GWTS] vegetation monitor finished t=" + elapsed.ToString("0", CultureInfo.InvariantCulture) + "s rev=" + rev + " running=" + running + " ws=" + ws + "MB status=" + status;
                try { File.AppendAllText("Temp/gwts_vegetation_monitor.txt", now.ToString("HH:mm:ss") + " " + line + "\n"); } catch (Exception) { }
                WriteStatus(line);
                Debug.Log(line);
                vegMonActive = false;
                EditorApplication.update -= VegetationMonitorTick;
            }
        }

        private static void VegetationStatusReport()
        {
            StringBuilder sb = new StringBuilder("[GWTS] vegetation status:\n");
            string path = GraphsFolder + "/" + VegetationGraphName + ".asset";
            Graph g = AssetDatabase.LoadAssetAtPath<Graph>(path);
            sb.AppendLine("  graph=" + (g != null ? path + " nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " domain=" + g.Domain : "(missing)"));
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator != null)
            {
                ScatterPrototypeLibrary lib = creator.scatterLibrary;
                if (lib == null) { sb.AppendLine("  library=null"); }
                else { sb.AppendLine("  library trees=" + lib.trees.Count + " shrubs=" + lib.shrubs.Count + " details=" + lib.details.Count + " objects=" + lib.objects.Count + " hasTrees=" + lib.HasTrees + " hasShrubs=" + lib.HasShrubs + " hasDetails=" + lib.HasDetails); }
                UCWorldGraphBindings b = root.GetComponent<UCWorldGraphBindings>();
                if (b != null) { sb.AppendLine("  bindings vegetationGraph=" + (b.VegetationGraph != null ? b.VegetationGraph.name : "null") + " status=" + b.VegetationStatus + " rev=" + b.VegetationRevision + " running=" + b.IsVegetationRunning); }
            }
            Debug.Log(sb.ToString());
        }
    }
}
