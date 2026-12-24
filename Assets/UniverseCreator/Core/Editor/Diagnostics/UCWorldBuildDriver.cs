// -----------------------------------------------------------------------------
//  Universe Creator - live world build driver (GWTS D38 fresh 20 km world)
//
//  Lives in Universe Builder (source of truth), synced to GWTS. Editor-only.
//  Driven from outside Unity by scripts\gwts_world_build.ps1 -> unity_live.ps1 ->
//  Temp/gwts_ai_request.txt -> UCLiveCommandBridge -> this class.
//  Builds the world ONLY through Universe Creator's own graph system, stock nodes
//  and stock build path (UniverseCreatorMenus.CreateWorld, ChunkManager.RebuildChunks).
//  Status: Temp/gwts_world_status.txt ; results: Temp/gwts_ai_result.txt.
// -----------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator;
using UniverseCreator.Editor;
using UniverseCreator.Editor.Utilities;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Biome;
using UniverseCreator.Nodes.Combiners;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Modifiers;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Selectors;
using UniverseCreator.TerrainSystem;
using UniverseCreator.Weather;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        public const string ScenePath = "Assets/GWTS/World/GrandWorld/Scenes/GrandWorld.unity";
        public const string GraphsFolder = "Assets/GWTS/World/GrandWorld/Graphs";
        public const string RootName = "GrandWorld";
        public const string TerrainGraphName = "GrandWorld_Terrain";
        public const string LightingGraphName = "GrandWorld_Lighting";
        public const string TextureGraphName = "GrandWorld_Texture";
        public const string StatusFile = "Temp/gwts_world_status.txt";
        public const string ReportsDir = "C:\\Users\\Admin\\GrandWorldTransit_AI\\reports";

        private const float SeaLevel = 0.26f;
        private const float WorldMaxHeightMetres = 1800f; // D43: 900 -> 1800 m so peaks reach the 0.72 snow line (1296 m) and carry real ice/snow caps

        // D38: the world graph is tuned for the 20 km world but every length scales with km
        // (s = km / 20) so the same recipe works for 12 .. 24 km.
        private const float RefKm = 20f;

        // ------------------------------------------------------------------
        //  Small helpers
        // ------------------------------------------------------------------

        private static float F(string[] parts, int index, float fallback)
        {
            float v;
            return parts.Length > index && float.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        private static string N(float v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        private static void WriteStatus(string text)
        {
            try { File.WriteAllText(StatusFile, text); } catch (Exception) { }
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FieldInfo f = null;
            for (Type t = target.GetType(); t != null && f == null; t = t.BaseType)
                f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (f == null) { Debug.LogError("[GWTS] world: field '" + name + "' not found on " + target.GetType().Name); return; }
            f.SetValue(target, value);
        }

        /// <summary>Clears the hidden UC-T09-04 saved terrain grid so the world is sized from worldSizeKm again.</summary>
        private static void ResetSavedTerrainGrid(UniverseCreatorObject creator)
        {
            FieldInfo cells = typeof(UniverseCreatorObject).GetField("savedTerrainCells", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo cellSize = typeof(UniverseCreatorObject).GetField("terrainGridCellSize", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo span = typeof(UniverseCreatorObject).GetField("terrainGridReferenceSpanMetres", BindingFlags.Instance | BindingFlags.NonPublic);
            if (cells == null || cellSize == null || span == null)
            {
                Debug.LogWarning("[GWTS] world: saved terrain grid fields not found on UniverseCreatorObject; grid not reset.");
                return;
            }
            object old = cells.GetValue(creator);
            bool had = old != null && !(old is CoordRect r && r.size.x == 0 && r.size.z == 0);
            cells.SetValue(creator, new CoordRect(0, 0, 0, 0));
            cellSize.SetValue(creator, 0f);
            span.SetValue(creator, 0f);
            if (had) { Debug.Log("[GWTS] world: cleared saved terrain grid (" + old + ") so the new world size defines the lattice."); }
        }

        private static UniverseCreatorObject FindWorld(out GameObject root)
        {
            root = null;
            Scene scene = SceneManager.GetActiveScene();
            foreach (GameObject g in scene.GetRootGameObjects())
            {
                if (g == null) { continue; }
                UniverseCreatorObject uc = g.GetComponent<UniverseCreatorObject>();
                if (uc != null) { root = g; return uc; }
            }
            return null;
        }

        private static Transform FindRootTransform(Scene scene, string name)
        {
            foreach (GameObject g in scene.GetRootGameObjects())
                if (g != null && g.name == name) { return g.transform; }
            return null;
        }

        /// <summary>Creates an asset folder chain ("Assets/A/B/C") with AssetDatabase.CreateFolder when missing.</summary>
        private static void EnsureAssetFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder)) { return; }
            folder = folder.Replace('\\', '/');
            if (folder.StartsWith("Assets/")) { folder = folder.Substring(7); }
            string[] segs = folder.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string cur = "Assets";
            for (int i = 0; i < segs.Length; i++)
            {
                string next = cur + "/" + segs[i];
                if (!AssetDatabase.IsValidFolder(next)) { AssetDatabase.CreateFolder(cur, segs[i]); }
                cur = next;
            }
        }

        /// <summary>Returns a fresh graph asset at folder/name.asset, replacing our own generated file if present.</summary>
        private static Graph CreateOrReplaceGraph(UCGraphDomain domain, string folder, string name)
        {
            EnsureAssetFolder(folder);
            string path = folder + "/" + name + ".asset";
            if (AssetDatabase.LoadAssetAtPath<Graph>(path) != null)
                AssetDatabase.DeleteAsset(path);
            Graph g = ScriptableObject.CreateInstance<Graph>();
            g.name = name;
            g.SetDomain(domain);
            Graph saved = GraphAssetUtility.SaveAsset(g, folder, name);
            if (saved == null) { Debug.LogError("[GWTS] world: could not save graph " + path); }
            return saved;
        }

        private static void SaveGraph(Graph graph)
        {
            if (graph == null) { return; }
            EditorUtility.SetDirty(graph);
            AssetDatabase.SaveAssets();
        }

        private static void Connect(Graph g, Generator from, int outPort, Generator to, int inPort)
        {
            if (from == null || to == null) { Debug.LogError("[GWTS] world: connect with null node"); return; }
            if (!g.AddConnection(new Connection(from.id, outPort, to.id, inPort)))
                Debug.LogError("[GWTS] world: connection rejected " + from.NodeName + "[" + outPort + "] -> " + to.NodeName + "[" + inPort + "]");
        }

        private static T Add<T>(Graph g, Vector2 pos) where T : Generator, new()
        {
            T n = g.AddNode<T>();
            n.editorPosition = pos;
            return n;
        }

        private static Texture2D LoadSurfaceTex(string set, string file)
        {
            string path = SurfacesRoot + "/" + set + "/" + file;
            Texture2D t = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (t == null) { Debug.LogWarning("[GWTS] surface texture missing: " + path); }
            return t;
        }

        // ------------------------------------------------------------------
        //  world_create [km] [fresh]
        // ------------------------------------------------------------------

        public static void WorldCreate(string[] parts)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] world: refused, Editor is in Play mode."); return; }
            float km = F(parts, 1, 20f);
            if (km < 4f) { km = 4f; }
            if (km > 40f) { km = 40f; }
            bool freshToken = false;
            for (int i = 2; i < parts.Length; i++)
                if (string.Equals(parts[i], "fresh", StringComparison.OrdinalIgnoreCase)) freshToken = true;

            EnsureAssetFolder(ScenePath.Substring(0, ScenePath.LastIndexOf('/')));
            EnsureAssetFolder(GraphsFolder);
            EnsureAssetFolder(GeneratedFolder);
            EnsureAssetFolder(MasksFolder);

            Scene scene = SceneManager.GetActiveScene();
            if (scene.path != ScenePath)
            {
                if (scene.isDirty && !string.IsNullOrEmpty(scene.path)) { EditorSceneManager.SaveScene(scene); }
                if (File.Exists(ScenePath)) { scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single); }
                else { scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); }
            }
            if (freshToken) { WorldClear(); }   // D22: wipe every chunk + saved archive before rebuilding from zero

            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null)
            {
                creator = UniverseCreatorMenus.CreateWorld(GraphTemplates.Template.Empty, false);
                if (creator == null) { Debug.LogError("[GWTS] world: CreateWorld returned null"); return; }
                root = creator.gameObject;
                root.name = RootName;
            }
            else
            {
                Debug.Log("[GWTS] world: reusing existing root '" + root.name + "'");
            }

            // --- world settings (Docs/WORLD_BUILD.md section 1) ---
            creator.graph = null;           // avoid auto-regeneration while settings change
            creator.worldPreset = null;
            creator.seed = 55117;
            creator.worldSizeKm = km;
            creator.maxHeightMeters = WorldMaxHeightMetres;
            creator.resolution = 513;
            // D38: 2 km chunks on a 20 km world -> 10 x 10 = 100 chunks. chunkCountPerSide 10 <= 16 so
            // GetChunkResolution keeps 513 (3.9 m per vertex), and 100 chunks instead of 400 cuts the
            // generation wall time to a quarter.
            creator.chunkSizeMeters = Mathf.Max(1000f, km * 1000f / 10f);
            creator.worldOriginOffset = Vector2.zero;
            creator.maxWorldOriginDistance = 100000f;
            creator.streamingEnabled = false;
            creator.residentWindowPerSide = 5;
            creator.highLODRingSize = 1;
            creator.bufferRingWidth = 1;
            creator.recenterThreshold = 0.55f;
            creator.acuityPixels = 1f;
            creator.pixelErrorFloor = 1f;
            creator.densityHysteresis = 0.5f;
            creator.castShadows = true;
            creator.drawInstanced = true;
            creator.generateCollider = true;
            creator.enableGPUInstancing = true;
            creator.drawDistance = 3000f;
            creator.lodBias = 1f;
            creator.maxConcurrentChunks = 2;     // D17 / rule 7e: 2 concurrent chunk workers
            creator.previewQuality = PreviewQuality.Full;
            creator.autoRegenerate = false;
            creator.showWireframePreview = true;
            creator.captureManualEditsOnRegenerate = true;
            creator.progressiveChunkReveal = true;
            SetPrivateField(creator, "chunkCommitBudgetMs", 4f);
            SetPrivateField(creator, "productMemoryAuto", false);
            SetPrivateField(creator, "fullDetailLargeWorld", false);
            ResetSavedTerrainGrid(creator);
            creator.ValidateSettings();
            // Product memory budget: never below UC's own recommendation (UC warns when limit < recommended).
            int recommended = creator.RecommendedProductMemoryMiB();
            int budget = Mathf.Max(recommended + 512, recommended < 4096 ? 4096 : recommended + 512);
            SetPrivateField(creator, "productMemoryBudgetMiB", budget);
            creator.RefreshProductMemoryLimit();

            // --- camera: a fresh scene has no PlayerCamera; create one over the south coast facing north ---
            float half = km * 500f;
            Transform cam = FindRootTransform(scene, "PlayerCamera");
            if (cam == null)
            {
                GameObject camGo = new GameObject("PlayerCamera");
                camGo.tag = "MainCamera";
                Camera c = camGo.AddComponent<Camera>();
                camGo.AddComponent<AudioListener>();
                float camY = half * 0.42f;
                float camZ = -half * 1.05f;
                camGo.transform.position = new Vector3(0f, camY, camZ);
                float pitch = Mathf.Atan2(camY - 100f, -camZ) * Mathf.Rad2Deg;
                camGo.transform.rotation = Quaternion.Euler(pitch, 0f, 0f);
                c.fieldOfView = 55f;
                c.farClipPlane = half * 6f + 20000f;
                c.nearClipPlane = 1f;
                cam = camGo.transform;
                Debug.Log("[GWTS] world: created PlayerCamera at " + cam.position + " pitch=" + N(pitch));
            }
            ChunkManager chunks = creator.Chunks;
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            if (bindings == null) { bindings = root.AddComponent<UCWorldGraphBindings>(); }
            if (chunks != null) { chunks.focus = cam; }
            bindings.EnvironmentSampleTarget = cam;

            // --- lighting graph ---
            Graph lighting = CreateOrReplaceGraph(UCGraphDomain.LightingClimateWeather, GraphsFolder, LightingGraphName);
            if (lighting != null) { BuildLightingGraph(lighting, km); SaveGraph(lighting); }

            // --- main terrain graph ---
            Graph terrain = CreateOrReplaceGraph(UCGraphDomain.TerrainWater, GraphsFolder, TerrainGraphName);
            if (terrain != null) { BuildMainGraph(terrain, km); }

            // --- water system settings (guide section 12), then push to graph ---
            UCWaterSystemManager water = root.GetComponentInChildren<UCWaterSystemManager>(true);
            if (water != null)
            {
                water.source = UCWaterSystemManager.WaterSource.Both;
                water.waterLayer = LayerMask.NameToLayer("Water");
                water.driveWorldWaterLayer = true;
                water.nodeSeaLevel = SeaLevel;
                water.newBodyBedSource = UCWaterBody.BedSource.Terrain;
                water.newBodyBuildTrigger = UCWaterBody.BuildTrigger.Manual;
                if (terrain != null)
                {
                    int pushed = water.ApplyToGraph(terrain);
                    Debug.Log("[GWTS] world: WaterSystem Push To Graph updated " + pushed + " sea-level readers, layer=" + water.waterLayer);
                }
                EditorUtility.SetDirty(water);
            }
            else { Debug.LogWarning("[GWTS] world: WaterSystem manager not found under root."); }
            if (terrain != null) { SaveGraph(terrain); }

            // --- weather clock / site / wind ---
            UCWeatherSystemManager weather = root.GetComponentInChildren<UCWeatherSystemManager>(true);
            if (weather != null)
            {
                weather.pauseTime = false;
                weather.timeScale = 120f;
                weather.startDayOfYear = 100;
                weather.startHourOfDay = 10f;
                try { weather.SetCalendarTime(1, 100, 10f); } catch (Exception e) { Debug.LogWarning("[GWTS] world: SetCalendarTime: " + e.Message); }
                weather.latitudeDeg = 8f;
                weather.latitudeSpanDeg = 0f;
                weather.longitudeSpanDeg = 0f;
                weather.longitudeDeg = 45f;
                weather.clockReferenceMeridianDeg = 45f;
                weather.standardMeridianDeg = 45f;
                weather.axialTiltDeg = 23.44f;
                weather.northBearingDeg = 0f;
                weather.windEnabled = true;
                weather.EnsureWind();
                // D44: regional weather OFF. At latitude 8 (ITCZ) UC's regional cloud model resolves the
                // mid+high decks to 100% cover, and SkyLightSplit.DirectionalLux = 0.85*(1-cover) = 0
                // kills the sun beam (intensity 0.001 at noon, ambient dimmed to 10% = night look).
                // The authored sky below (cloudCoverage 0.4 + graph biases -0.08/-0.05 = 0.27 partly cloudy)
                // gives a bright physical noon. Regional pressure/fronts stay off; authored weather drives.
                weather.enableRegionalWeather = false;
                weather.enableLiveWeatherSim = false;
                weather.weatherDrivesWind = true;
                weather.simulateSurfaceResponse = true;
                weather.cloudCoverage = 0.4f;
                weather.rainIntensity = 0.25f;
                weather.snowIntensity = 0f;
                weather.surfaceWetness = 0.15f;
                weather.fogDensity = 0.05f;
                weather.visibilityMetres = 8000f;
                weather.dryingSeconds = 90f;
                EditorUtility.SetDirty(weather);
            }
            else { Debug.LogWarning("[GWTS] world: WeatherSystem manager not found under root."); }

            // --- lighting trims ---
            UCLightingSystemManager light = root.GetComponentInChildren<UCLightingSystemManager>(true);
            if (light != null)
            {
                light.lightingEnabled = true;
                light.moonEnabled = true;
                light.followAdaptiveQuality = false;
                light.lightingTierOverride = UniverseCreator.Optimization.AdaptiveQuality.QualityTier.High;
                var s = light.settings;
                s.turbidity = 3f;
                s.sunDiscSizeDeg = 0.53f;
                s.moonDiscSizeDeg = 0.52f;
                s.enableStars = true;
                s.starBrightness = 1f;
                s.cloudSoftensShadows = true;
                s.enableModuleTonemapping = true;
                s.exposureMode = UniverseCreator.TerrainSystem.Lighting.ExposureMode.Physical;
                s.nightFloorLux = 0.002f;
                s.enableIrradianceGI = true;
                s.probeSpacing = 32f;
                s.probesPerFrame = 8;
                s.bounceStrength = 0.6f;
                EditorUtility.SetDirty(light);
            }
            else { Debug.LogWarning("[GWTS] world: LightingSystem manager not found under root."); }

            // --- bind lights + terrain, save ---
            if (lighting != null) { bindings.LightingGraph = lighting; }
            if (terrain != null) { creator.graph = terrain; }
            EditorUtility.SetDirty(bindings);
            EditorUtility.SetDirty(creator);
            EditorUtility.SetDirty(root);
            EditorSceneManager.MarkSceneDirty(scene);
            bool saved = EditorSceneManager.SaveScene(scene, ScenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("[GWTS] world: create " + N(km) + " km done saved=" + saved + " root=" + root.name +
                      " chunkCountPerSide=" + creator.chunkCountPerSide + " chunkSizeM=" + N(creator.chunkSizeMeters) + " chunkRes=" + creator.GetChunkResolution() +
                      " recommendedMemMiB=" + creator.RecommendedProductMemoryMiB() + " budgetMiB=" + budget + " sameWorldRender=" + creator.ShouldRenderWholeWorld());
        }
    }
}
