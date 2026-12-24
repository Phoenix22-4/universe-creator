// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 1: Terrain Core
//
//  File:    UniverseCreatorInspector.cs
//  Purpose: Graph assignment guides an unconfigured world; an assigned graph
//           exposes the saved terrain, streaming and generation settings.
//
//  INPUT RULE
//  ----------
//  Nothing commits per keystroke. Text boxes commit on Enter or focus-out;
//  sliders commit on drag-release (hotControl back to 0), showing the pending
//  number greyed until then. Every commit can start a full regeneration, so a
//  per-keystroke control would queue one generation per character typed.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UniverseCreator.TerrainSystem;
using UniverseCreator.Nodes;
using UniverseCreator.Editor.Windows;
using UniverseCreator.Editor.Utilities;

namespace UniverseCreator.Editor.Inspectors
{
    [CustomEditor(typeof(UniverseCreatorObject))]
    public class UniverseCreatorInspector : UnityEditor.Editor
    {
        // Static so the sections stay where the user left them when reselecting.
        private static bool graphInfoFoldout = true;
        private static bool worldFoldout = true;
        private static bool chunkFoldout = true;
        private static bool terrainFoldout;
        private static bool layersFoldout;
        private static bool foliageFoldout;
        private static bool treeLibFoldout;
        private static bool shrubLibFoldout;
        private static bool grassLibFoldout;
        private static bool objectLibFoldout;
        private static bool budgetFoldout;
        private static bool performanceFoldout;
        private static bool generationFoldout;
        private static bool statsFoldout;
        private bool growthPreviewFoldout;
        private bool preserveInteriorWhenResizing;
        private Vector2? growthPreviewSize;

        // Focus-out text box state. Only one control holds focus, so one buffer.
        private string focusedField = "";
        private string pendingText = "";

        // Slider drag state. Only one slider can be dragged, so one buffer.
        private string liveSliderField;
        private float liveSliderValue;
        // True once a real drag (a MouseDrag event) happens during the current slider grab.
        // A bare click on the track jumps an IMGUI slider's value but produces no MouseDrag,
        // so this stays false and the click is discarded instead of committing + regenerating
        // - the fix for "clicking the Max Height slider flattens the terrain" (R2-10 / §19).
        private bool sliderDragged;

        // Set once per OnInspectorGUI so the control helpers can record undo.
        private UniverseCreatorObject ucTarget;
        private bool valueChanged;

        // Task 39.2: one temporary mesh form for the selected roster entry.
        private object meshSourceEntry;
        private Mesh sourceMesh;
        private Material[] sourceMaterials = System.Array.Empty<Material>();
        private string meshSaveProblem;

        private void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
        }

        // Repaints the inspector while a build is running, and does nothing else.
        //
        // This used to call PumpCompleted() on every editor tick as well, which made
        // it a second, competing driver: EditModeChunkDriver already pumps every
        // world in the scene, so selecting the world doubled the pump rate and
        // applying chunks became dependent on whether the inspector happened to be
        // open. EditorApplication.update also fires far more often while the mouse
        // is moving, so that per-tick pump is what made the terrain look like it was
        // recomputing itself in response to the cursor.
        //
        // Repainting is the inspector's own business and stays here - without it the
        // progress bar and the chunk counters freeze mid-build - but it is gated so
        // that a settled world costs nothing.
        private void OnEditorUpdate()
        {
            UniverseCreatorObject uc = target as UniverseCreatorObject;
            if (uc == null) return;

            if (uc.IsGenerating) Repaint();
        }

        /// <summary>Shows assignment guidance until a terrain graph is assigned, then saved settings with Undo and the existing regeneration policy.</summary>
        public override void OnInspectorGUI()
        {
            UniverseCreatorObject uc = (UniverseCreatorObject)target;
            ucTarget = uc;
            valueChanged = false;

            DrawHeaderBar(uc);
            EditorGUILayout.Space(6);
            DrawFarFromOriginWarning(uc);
            DrawMissingManagerWarning(uc);
            DrawGraphSlot(uc);

            // UC repair 31: an unassigned world exposes assignment only, without mutating saved terrain or settings.
            if (uc.graph == null)
            {
                DrawNoGraphState(uc);
                return;
            }
            else
            {
                EditorGUILayout.Space(8);
                DrawGraphInfo(uc);
            }
            EditorGUILayout.Space(4);
            DrawWorldSettings(uc);
            EditorGUILayout.Space(4);
            DrawChunkSettings(uc);
            EditorGUILayout.Space(4);
            DrawTerrainSettings(uc);
            EditorGUILayout.Space(4);
            DrawLayerSettings(uc);
            EditorGUILayout.Space(4);
            // UC-T06-15: vegetation authoring no longer adds a navigation section to the parent.
            DrawPerformanceSettings(uc);
            EditorGUILayout.Space(4);
            DrawGenerationSettings(uc);
            EditorGUILayout.Space(4);
            DrawStats(uc);
            EditorGUILayout.Space(10);
            DrawActionBar(uc);

            if (valueChanged)
            {
                uc.ValidateSettings();
                EditorUtility.SetDirty(uc);
                if (uc.autoRegenerate) Regenerate(uc, "Setting changed - regenerating");
            }

            // A running generation has to redraw the header spinner and the
            // enabled state of Regenerate/Cancel.
            if (uc.IsGenerating) Repaint();
        }

        // =====================================================================
        //  HEADER
        // =====================================================================

        // Not UCInspectorUI.HeaderBar: this bar carries a live cancel button, which
        // that helper has no room for. It borrows the accent strip only, so the two
        // header styles still match.
        // Only appears when the world is genuinely far out, so a correctly placed world
        // never sees it. Far-out worlds lose float precision across the heightfield,
        // which shows up as jitter, z-fighting and cracks between cells.
        private void DrawFarFromOriginWarning(UniverseCreatorObject uc)
        {
            // One threshold, owned by the world (maxWorldOriginDistance), so the warning
            // here and the origin row in World Settings can never disagree about what
            // "too far" means. The old local Max(10000, span*4) rule was a second,
            // competing limit that ignored the authored field entirely.
            if (!uc.IsFarFromOrigin()) return;

            float distance = uc.OriginDistanceMetres();

            EditorGUILayout.HelpBox(
                "This world sits " + (distance / 1000f).ToString("0.#") + " km from the origin, " +
                "past its " + (uc.maxWorldOriginDistance / 1000f).ToString("0.#") + " km limit - " +
                "far enough that float precision degrades across the terrain and the surface " +
                "can jitter or crack between cells. Nothing about the world changes by moving " +
                "it - the graph is evaluated from the world seed and origin offset, not the " +
                "transform.", MessageType.Warning);

            if (UCInspectorUI.TintedButton("Move World To Origin", UCInspectorUI.ButtonBlue))
            {
                Undo.RecordObject(uc.transform, "Move World To Origin");
                Vector3 p = uc.transform.position;
                uc.transform.position = new Vector3(0f, p.y, 0f);

                ChunkManager cm = uc.GetComponentInChildren<ChunkManager>();
                if (cm != null) cm.RebuildLayout();

                SceneView.RepaintAll();
            }

            EditorGUILayout.Space(6);
        }

        // A world authored before a manager shipped keeps the system child but not the
        // component, so that child's inspector shows a Transform and nothing else.
        // From inside the empty inspector there is no way to tell a missing component
        // from a broken editor, and this is the only surface an author is guaranteed to
        // be looking at: the warning belongs here, on the world, not on the child that
        // cannot draw it. Silent on a complete world.
        private void DrawMissingManagerWarning(UniverseCreatorObject uc)
        {
            string missing = UniverseCreatorMenus.MissingManagers(uc);
            if (missing.Length == 0) return;

            EditorGUILayout.HelpBox(
                "This world is missing " + missing + ". The system child is there but " +
                "carries no component, which is why its inspector looks empty. Worlds " +
                "created before a manager shipped never received it. Repairing attaches " +
                "only what is absent - the graph, terrain, water and every setting " +
                "already on this world are untouched, and it is undoable.",
                MessageType.Warning);

            if (UCInspectorUI.TintedButton("Repair Hierarchy", UCInspectorUI.ButtonAmber))
            {
                int attached = UniverseCreatorMenus.RepairHierarchy(uc);
                Debug.Log("[UC] Repair Hierarchy: attached " + attached +
                          (attached == 1 ? " manager to " : " managers to ") + uc.name + ".");
            }

            EditorGUILayout.Space(6);
        }

        private void DrawHeaderBar(UniverseCreatorObject uc)
        {
            Rect row = EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            UCInspectorUI.AccentStrip(row, UCInspectorUI.HeaderTeal);

            GUILayout.Space(4);

            // The product's own mark, not Unity's built-in terrain glyph. This bar is the first thing an author
            // sees on selecting the world object, and a built-in glyph makes the tool look like a part of the
            // editor rather than like something with an author. The built-in stays as a fallback so the bar still
            // reads if the brand image has not been split into its Resources folder yet.
            Texture2D logo = UCIcons.Brand();
            if (logo == null) logo = UCIcons.Builtin("d_Terrain Icon");
            if (logo != null) GUILayout.Label(logo, GUILayout.Width(22), GUILayout.Height(22));

            GUIStyle titleStyle = new GUIStyle(EditorStyles.boldLabel);
            titleStyle.fontSize = 12;
            GUILayout.Label("Universe Creator World", titleStyle);

            GUILayout.FlexibleSpace();

            // Always reachable from the world object, whether or not a graph is assigned:
            // this bar draws before the no-graph early return, so a brand-new world can
            // still open the manual. Opens the HTML reader's copy off disk.
            if (GUILayout.Button(UCIcons.Content("Action_Help", "Open the Universe Creator manual", "Manual"),
                                 EditorStyles.miniButton, GUILayout.Height(18)))
            {
                UniverseCreator.Editor.UCManualLauncher.Open();
            }

            if (uc.IsGenerating)
            {
                GUILayout.Label("Generating...", EditorStyles.miniLabel);
                if (GUILayout.Button(UCIcons.Content("Action_Stop", "Cancel the running generation", "Stop"),
                                     EditorStyles.miniButton, GUILayout.Width(28), GUILayout.Height(18)))
                {
                    uc.CancelGeneration();
                }
            }

            EditorGUILayout.EndHorizontal();
        }

        // =====================================================================
        //  GRAPH SLOT
        // =====================================================================

        private void DrawGraphSlot(UniverseCreatorObject uc)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            Texture2D graphIcon = UCIcons.Get("Action_Graph");
            if (graphIcon != null) GUILayout.Label(graphIcon, GUILayout.Width(16), GUILayout.Height(16));
            GUILayout.Label("Node Graph", EditorStyles.boldLabel);
            EditorGUILayout.EndHorizontal();

            // The circle at the right of this field IS the graph picker. Clicking it
            // opens Unity's object browser filtered to Graph assets, i.e. the
            // "select graph" dialog. Graph being a ScriptableObject is what makes
            // this possible at all.
            EditorGUI.BeginChangeCheck();
            Graph picked = (Graph)EditorGUILayout.ObjectField(
                new GUIContent("Graph", "Drag a graph asset here, or click the circle to browse."),
                uc.graph, typeof(Graph), false);

            if (EditorGUI.EndChangeCheck())
            {
                AssignGraph(uc, picked);
            }

            EditorGUILayout.Space(4);

            EditorGUILayout.BeginHorizontal();

            using (new EditorGUI.DisabledScope(uc.graph == null))
            {
                if (GUILayout.Button(IconLabel("Action_Graph", "Open Node Graph",
                                               "Open this graph in the node editor"), GUILayout.Height(24)))
                {
                    GraphAssetUtility.Open(uc.graph);
                }
            }

            if (GUILayout.Button(IconLabel("Action_Add", "Create Empty",
                                           "Create a graph containing a Height Output node, assign it, and open it"),
                                 GUILayout.Height(24)))
            {
                CreateAndAssign(uc, GraphTemplates.Template.Empty);
            }

            if (GUILayout.Button(IconLabel("Action_Focus", "Topographic Map",
                                           "Open a 2D heightmap view of the world"),
                                 GUILayout.Height(24)))
            {
                UniverseCreator.Editor.Windows.UCTopographicMapWindow.ShowWindow();
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawNoGraphState(UniverseCreatorObject uc)
        {
            EditorGUILayout.Space(8);
            EditorGUILayout.HelpBox(
                "No terrain graph assigned. Assign a graph to reveal the world and child " +
                "settings. Saved terrain and settings are retained.\n\n" +
                "Click the circle on the Graph field to pick an existing graph, or use " +
                "Create Empty for a fresh one. An empty graph already contains a Height " +
                "Output node. Wire a height field into it, then Regenerate; automatic " +
                "generation follows the saved Auto Regenerate setting.",
                MessageType.Info);

            EditorGUILayout.Space(6);
            GUILayout.Label("Start From a Template", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();

            if (UCInspectorUI.TintedButton(IconLabel("Action_Add", "Empty Graph",
                                                    "Height Output only - you build the rest"),
                                           UCInspectorUI.ButtonBlue, 28f))
            {
                CreateAndAssign(uc, GraphTemplates.Template.Empty);
            }

            if (UCInspectorUI.TintedButton(
                    IconLabel("Action_Generate", "Simple Terrain",
                              "Perlin Noise -> Hydraulic Erosion -> Height Output, pre-wired"),
                    UCInspectorUI.ButtonGreen, 28f))
            {
                CreateAndAssign(uc, GraphTemplates.Template.SimpleTerrain);
            }

            EditorGUILayout.EndHorizontal();
        }

        // Creates the asset, assigns it, opens the node window, and generates.
        private void CreateAndAssign(UniverseCreatorObject uc, GraphTemplates.Template template)
        {
            Graph created = GraphAssetUtility.CreateAsset(template);
            if (created == null)
            {
                Debug.LogError("Universe Creator: could not create the graph asset.");
                return;
            }

            AssignGraph(uc, created);
            EditorGUIUtility.PingObject(created);
        }

        /// <summary>UC repair 31: shares graph assignment across parent and attached child Inspectors without a second rebuild policy.</summary>
        /// <param name="uc">Non-null world whose saved graph is edited.</param>
        /// <param name="picked">Assigned graph, including an empty asset, or null to clear the binding without destroying terrain.</param>
        /// <param name="openGraph">Whether to open the assigned asset's editor; false supports noninteractive authoring checks.</param>
        /// <remarks>Records Undo and marks the world dirty. A non-null assignment regenerates only when Auto Regenerate is enabled.</remarks>
        /// <exception cref="System.ArgumentNullException">The world is null.</exception>
        internal static void AssignGraph(UniverseCreatorObject uc, Graph picked, bool openGraph = true)
        {
            if (uc == null) throw new System.ArgumentNullException(nameof(uc));
            if (uc.graph == picked) return;
            Undo.RecordObject(uc, "Assign Graph"); uc.graph = picked; EditorUtility.SetDirty(uc);
            if (picked == null) return;
            if (openGraph) GraphAssetUtility.Open(picked);
            if (uc.autoRegenerate) Regenerate(uc, "Graph assigned - generating terrain");
        }

        // =====================================================================
        //  GRAPH INFO
        // =====================================================================

        private void DrawGraphInfo(UniverseCreatorObject uc)
        {
            graphInfoFoldout = Section(graphInfoFoldout, "Graph", "Action_NodeList",
                                       UCInspectorUI.HeaderPurple);
            if (!graphInfoFoldout) return;

            EditorGUI.indentLevel++;

            int nodeCount = uc.graph.nodes != null ? uc.graph.nodes.Count : 0;
            int connCount = uc.graph.connections != null ? uc.graph.connections.Count : 0;

            ReadOnlyRow("Asset", uc.graph.name);
            ReadOnlyRow("Nodes", nodeCount.ToString());
            ReadOnlyRow("Connections", connCount.ToString());

            List<string> errors = uc.graph.Validate();
            if (errors != null && errors.Count > 0)
            {
                EditorGUILayout.HelpBox(string.Join("\n", errors.ToArray()), MessageType.Warning);
            }
            else if (nodeCount == 0)
            {
                EditorGUILayout.HelpBox("Graph is empty. Open the node editor and add a Height Output node.",
                                        MessageType.Warning);
            }

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(IconLabel("Action_NodePalette", "Texture Graph",
                                           "Open the texture graph editor"), GUILayout.Height(22)))
            {
                TextureGraphWindow.OpenWindow();
            }
            if (GUILayout.Button(IconLabel("Action_Settings", "World Settings",
                                           "Open the world settings window"), GUILayout.Height(22)))
            {
                WorldSettingsWindow.OpenWindow();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(IconLabel("View_Map", "Topographic Map",
                                           "View the world's heightmap"), GUILayout.Height(22)))
            {
                Windows.UCTopographicMapWindow.ShowWindow();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  WORLD SETTINGS
        // =====================================================================

        private void DrawWorldSettings(UniverseCreatorObject uc)
        {
            worldFoldout = Section(worldFoldout, "World Settings", "Action_Tools",
                                   UCInspectorUI.HeaderBlue);
            if (!worldFoldout) return;

            EditorGUI.indentLevel++;

            // UC-T08-15: the existing preset authority must be reachable in the custom inspector.
            EditorGUI.BeginChangeCheck();
            var preset = (UCWorldPreset)EditorGUILayout.ObjectField(
                new GUIContent("World Preset", "Optional overrides for seed, world size, height and resolution. Clearing restores the original component values."),
                uc.worldPreset, typeof(UCWorldPreset), false);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(uc, "Change World Preset");
                uc.worldPreset = preset;
                uc.ApplyWorldPreset();
                valueChanged = true;
            }

            // Seed drives every noise node's sub-seed, so it gets a roll button.
            EditorGUILayout.BeginHorizontal();
            IntBox("Seed", "uc.seed", ref uc.seed, int.MinValue, int.MaxValue,
                   "Master seed. Reshuffles the world while keeping its character.");
            if (GUILayout.Button(UCIcons.Content("Action_Seed", "Roll a new random seed", "Roll"),
                                 GUILayout.Width(28), GUILayout.Height(18)))
            {
                Undo.RecordObject(uc, "Randomize Seed");
                uc.seed = Random.Range(1, int.MaxValue);
                valueChanged = true;
            }
            EditorGUILayout.EndHorizontal();

            FloatSlider("World Size (km)", "uc.worldSizeKm", ref uc.worldSizeKm, 0.1f, 32f, "F2",
                        "Side length of the world in kilometres.");
            FloatSlider("Max Height (m)", "uc.maxHeightMeters", ref uc.maxHeightMeters, 10f, 5000f, "F0",
                        "A heightmap value of 1.0 maps to this many metres.");

            // Snaps to 2^n+1 in ValidateSettings: Unity's TerrainData takes nothing else.
            IntBox("Resolution", "uc.resolution", ref uc.resolution, 33, 4097,
                   "Heightmap samples per chunk side. Snaps to 2^n+1.");

#if UNITY_EDITOR_WIN
            Toggle("Native Thermal Erosion", ref uc.useNativeThermalErosion,
                "Optional Windows Editor kernel for subsequent rebuilds. C# runs automatically if the kernel is unavailable.");
            ReadOnlyRow("Thermal Erosion", !uc.useNativeThermalErosion ? "Managed (off)" :
                EditorApplication.isPlayingOrWillChangePlaymode ? "Managed (Play mode)" : ThermalErosionNative.Status);
#endif

            Vector2Row("World Offset", ref uc.worldOriginOffset,
                       "Slides the sampling window through the noise field without moving the object.");

            // The origin clamp (float-precision guard). Shown even when the world is
            // correctly placed, so the state is never silent - a world at the origin
            // reads 0.0 km here and confirms it, rather than the inspector saying nothing
            // until it is already too far out.
            FloatSlider("Origin Clamp (m)", "uc.maxWorldOriginDistance",
                        ref uc.maxWorldOriginDistance, 1000f, 1000000f, "F0",
                        "Metres from the origin past which the world root is flagged for clamping. " +
                        "A root far from the origin degrades float precision into jitter and cracks.");
            float originKm = uc.OriginDistanceMetres() / 1000f;
            ReadOnlyRow("Origin Distance", originKm.ToString("0.###") + " km"
                        + (uc.IsFarFromOrigin() ? "   (past the clamp - see warning above)" : "   (within the clamp)"));

            EditorGUILayout.Space(2);
            InfoRow(string.Format("{0:F0} x {0:F0} m   |   {1:F2} m per heightmap sample",
                                  uc.worldSizeKm * 1000f, uc.GetMetersPerPixel()));

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  CHUNK SETTINGS
        // =====================================================================

        private void DrawChunkSettings(UniverseCreatorObject uc)
        {
            chunkFoldout = Section(chunkFoldout, "Chunk Settings (25+1 Virtual Grid)", "View_Frame",
                                   UCInspectorUI.HeaderTeal);
            if (!chunkFoldout) return;

            EditorGUI.indentLevel++;

            // Chunk SIZE is authored; the count is derived from it and the world size.
            // Type 1000 and get 1 km tiles - the count follows, it is not a second dial.
            FloatSlider("Chunk Size (m)", "uc.chunkSizeMeters", ref uc.chunkSizeMeters, 50f,
                        Mathf.Max(50f, uc.worldSizeKm * 1000f), "F0",
                        "Metres per tile - the authored value. Chunk count follows from this and world size.");
            uc.ValidateSettings();
            ReadOnlyRow("Chunks Per Side", uc.chunkCountPerSide + " (derived from world size / chunk size)");
            DrawTerrainGrowthPreview(uc);

            // Hybrid streaming toggle. On by default; only engages when the world is
            // bigger than the resident window, so a small world stays whole and pays
            // nothing whether this is ticked or not.
            Toggle("Stream At Runtime", ref uc.streamingEnabled,
                   "On: a large world streams a window around the player in play mode. "
                   + "It only engages when the world is bigger than the resident window - "
                   + "a small world stays whole either way. Untick to force whole-world at "
                   + "runtime (only safe if it fits in memory).");
            bool worldFits = (uc.chunkCountPerSide - 1) / 2 <= uc.GetStreamRadius();
            ReadOnlyRow("Runtime Mode", !uc.streamingEnabled || worldFits
                        ? "Whole world (no streaming - world fits the window)"
                        : "Streaming window (world larger than resident window)");

            // High-LOD ring and resident window are runtime streaming, sized against the
            // resident window - 'the 25' - not the whole-world subdivision.
            IntSlider("Resident Window", "uc.residentWindowPerSide", ref uc.residentWindowPerSide, 1,
                      UniverseCreatorObject.MaxResidentWindowPerSide,
                      "Tiles per side kept loaded around the player at runtime. Odd only, not tied to world size.");
            IntSlider("High-LOD Ring", "uc.highLODRingSize", ref uc.highLODRingSize, 1,
                      Mathf.Max(1, uc.residentWindowPerSide),
                      "Side length of the full-fidelity centre square of the resident window.");
            IntSlider("Buffer Ring Width", "uc.bufferRingWidth", ref uc.bufferRingWidth, 0, 3,
                      "Extra rings generated ahead of the camera so streaming never shows a seam.");
            // UC-T09-04: authored presentation and collision limits use the same residency owner.
            IntSlider("Visibility Radius (cells)", "uc.visibilityRadiusCells", ref uc.visibilityRadiusCells, -1,
                      UniverseCreatorObject.MaxResidentWindowPerSide + 3,
                      "-1 retains the resident/buffer radius. Otherwise draws only this radius within residency; Visible demands can extend it.");
            IntSlider("Collision Radius (cells)", "uc.collisionRadiusCells", ref uc.collisionRadiusCells, -1,
                      UniverseCreatorObject.MaxResidentWindowPerSide + 3,
                      "-1 retains visible-LOD collision. Smaller values require the host to await accepted landing/collision demand before travel.");
            FloatSlider("Recentre Threshold", "uc.recenterThreshold", ref uc.recenterThreshold, 0f, 1f, "F2",
                        "Fraction of a chunk the player may cross before the grid shifts.");
            // UC-T08-15: these existing consumers were omitted by the custom inspector.
            Toggle("Frustum First Build Order", ref uc.frustumFirstBuildOrder,
                   "Prioritize pending cells visible to the main camera; does not change terrain detail.");
            Toggle("Load Unload Hysteresis", ref uc.loadUnloadHysteresis,
                   "Retain cells at the streaming boundary to reduce repeated loading when the focus moves back and forth.");

            // UC-T09-04: native retirement is explicit because revisiting trades retained native memory for uploads.
            Toggle("Retire Dormant Terrain", ref uc.retireDormantTerrain,
                      "Capture native painting, holes and foliage before retirement; revisit waits for accepted native restoration.");
            if (uc.retireDormantTerrain)
            {
                IntSlider("Dormant Cache (MiB)", "uc.dormantTerrainBudgetMiB", ref uc.dormantTerrainBudgetMiB, 8, 256,
                          "Per-world capture cap, including scratch. Refused cells retain their native content; shared ProductMemory still applies.");
                IntSlider("Distant Terrain Radius (cells)", "uc.farTerrainRadiusCells", ref uc.farTerrainRadiusCells, 0, 32,
                          "Zero disables. At most 16 saved dormant terrains draw beyond residency, with unchanged heights/holes, area-filtered paint and no foliage or collision.");
                if (uc.farTerrainRadiusCells > 0)
                    IntSlider("Distant Terrain Cache (MiB)", "uc.farTerrainBudgetMiB", ref uc.farTerrainBudgetMiB, 8, 128,
                              "Shared ProductMemory also caps these native display views. Refusals are shown on Chunk Manager; near content is preserved.");
            }

            EditorGUILayout.Space(2);
            InfoRow(string.Format("Chunk size: {0:F0} m   |   {1} tiles total   |   resident {2} + buffer {3}",
                                  uc.GetChunkSize(), uc.chunkCountPerSide * uc.chunkCountPerSide,
                                  uc.residentWindowPerSide * uc.residentWindowPerSide, uc.GetBufferChunkCount()));

            EditorGUI.indentLevel--;
        }

        // UC-T09-04: planning edits stay local until the explicit expansion action.
        private void DrawTerrainGrowthPreview(UniverseCreatorObject world)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            growthPreviewFoldout = EditorGUILayout.Foldout(growthPreviewFoldout, "World Expansion", true);
            if (!growthPreviewFoldout) return;

            preserveInteriorWhenResizing = EditorGUILayout.Toggle(
                new GUIContent("Preserve interior when resizing",
                    "Keep the accepted interior and rebuild the affected border together with the new rows and columns."),
                preserveInteriorWhenResizing);
            if (!preserveInteriorWhenResizing) return;

            TerrainGridLayout current = world.GetTerrainGrid();
            Vector2 currentSize = new Vector2(current.Cells.size.x, current.Cells.size.z) * current.CellSize;
            Vector2 target = growthPreviewSize ?? currentSize;
            EditorGUI.BeginChangeCheck();
            target.x = EditorGUILayout.DelayedFloatField("Target Width (m, X)", target.x);
            target.y = EditorGUILayout.DelayedFloatField("Target Length (m, Z)", target.y);
            if (EditorGUI.EndChangeCheck()) growthPreviewSize = target;
            if (GUILayout.Button("Reset Preview"))
            {
                growthPreviewSize = null;
                target = currentSize;
            }

            if (TerrainGrowthPlan.TryCreate(current, target.x, target.y, out var plan, out string reason))
            {
                Coord cells = plan.Target.Cells.size;
                ReadOnlyRow("Actual Size", $"{cells.x * current.CellSize:0.##} × {cells.z * current.CellSize:0.##} m");
                ReadOnlyRow("Chunks (X × Z)", $"{cells.x} × {cells.z}");
                ReadOnlyRow("New Chunks", plan.AddedCount.ToString());
                ReadOnlyRow("Border Chunks to Rebuild", plan.RebuildCount.ToString());
                ReadOnlyRow("Chunks to Keep", plan.Protected.Count.ToString());
                var manager = world.Chunks;
                bool canStart = world.graph != null && manager != null && !world.IsGenerating && !manager.IsGenerating;
                using (new EditorGUI.DisabledScope(!canStart))
                {
                    if (GUILayout.Button("Expand World") && Regenerate(world, "World expansion", plan))
                        growthPreviewSize = null;
                }
                if (!canStart)
                    EditorGUILayout.HelpBox("Expansion requires an idle chunk manager and a terrain graph.", MessageType.Info);
            }
            else if (target != currentSize)
            {
                EditorGUILayout.HelpBox(reason, MessageType.Warning);
            }
            EditorGUILayout.HelpBox("Enter a larger width or length. Expansion adds whole chunks at the current chunk size.", MessageType.Info);
        }

        // =====================================================================
        //  TERRAIN RENDERING
        // =====================================================================

        private void DrawTerrainSettings(UniverseCreatorObject uc)
        {
            terrainFoldout = Section(terrainFoldout, "Terrain Rendering", "Action_PreviewMode",
                                     UCInspectorUI.HeaderGreen);
            if (!terrainFoldout) return;

            EditorGUI.indentLevel++;

            EditorGUI.BeginChangeCheck();
            Material mat = (Material)EditorGUILayout.ObjectField(
                new GUIContent("Material", "Applied to every generated chunk. Null uses Unity's default."),
                uc.terrainMaterial, typeof(Material), false);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(uc, "Change Terrain Material");
                uc.terrainMaterial = mat;
                valueChanged = true;
            }

            // Density is now the visual-acuity budget (L-49) floored at the source field's
            // Nyquist limit (L-50), derived per cell from the live view - not one authored
            // pixel-error number. These three are the honest dials that replace it.
            FloatSlider("Acuity Budget (px)", "uc.acuityPixels", ref uc.acuityPixels, 0.25f, 8f, "F2",
                        "Pixels of terrain silhouette error you accept. Resolution- and FOV-independent, " +
                        "so the on-screen error is the same on a phone and a monitor. Lower = more triangles.");
            FloatSlider("Pixel Error Floor", "uc.pixelErrorFloor", ref uc.pixelErrorFloor, 0.25f, 20f, "F2",
                        "Hard floor on the derived pixel error. The value is never driven below this even " +
                        "where the source heightmap could carry finer detail.");
            FloatSlider("Density Hysteresis", "uc.densityHysteresis", ref uc.densityHysteresis, 0f, 4f, "F2",
                        "Only re-write the pixel error when it moves more than this many pixels. Writing it " +
                        "rebuilds the patch LOD tree, so a still camera should write it zero times.");

            // The four native draw distances are derived from the Acuity Budget above, not
            // authored - each is the range at which its own feature drops below that budget
            // (Geometry/AngularError). They are read-only and move together when the budget
            // changes. Basemap sits here beside its source; detail and tree distances are
            // shown read-only in their own sections below.
            ReadOnlyRow("Basemap Distance", $"{uc.basemapDistance:F0} m   (derived from Acuity Budget)");

            Toggle("Cast Shadows", ref uc.castShadows,
                   "Disable on mobile for a large fill-rate saving.");
            Toggle("Draw Instanced", ref uc.drawInstanced,
                   "Requires a material with instancing enabled.");
            Toggle("Generate Collider", ref uc.generateCollider,
                   "Off gives a visual-only preview with no physics cost.");

            ObjectSlot("Physics Material", ref uc.terrainPhysicsMaterial,
                       "Friction and bounce for the terrain surface. Empty uses Unity's default, " +
                       "which is slippery enough that vehicles slide on mild slopes.");

            EditorGUILayout.Space(2);
            EnumRow("Reflection Probes", ref uc.reflectionProbeUsage,
                    "How generated chunks sample reflection probes.");

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  TERRAIN LAYERS
        // =====================================================================

        // Splatmap channels index this array positionally, so channel 0 of every
        // Texture Output node paints whatever sits in element 0 here. Reordering the
        // list repaints the world without touching the graph.
        private void DrawLayerSettings(UniverseCreatorObject uc)
        {
            layersFoldout = Section(layersFoldout, "Terrain Layers", "Action_PreviewMode",
                                    UCInspectorUI.HeaderGreen);
            if (!layersFoldout) return;

            EditorGUI.indentLevel++;

            int count = uc.terrainLayers != null ? uc.terrainLayers.Length : 0;

            EditorGUI.BeginChangeCheck();
            int nextCount = EditorGUILayout.DelayedIntField(
                new GUIContent("Layer Count", "Number of paintable texture layers. " +
                               "Splatmap channels map to these in order."), count);
            if (EditorGUI.EndChangeCheck())
            {
                nextCount = Mathf.Clamp(nextCount, 0, 16);
                Undo.RecordObject(uc, "Change Layer Count");
                TerrainLayer[] resized = new TerrainLayer[nextCount];
                for (int i = 0; i < nextCount && i < count; i++) resized[i] = uc.terrainLayers[i];
                uc.terrainLayers = resized;
                valueChanged = true;
                count = nextCount;
            }

            for (int i = 0; i < count; i++)
            {
                EditorGUI.BeginChangeCheck();
                TerrainLayer next = (TerrainLayer)EditorGUILayout.ObjectField(
                    new GUIContent("Channel " + i, "Painted by splatmap channel " + i + "."),
                    uc.terrainLayers[i], typeof(TerrainLayer), false);
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(uc, "Change Terrain Layer");
                    uc.terrainLayers[i] = next;
                    valueChanged = true;
                }
            }

            if (count == 0)
                InfoRow("No layers assigned — chunks render untextured whatever the graph paints.");

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  TREES, GRASS AND DETAIL
        // =====================================================================

        // =====================================================================
        //  VEGETATION LIBRARY - HOSTED BY THE MANAGER
        //
        //  The five vegetation sections (foliage render settings, the four
        //  prototype lists, and the scatter budgets) used to draw inline in this
        //  world inspector. They now live under the Vegetation manager's
        //  inspector, which hosts THIS editor's own drawing code through
        //  DrawHostedVegetationLibrary - so there is exactly one editor, one set
        //  of load-bearing slider/focus-out/drag-commit helpers, and no second
        //  copy to drift out of sync. UC-T06-15 removes the parent's navigation
        //  section; keep this hosted editor until the shared graph authoring is migrated.
        // =====================================================================

        /// <summary>
        /// Draws the whole vegetation-authoring surface - foliage render settings,
        /// the four prototype lists, and the scatter budgets - and commits any edit
        /// exactly as the inline OnInspectorGUI path did. Called by the Vegetation
        /// manager's inspector, which hosts this editor so the sections render there
        /// while their code, and the fragile slider/focus-out helpers behind it,
        /// stay owned in one place.
        /// </summary>
        public void DrawHostedVegetationLibrary(UniverseCreatorObject uc)
        {
            DrawVegetationLibrary(uc, null, 0);
        }

        /// <summary>Edits one existing world-owned prototype through the Inspector's Undo and Apply workflow.</summary>
        internal void DrawSelectedVegetationPrototype(UniverseCreatorObject uc, UCScatterKind kind, int slot)
        {
            DrawVegetationLibrary(uc, kind, slot);
        }

        private void DrawVegetationLibrary(UniverseCreatorObject uc, UCScatterKind? kind, int slot)
        {
            if (uc == null) return;

            // This editor is a cached second instance owned by the manager; its
            // transient authoring state (focused field, live slider, drag latch)
            // is its own. Seed the per-pass state exactly as OnInspectorGUI does.
            ucTarget = uc;
            valueChanged = false;

            // UC-T06-09: compare inputs only on an editing event, avoiding prototype serialization on idle Layout/Repaint.
            bool compareAppearance = Event.current.type != EventType.Layout && Event.current.type != EventType.Repaint;
            ulong placementBefore = compareAppearance ? ScatterApplier.PlacementLibraryHash(uc.scatterLibrary) : 0;
            if (!kind.HasValue) DrawFoliageSettings(uc);
            bool foliageChanged = valueChanged;
            // Task 39.3: the browser hosts the same form and commits as the Inspector.
            int? selected = kind.HasValue ? slot : (int?)null;
            if (!kind.HasValue || kind == UCScatterKind.Tree) DrawTreeLibrary(uc, selected);
            if (!kind.HasValue || kind == UCScatterKind.Shrub) DrawShrubLibrary(uc, selected);
            if (!kind.HasValue || kind == UCScatterKind.Detail) DrawGrassLibrary(uc, selected);
            if (!kind.HasValue || kind == UCScatterKind.Object) DrawObjectLibrary(uc, selected);
            if (!kind.HasValue) DrawScatterBudgets(uc);

            // Same commit contract as the inline path: validate, dirty, and only
            // regenerate when the world opts into auto-regeneration. But this is the
            // VEGETATION library, so it takes the read-only re-scatter path (T-VEGLAW):
            // it re-dresses the existing terrain with the new prototypes instead of
            // rebuilding heights, textures and hydrology. Contrast the inline field path
            // (OnInspectorGUI), which may have changed a height/graph setting and so must
            // still take the full Regenerate.
            if (valueChanged)
            {
                uc.ValidateSettings();
                EditorUtility.SetDirty(uc);
                if (uc.autoRegenerate)
                {
                    var vegetation = UCVegetationSystemManager.ForWorld(uc.transform);
                    if (compareAppearance && !foliageChanged && vegetation != null &&
                        placementBefore == ScatterApplier.PlacementLibraryHash(uc.scatterLibrary))
                        vegetation.MarkAppearanceDirty(); // UC-T06-09: native tint/wind update preserves plant/collider instances.
                    else if (!uc.TryGetComponent<UCWorldGraphBindings>(out var bindings) || bindings.VegetationGraph == null)
                        Rescatter(uc, "Vegetation changed - re-scattering"); // UC-T06-15: bound graph placement edits remain pending until explicit Run / Apply.
                }
            }
        }

        private void DrawFoliageSettings(UniverseCreatorObject uc)
        {
            foliageFoldout = Section(foliageFoldout, "Trees, Grass & Detail", "View_LOD_High",
                                     UCInspectorUI.HeaderAmber);
            if (!foliageFoldout) return;

            EditorGUI.indentLevel++;

            Toggle("Draw Trees & Foliage", ref uc.drawTreesAndFoliage,
                   "Off strips all trees, grass and detail meshes from every chunk.");

            EditorGUILayout.Space(2);
            EditorGUILayout.LabelField("Detail Meshes & Grass", EditorStyles.miniBoldLabel);

            ReadOnlyRow("Detail Distance", $"{uc.detailObjectDistance:F0} m   (derived from Acuity Budget)");
            FloatSlider("Detail Density", "uc.detailObjectDensity",
                        ref uc.detailObjectDensity, 0f, 1f, "F2",
                        "Fraction of authored density actually drawn. The cheapest grass optimisation.");

            FloatSlider("Wind Strength", "uc.wavingGrassStrength",
                        ref uc.wavingGrassStrength, 0f, 1f, "F2", "Grass sway strength.");
            FloatSlider("Wind Amount", "uc.wavingGrassAmount",
                        ref uc.wavingGrassAmount, 0f, 1f, "F2", "How much grass bends per gust.");
            FloatSlider("Wind Speed", "uc.wavingGrassSpeed",
                        ref uc.wavingGrassSpeed, 0f, 1f, "F2", "Gust speed.");
            ColorRow("Wind Tint", ref uc.wavingGrassTint,
                     "Colour multiplied into grass as it waves.");

            EditorGUILayout.Space(2);
            EditorGUILayout.LabelField("Trees", EditorStyles.miniBoldLabel);

            ReadOnlyRow("Tree Distance", $"{uc.treeDistance:F0} m   (derived from Acuity Budget)");
            ReadOnlyRow("Billboard Start", $"{uc.treeBillboardDistance:F0} m   (derived from Acuity Budget)");
            FloatSlider("Fade Length", "uc.treeCrossFadeLength",
                        ref uc.treeCrossFadeLength, 0f, 200f, "F0",
                        "Metres over which the mesh-to-billboard swap blends. 0 pops visibly.");
            IntSlider("Max Full-Mesh Trees", "uc.treeMaximumFullLODCount",
                      ref uc.treeMaximumFullLODCount, 0, 500,
                      "How many trees stay full-mesh near the camera before billboarding.");

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  THE VEGETATION LIBRARY - FOUR SEPARATE SECTIONS
        //
        //  Trees, shrubs and grass are not one list with a type field, because
        //  they are not one thing. Each answers to wind differently, each answers
        //  to being walked into differently, and each reaches the world through a
        //  different engine mechanism:
        //
        //    Trees   TerrainData.treePrototypes. Wind comes from the WindZone and
        //            only the canopy moves; a trunk does not sway. One control.
        //    Shrubs  GameObjects with a trigger collider. The base holds, the crown
        //            gives, and a body walks through and squeezes it aside.
        //    Grass   TerrainData.detailPrototypes. No collider, no rigidbody at all
        //            - it lies over in a breeze and parts in the vertex shader.
        //    Objects Rocks and props. Solid colliders, no wind.
        //
        //  Splitting them in the UI is not cosmetic: the section a prototype sits
        //  in is what tells the generator which motion model and which physics
        //  state to give it. A prefab in the shrub list becomes walk-through; the
        //  same prefab in the object list becomes something you bump into.
        // =====================================================================

        private void DrawTreeLibrary(UniverseCreatorObject uc, int? selected)
        {
            if (!selected.HasValue)
            {
                EditorGUILayout.Space(4);
                treeLibFoldout = Section(treeLibFoldout, "Trees", "View_LOD_High", UCInspectorUI.HeaderGreen);
                if (!treeLibFoldout) return;
            }

            EditorGUI.indentLevel++;

            List<TreePrototypeDef> list = uc.scatterLibrary.trees;
            if (!selected.HasValue) ListCount("Tree Count", "Tree prototypes a Tree Scatter node can choose between. "
                    + "Index 0 is what a node with no prototype set uses.", list, 32);

            for (int i = selected.GetValueOrDefault(); i < list.Count && (!selected.HasValue || selected == i); i++)
            {
                TreePrototypeDef t = list[i];
                if (t == null) { list[i] = t = new TreePrototypeDef(); }

                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField(EntryTitle("Tree", i, t.prefab != null ? t.prefab.name : null),
                                           EditorStyles.miniBoldLabel);

                ObjectSlot("Prefab", ref t.prefab,
                           "The tree prefab. Needs a LOD Group or a SpeedTree/Nature shader to "
                         + "billboard properly at distance.");
                DrawMeshSource(t, ref t.prefab);

                // The only wind control a tree gets. Unity's tree renderer takes one
                // bend factor and drives the canopy with it - there is no separate
                // trunk term, because a trunk does not visibly move.
                FloatSlider("Wind Bend", "tree" + i + ".bend", ref t.bendFactor, 0f, 1f, "F2",
                            "How far the wind moves this tree's canopy. The trunk stays put - a "
                          + "tree does not sway like grass. Past ~0.5 it starts to look like rubber.");

                Vector2Row("Width Scale", ref t.widthScale, "Random trunk width range.");
                Vector2Row("Height Scale", ref t.heightScale, "Random trunk height range.");
                DrawPrototypeVariation(ref t.variation); // UC-T06-08: one shared prototype form, hosted by the existing vegetation owner.

                FloatSlider("Max Slope", "tree" + i + ".slope", ref t.maxSlope, 0f, 90f, "F0",
                            "Rejected on ground steeper than this.");
                AltitudeBand("tree" + i, ref t.minAltitude, ref t.maxAltitude);

                if (t.prefab == null)
                    InfoRow("No prefab — this slot is skipped when the world builds.");

                DrawPrototypeSpecies(uc, selected, UCScatterKind.Tree, i, t.eco, t.prefab);

                if (RemoveButton()) { list.RemoveAt(i); valueChanged = true; break; }
            }

            if (list.Count == 0)
                InfoRow("No tree prototypes. Tree Scatter nodes will place nothing.");

            EditorGUI.indentLevel--;
        }

        // UC-T06-08: authoring overlays existing node/species controls; a missing legacy block stays neutral until explicitly enabled.
        private void DrawPrototypeVariation(ref ScatterPrototypeVariation variation)
        {
            bool enabled = variation != null && variation.enabled;
            Toggle("Prototype Variation", ref enabled, "Additional stable size/yaw variation from each full world/layer/prototype key. Candidate positions stay fixed.");
            if (variation == null)
            {
                if (!enabled) return;
                variation = new ScatterPrototypeVariation();
            }
            variation.enabled = enabled;
            if (!enabled) return;
            Vector2Row("Overall Scale Range", ref variation.scaleRange, "Positive unitless multipliers on existing node/species/prototype sizing. 1,1 keeps it.");
            EnumRow("Scale Distribution", ref variation.scaleDistribution, "Uniform fills the range equally; Triangular concentrates near its midpoint.");
            Vector2Row("Yaw Offset (degrees)", ref variation.yawOffsetDegrees, "Additional local heading range, -360 to 360 degrees. 0,0 retains the node/process heading.");
            try { variation.Validate(); }
            catch (System.InvalidOperationException error) { EditorGUILayout.HelpBox(error.Message, MessageType.Error); }
        }

        private void DrawShrubLibrary(UniverseCreatorObject uc, int? selected)
        {
            if (!selected.HasValue)
            {
                EditorGUILayout.Space(4);
                shrubLibFoldout = Section(shrubLibFoldout, "Shrubs & Bushes", "View_LOD_High", UCInspectorUI.HeaderTeal);
                if (!shrubLibFoldout) return;
            }

            EditorGUI.indentLevel++;

            InfoRow("Woody at the base, soft to walk through. Separate from trees and from grass.");

            List<ShrubPrototypeDef> list = uc.scatterLibrary.shrubs;
            if (!selected.HasValue) ListCount("Shrub Count", "Shrub prototypes a Shrub Scatter node can choose between.",
                      list, 32);

            for (int i = selected.GetValueOrDefault(); i < list.Count && (!selected.HasValue || selected == i); i++)
            {
                ShrubPrototypeDef s = list[i];
                if (s == null) { list[i] = s = new ShrubPrototypeDef(); }

                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField(EntryTitle("Shrub", i, s.prefab != null ? s.prefab.name : null),
                                           EditorStyles.miniBoldLabel);

                ObjectSlot("Prefab", ref s.prefab,
                           "The bush prefab. Use a material on UniverseCreator/WindDetail to get "
                         + "the shrub motion model and the walk-through squeeze.");
                DrawMeshSource(s, ref s.prefab);
                FloatSlider("Weight", "shrub" + i + ".weight", ref s.weight, 0f, 8f, "F2",
                            "Relative chance of this prototype being picked.");

                EditorGUILayout.LabelField("Wind", EditorStyles.miniLabel);
                FloatSlider("Wind Response", "shrub" + i + ".wind", ref s.windResponse, 0f, 2f, "F2",
                            "Trim on top of the global shrub response. The motion is already "
                          + "shrub-shaped — the lower quarter holds still and it takes more wind "
                          + "than grass before it gives.");
                FloatSlider("Leaf Flutter", "shrub" + i + ".flutter", ref s.flutter, 0f, 2f, "F2",
                            "Fast leaf-scale shiver on top of the bend. Low for a dense woody "
                          + "bush, high for a light fern.");
                FloatSlider("Mesh Height (m)", "shrub" + i + ".mh", ref s.meshHeight, 0.05f, 10f, "F2",
                            "Height of the authored mesh. The shader needs it to tell a root "
                          + "vertex from a crown vertex — wrong values make the whole bush slide "
                          + "sideways instead of bending.");

                EditorGUILayout.LabelField("Walk-through", EditorStyles.miniLabel);
                EnumRow("Collider Policy", ref s.eco.colliderPolicy,
                        "What this shrub carries. Auto reads it from the life form and gives a "
                      + "shrub a trigger: the player passes through and the plant squeezes aside "
                      + "instead of being stopped dead by a bush. None makes it pure scenery.");

                if (s.eco.ResolveColliderPolicy() != Ecology.ColliderPolicy.None)
                {
                    FloatSlider("Trigger Radius", "shrub" + i + ".cr", ref s.colliderRadius,
                                0.05f, 5f, "F2", "Roughly the visual footprint, in metres.");
                    FloatSlider("Trigger Height", "shrub" + i + ".ch", ref s.colliderHeight,
                                0.05f, 6f, "F2", "Height of the trigger, in metres.");
                    LayerRow("Collider Layer", ref s.colliderLayer,
                             "Layer for the trigger so gameplay can filter for vegetation. "
                           + "Default keeps the prefab's own layer.");
                }
                else
                {
                    InfoRow("No collider — this shrub still bends in wind but ignores walkers.");
                }

                FloatSlider("Squeeze", "shrub" + i + ".sq", ref s.squeeze, 0f, 2f, "F2",
                            "How far it bends aside when something walks through. 0 ignores "
                          + "the walker entirely.");

                EditorGUILayout.LabelField("Placement", EditorStyles.miniLabel);
                FloatSlider("Embed Depth", "shrub" + i + ".embed", ref s.embedDepth, 0f, 1f, "F2",
                            "Sinks it into the soil so it does not balance on the surface.");
                FloatSlider("Normal Align", "shrub" + i + ".align", ref s.normalAlignment, 0f, 1f, "F2",
                            "Tilts it toward the ground normal. 0 stands every bush upright.");
                DrawPrototypeVariation(ref s.variation); // UC-T06-08: stable per-prototype variation shares saved/Undo-backed authoring.
                FloatSlider("Max Slope", "shrub" + i + ".slope", ref s.maxSlope, 0f, 90f, "F0",
                            "Rejected on ground steeper than this.");
                AltitudeBand("shrub" + i, ref s.minAltitude, ref s.maxAltitude);
                EnumRow("Instancing", ref s.eco.instancingPolicy,
                        "Past the collider budget, draw through GPU instancing instead. Instanced "
                      + "shrubs keep their wind and lose their trigger — the right trade for "
                      + "distant fill you will never walk into. Never holds every instance as a "
                      + "GameObject.");

                if (s.prefab == null)
                    InfoRow("No prefab — this slot is skipped when the world builds.");

                DrawPrototypeSpecies(uc, selected, UCScatterKind.Shrub, i, s.eco, s.prefab);

                if (RemoveButton()) { list.RemoveAt(i); valueChanged = true; break; }
            }

            if (list.Count == 0)
                InfoRow("No shrub prototypes. Shrub Scatter nodes will place nothing.");

            EditorGUI.indentLevel--;
        }

        private void DrawGrassLibrary(UniverseCreatorObject uc, int? selected)
        {
            if (!selected.HasValue)
            {
                EditorGUILayout.Space(4);
                grassLibFoldout = Section(grassLibFoldout, "Grass & Detail", "View_LOD_High", UCInspectorUI.HeaderAmber);
                if (!grassLibFoldout) return;
            }

            EditorGUI.indentLevel++;

            InfoRow("No colliders and no rigidbodies. Parting is done in the shader, so it is free.");

            List<DetailPrototypeDef> list = uc.scatterLibrary.details;
            if (!selected.HasValue) ListCount("Detail Count", "Grass and detail prototypes. Terrain detail layers index "
                    + "these in order, so element 0 is detail layer 0.", list, 32);

            for (int i = selected.GetValueOrDefault(); i < list.Count && (!selected.HasValue || selected == i); i++)
            {
                DetailPrototypeDef d = list[i];
                if (d == null) { list[i] = d = new DetailPrototypeDef(); }

                var source = d.RenderSource;
                string name = source != null ? source.name : null;

                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField(EntryTitle("Detail", i, name), EditorStyles.miniBoldLabel);

                ObjectSlot("Mesh Prototype", ref d.prefabMesh,
                           "Detail mesh. Takes precedence over the billboard texture.");
                DrawMeshSource(d, ref d.prefabMesh, nativeDetail: true);
                ObjectSlot("Billboard", ref d.billboardTexture,
                           "Used when no mesh is set. Cheapest grass there is.");

                FloatSlider("Density /m²", "det" + i + ".den", ref d.densityPerSquareMetre,
                            0f, 64f, "F1", "Instances per square metre at full mask weight.");
                Vector2Row("Width (m)", ref d.width, "Positive finite native detail width range, in metres."); // UC-T06-16: native detail sizing is distinct from woody allometry.
                Vector2Row("Height (m)", ref d.height, "Positive finite native detail height range, in metres.");

                ColorRow("Healthy Colour", ref d.healthyColour, "Tint where the mask is strong.");
                ColorRow("Dry Colour", ref d.dryColour, "Tint where the mask is weak.");
                FloatSlider("Noise Spread", "det" + i + ".noise", ref d.noiseSpread, 0f, 1f, "F2",
                            "Colour variation spread. Higher gives a patchier field.");

                EditorGUILayout.LabelField("Motion", EditorStyles.miniLabel);

                // The class is the whole point of this row. Grass lies over from the
                // root; Shrub holds its base. A fern authored as a detail mesh wants
                // the shrub model even though it is placed as grass, which is exactly
                // why this is a per-prototype choice rather than a per-section one.
                EnumRow("Motion Model", ref d.vegetationClass,
                        "Grass lies over in a breeze and flutters fast. Shrub holds its base and "
                      + "needs more wind before it gives. Only read when the prototype's material "
                      + "uses UniverseCreator/WindDetail.");
                FloatSlider("Wind Response", "det" + i + ".wind", ref d.windResponse, 0f, 2f, "F2",
                            "Trim on top of the global response for the chosen model.");
                FloatSlider("Squeeze", "det" + i + ".sq", ref d.squeeze, 0f, 2f, "F2",
                            "How far it parts as something walks through. Visual only — grass "
                          + "carries no collider, which is why it costs nothing.");

                EditorGUILayout.LabelField("Placement", EditorStyles.miniLabel);
                Toggle("Align To Ground", ref d.alignToGround,
                       "Uses the native detail alignment strength below; zero stays upright and one follows the final surface normal.");
                if (d.alignToGround) FloatSlider("Ground Align Strength", "det" + i + ".groundAlign", ref d.groundAlignStrength, 0f, 1f, "F2",
                    "Fraction of final native terrain normal alignment. A partial lean keeps blades standing on slopes."); // UC-T06-16: expose the existing saved/native consumer.
                Toggle("GPU Instancing", ref d.useInstancing,
                       "Off falls back to per-patch batching.");
                FloatSlider("Max Slope", "det" + i + ".slope", ref d.maxSlope, 0f, 90f, "F0",
                            "Rejected on ground steeper than this.");
                AltitudeBand("det" + i, ref d.minAltitude, ref d.maxAltitude);

                if (d.RenderSource == null)
                    InfoRow("No mesh and no billboard — this slot is skipped when the world builds.");

                DrawPrototypeSpecies(uc, selected, UCScatterKind.Detail, i, d.eco, d.RenderSource);

                if (RemoveButton()) { list.RemoveAt(i); valueChanged = true; break; }
            }

            if (list.Count == 0)
                InfoRow("No detail prototypes. Grass Scatter nodes will place nothing.");

            EditorGUI.indentLevel--;
        }

        private void DrawObjectLibrary(UniverseCreatorObject uc, int? selected)
        {
            if (!selected.HasValue)
            {
                EditorGUILayout.Space(4);
                objectLibFoldout = Section(objectLibFoldout, "Rocks & Props", "View_LOD_High", UCInspectorUI.HeaderGrey);
                if (!objectLibFoldout) return;
            }

            EditorGUI.indentLevel++;

            InfoRow("Solid colliders, no wind. A prop here is something you bump into.");

            List<ObjectPrototypeDef> list = uc.scatterLibrary.objects;
            if (!selected.HasValue) ListCount("Object Count", "Prop prototypes an Object Scatter node can choose between.",
                      list, 32);

            for (int i = selected.GetValueOrDefault(); i < list.Count && (!selected.HasValue || selected == i); i++)
            {
                ObjectPrototypeDef o = list[i];
                if (o == null) { list[i] = o = new ObjectPrototypeDef(); }

                EditorGUILayout.Space(2);
                EditorGUILayout.LabelField(EntryTitle("Object", i, o.prefab != null ? o.prefab.name : null),
                                           EditorStyles.miniBoldLabel);

                ObjectSlot("Prefab", ref o.prefab, "The prop prefab, colliders and all.");
                FloatSlider("Weight", "obj" + i + ".weight", ref o.weight, 0f, 8f, "F2",
                            "Relative chance of this prototype being picked.");
                FloatSlider("Embed Depth (m)", "obj" + i + ".embed", ref o.embedDepth, 0f, 1f, "F2",
                            "Local metres of ground embedding before instance scale; geological clustering and substrate rules remain on the consuming Rock/Debris graph node."); // UC-T06-16: deposit controls use their existing graph/process owner.
                FloatSlider("Normal Align", "obj" + i + ".align", ref o.normalAlignment, 0f, 1f, "F2",
                            "Tilts it toward the ground normal. 1 lies a rock flat on a hillside.");
                DrawPrototypeVariation(ref o.variation); // UC-T06-08: generic/deposit owners retain category-appropriate controls.
                EnumRow("Instancing", ref o.eco.instancingPolicy,
                        "Draw instanced instead of spawning a GameObject: no collider and no "
                      + "transform, far cheaper past a few thousand. Always batches from the "
                      + "first instance, WhenDense waits for the library threshold.");
                EnumRow("Collider Policy", ref o.eco.colliderPolicy,
                        "What the spawn carries. Auto reads it from the life form, so stone "
                      + "resolves to a solid collider and only the library's instancing "
                      + "threshold gives it up.");
                Toggle("Mark Static", ref o.markStatic,
                       "Batches the spawn into the scene's static geometry. Only meaningful for "
                     + "GameObject spawns.");

                if (o.prefab == null)
                    InfoRow("No prefab — this slot is skipped when the world builds.");

                DrawPrototypeSpecies(uc, selected, UCScatterKind.Object, i, o.eco, o.prefab);

                if (RemoveButton()) { list.RemoveAt(i); valueChanged = true; break; }
            }

            if (list.Count == 0)
                InfoRow("No object prototypes. Object Scatter nodes will place nothing.");

            EditorGUI.indentLevel--;
        }

        private static void DrawPrototypeSpecies(UniverseCreatorObject world, int? selected, UCScatterKind kind,
                                                 int slot, Ecology.EcoEnvelope ecology, UnityEngine.Object source)
        {
            // Task 39.4a: keep species authoring on the browser's selected slot.
            if (selected.HasValue)
                UCEcoEnvelopeDrawer.Draw(world, ecology, source, kind, slot, UCVegetationSystemManager.ForWorld(world.transform));
            else if (GUILayout.Button("Edit Species in Plant Browser", EditorStyles.miniButton))
                VegetationPlantBrowser.Open(world, kind, slot);
        }

        // Per-chunk ceilings. Separate section because they are platform budgets,
        // not authoring choices - the numbers you change when you target a phone,
        // not the ones you change when you design a forest.
        private void DrawScatterBudgets(UniverseCreatorObject uc)
        {
            budgetFoldout = Section(budgetFoldout, "Scatter Budgets", "View_LOD_High",
                                    UCInspectorUI.HeaderGrey);
            if (!budgetFoldout) return;

            EditorGUI.indentLevel++;

            ScatterPrototypeLibrary lib = uc.scatterLibrary;

            FloatSlider("Global Grass Density", "lib.density",
                        ref lib.globalDetailDensityScale, 0f, 4f, "F2",
                        "Scales every detail density at once. The one dial to turn for a "
                      + "platform budget.");
            IntSlider("Max Objects / Chunk", "lib.maxObjects", ref lib.maxObjectsPerChunk,
                      0, 20000, "Hard ceiling on prop spawns per chunk. The mobile budget is 2000.");
            IntSlider("Max Shrubs / Chunk", "lib.maxShrubs", ref lib.maxShrubsPerChunk,
                      0, 8000, "Ceiling on shrub spawns per chunk. Separate from the object "
                             + "budget because a shrub carries a trigger collider and a rock "
                             + "does not, so they cost different amounts.");
            IntSlider("Shrub Collider Budget", "lib.shrubColliders", ref lib.shrubColliderBudget,
                      0, 4000, "Past this many shrubs in a chunk, the rest are GPU-instanced and "
                             + "lose their triggers. Keeps a dense thicket from filling the "
                             + "physics scene with triggers nobody will ever touch.");
            IntSlider("Instancing Threshold", "lib.instThreshold", ref lib.gpuInstancingThreshold,
                      0, 20000, "Past this per-chunk count, prop spawns switch to GPU instancing "
                              + "whatever the per-prototype flag says. Protects the hierarchy.");

            EditorGUI.indentLevel--;
        }

        // ------------------------------------------------------------------
        //  Shared helpers for the four library sections
        // ------------------------------------------------------------------

        // Count box plus Add button, following the Terrain Layers resize pattern.
        // Returns true when the list changed this frame.
        private bool ListCount<T>(string label, string tooltip, List<T> list, int max) where T : new()
        {
            bool changed = false;

            EditorGUILayout.BeginHorizontal();

            EditorGUI.BeginChangeCheck();
            int next = EditorGUILayout.DelayedIntField(new GUIContent(label, tooltip), list.Count);
            if (EditorGUI.EndChangeCheck())
            {
                next = Mathf.Clamp(next, 0, max);
                Undo.RecordObject(ucTarget, "Change " + label);
                while (list.Count > next) list.RemoveAt(list.Count - 1);
                while (list.Count < next) list.Add(new T());
                valueChanged = true;
                changed = true;
            }

            if (GUILayout.Button("Add", EditorStyles.miniButton, GUILayout.Width(46))
                && list.Count < max)
            {
                Undo.RecordObject(ucTarget, "Add " + label);
                list.Add(new T());
                valueChanged = true;
                changed = true;
            }

            EditorGUILayout.EndHorizontal();
            return changed;
        }

        private bool RemoveButton()
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            bool clicked = GUILayout.Button("Remove", EditorStyles.miniButton, GUILayout.Width(64));
            EditorGUILayout.EndHorizontal();
            if (clicked) Undo.RecordObject(ucTarget, "Remove Prototype");
            return clicked;
        }

        private string EntryTitle(string kind, int index, string assetName)
        {
            return string.IsNullOrEmpty(assetName)
                 ? kind + " " + index + "  (empty)"
                 : kind + " " + index + "  —  " + assetName;
        }

        // Min and max on one row, with min pushed below max rather than clamped
        // to it, so dragging min past max widens the band from the other end
        // instead of silently refusing to move.
        private void AltitudeBand(string fieldPrefix, ref float min, ref float max)
        {
            FloatSlider("Min Altitude", fieldPrefix + ".minAlt", ref min, 0f, 1f, "F2",
                        "Rejected below this fraction of world height.");
            FloatSlider("Max Altitude", fieldPrefix + ".maxAlt", ref max, 0f, 1f, "F2",
                        "Rejected above this fraction of world height.");
            if (min > max) max = min;
        }

        private void LayerRow(string label, ref int value, string tooltip)
        {
            EditorGUI.BeginChangeCheck();
            // -1 means "keep the prefab's layer", which LayerField cannot express,
            // so it is shown as layer 0 with the tooltip carrying the meaning.
            int shown = value < 0 ? 0 : value;
            int next = EditorGUILayout.LayerField(new GUIContent(label, tooltip), shown);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = next;
                valueChanged = true;
            }
        }

        // =====================================================================
        //  PERFORMANCE
        // =====================================================================

        private void DrawPerformanceSettings(UniverseCreatorObject uc)
        {
            performanceFoldout = Section(performanceFoldout, "Performance", "View_LOD_High",
                                         UCInspectorUI.HeaderAmber);
            if (!performanceFoldout) return;

            EditorGUI.indentLevel++;

            Toggle("GPU Instancing", ref uc.enableGPUInstancing,
                   "Batch scattered vegetation and props through GPU instancing.");
            FloatSlider("Draw Distance (m)", "uc.drawDistance", ref uc.drawDistance, 50f, 5000f, "F0",
                        "Chunks beyond this are not rendered.");
            FloatSlider("LOD Bias", "uc.lodBias", ref uc.lodBias, 0.5f, 2f, "F2",
                        "Below 1 drops to low-poly sooner (mobile); above 1 holds detail longer.");
            IntSlider("Max Concurrent Chunks", "uc.maxConcurrentChunks", ref uc.maxConcurrentChunks, 1, 16,
                      "Worker threads allowed to generate at once. Keep below your core count.");

            EditorGUI.BeginChangeCheck();
            PreviewQuality pq = (PreviewQuality)EditorGUILayout.EnumPopup(
                new GUIContent("Preview Quality", "Resolution used for interactive regeneration."),
                uc.previewQuality);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(uc, "Change Preview Quality");
                uc.previewQuality = pq;
                valueChanged = true;
            }

            InfoRow(string.Format("Effective resolution: {0} x {0}", uc.GetChunkResolution()));

            // UC-T08-15: expose serialized scheduler limits through their existing owner.
            serializedObject.Update();
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("chunkCommitBudgetMs"),
                new GUIContent("Chunk Commit Budget (ms)", "Main-thread commit budget, 0.1 to 16 ms; a single native Unity upload can exceed this soft budget."));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("productMemoryBudgetMiB"),
                new GUIContent("Generated Payload Budget (MiB)", "Minimum 16 MiB. Applied live. Excludes imported content and driver overhead."));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("productMemoryAuto"),
                new GUIContent("Auto-fit Budget", "Raise the budget to the recommended minimum for this grid/resolution (never above half of system RAM)."));
            if (EditorGUI.EndChangeCheck())
            {
                var budget = serializedObject.FindProperty("chunkCommitBudgetMs");
                budget.floatValue = float.IsNaN(budget.floatValue) || float.IsInfinity(budget.floatValue) ? 4f : Mathf.Clamp(budget.floatValue, 0.1f, 16f);
                var memory = serializedObject.FindProperty("productMemoryBudgetMiB");
                memory.intValue = Mathf.Max(16, memory.intValue);
                serializedObject.ApplyModifiedProperties();
                uc.RefreshProductMemoryLimit(); // Task 38: resize the live owner without requesting terrain generation.
            }
            InfoRow("Effective payload budget: " + (uc.ProductMemory.LimitBytes / (1024 * 1024)) + " MiB");

            EditorGUI.BeginChangeCheck();
            if (!Application.isPlaying && uc.graph != null && uc.chunkCountPerSide > UniverseCreatorObject.WholeWorldClampGridSide)
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("fullDetailLargeWorld"),
                    new GUIContent("Full-Detail Disk-Backed Rebuild", "Save every cell at the selected height resolution. Keep native terrain around the Chunk Manager focus in the Editor."));
            }
            EditorGUILayout.HelpBox("Planning estimate for this world: " + uc.RecommendedProductMemoryMiB() + " MiB (native terrain plus working headroom).", MessageType.None);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("progressiveChunkReveal"),
                new GUIContent("Progressive Chunk Reveal", "Show each accepted ground chunk during an editor rebuild. Water and dependent content still wait for settlement."));
            if (EditorGUI.EndChangeCheck())
            {
                serializedObject.ApplyModifiedProperties();
                valueChanged = true;
            }

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  GENERATION BEHAVIOUR
        // =====================================================================

        private void DrawGenerationSettings(UniverseCreatorObject uc)
        {
            generationFoldout = Section(generationFoldout, "Generation", "Action_Generate",
                                        UCInspectorUI.HeaderBlue);
            if (!generationFoldout) return;

            EditorGUI.indentLevel++;

            Toggle("Auto Regenerate", ref uc.autoRegenerate,
                   "Regenerate whenever a setting is committed. Off means only the button generates.");
            Toggle("Wireframe Preview", ref uc.showWireframePreview,
                   "Show a low-poly stand-in while the real chunk is still generating.");
            Toggle("Capture Manual Edits On Regenerate", ref uc.captureManualEditsOnRegenerate,
                   "Keep hand-sculpted heights on rebuild. Leave off when external tools edit terrain; explicitly Capture Manual Edits on Chunk Manager instead.");
            EditorGUILayout.LabelField("External Terrain Edits", EditorStyles.boldLabel);
            // UC-T08-15: expose active corridor limits, committing once with Unity's serialized Undo.
            serializedObject.Update();
            EditorGUI.BeginChangeCheck();
            var flatten = serializedObject.FindProperty("maxPluginFlattenHalfWidthM");
            var blend = serializedObject.FindProperty("maxPluginBlendBeyondFlattenM");
            flatten.floatValue = EditorGUILayout.DelayedFloatField(
                new GUIContent("Max Plugin Flatten Half Width (m)", "Maximum flattened distance on each side of an external corridor; wider requests are narrowed and reported."), flatten.floatValue);
            blend.floatValue = EditorGUILayout.DelayedFloatField(
                new GUIContent("Max Plugin Blend Beyond Flatten (m)", "Maximum blend distance beyond the external flattened edge."), blend.floatValue);
            if (EditorGUI.EndChangeCheck())
            {
                flatten.floatValue = float.IsNaN(flatten.floatValue) || float.IsInfinity(flatten.floatValue) ? TerrainShapeGuard.DefaultMaxFlattenHalfWidthM : Mathf.Max(0.5f, flatten.floatValue);
                blend.floatValue = float.IsNaN(blend.floatValue) || float.IsInfinity(blend.floatValue) ? TerrainShapeGuard.DefaultMaxBlendBeyondFlattenM : Mathf.Max(0f, blend.floatValue);
                serializedObject.ApplyModifiedProperties();
                valueChanged = true;
            }

            if (!uc.autoRegenerate)
            {
                EditorGUILayout.HelpBox("Auto Regenerate is off. Changes apply on the next manual Regenerate.",
                                        MessageType.None);
            }

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  ESTIMATES
        // =====================================================================

        private void DrawStats(UniverseCreatorObject uc)
        {
            statsFoldout = Section(statsFoldout, "Estimates", "Status_Info",
                                   UCInspectorUI.HeaderGrey);
            if (!statsFoldout) return;

            EditorGUI.indentLevel++;

            ReadOnlyRow("Heightmap samples", uc.GetEstimatedSampleCount().ToString("N0"));
            ReadOnlyRow("Heightmap memory", uc.GetEstimatedMemoryMB().ToString("F1") + " MB");
            ReadOnlyRow("Total chunks", (uc.chunkCountPerSide * uc.chunkCountPerSide +
                                         uc.GetBufferChunkCount()).ToString());
            ReadOnlyRow("Metres per sample", uc.GetMetersPerPixel().ToString("F3"));

            EditorGUI.indentLevel--;
        }

        // =====================================================================
        //  ACTION BAR
        // =====================================================================

        private void DrawActionBar(UniverseCreatorObject uc)
        {
            EditorGUILayout.BeginHorizontal();
            bool generating = uc.IsGenerating || (uc.Chunks?.IsGenerating ?? false);

            // C-12. Tint follows consequence: green builds, amber interrupts, red
            // discards. Width and height stay as they were so the bar does not reflow.
            using (new EditorGUI.DisabledScope(generating))
            {
                if (UCInspectorUI.TintedButton(IconLabel("Action_Generate", "Regenerate",
                                                         "Rebuild the terrain from the graph"),
                                               UCInspectorUI.ButtonGreen, 28f))
                {
                    Regenerate(uc, "Manual regeneration");
                }
            }

            using (new EditorGUI.DisabledScope(!generating))
            {
                Color previousCancel = GUI.backgroundColor;
                GUI.backgroundColor = UCInspectorUI.ButtonAmber;
                bool cancel = GUILayout.Button(
                    IconLabel("Action_Stop", "Cancel", "Stop the running generation"),
                    GUILayout.Width(90), GUILayout.Height(28));
                GUI.backgroundColor = previousCancel;

                if (cancel) uc.CancelGeneration();
            }

            Color previousReset = GUI.backgroundColor;
            GUI.backgroundColor = UCInspectorUI.ButtonRed;
            bool reset = GUILayout.Button(
                UCIcons.Content("Action_Reset", "Reset every setting to its default", "Reset"),
                GUILayout.Width(40), GUILayout.Height(28));
            GUI.backgroundColor = previousReset;

            if (reset)
            {
                if (EditorUtility.DisplayDialog("Reset Settings",
                        "Reset all world settings to their defaults? The graph reference is kept.",
                        "Reset", "Cancel"))
                {
                    ResetSettings(uc);
                }
            }

            EditorGUILayout.EndHorizontal();
        }

        private void ResetSettings(UniverseCreatorObject uc)
        {
            Undo.RecordObject(uc, "Reset Universe Creator Settings");

            uc.seed = 12345;
            uc.worldSizeKm = 4f;
            uc.maxHeightMeters = 600f;
            uc.resolution = 257;
            uc.worldOriginOffset = Vector2.zero;
            uc.chunkSizeMeters = 1000f;      // 1 km tiles; count derives from world size
            uc.residentWindowPerSide = 5;    // 'the 25' resident streaming window
            uc.streamingEnabled = true;      // hybrid: engages only on worlds bigger than the window
            uc.highLODRingSize = 3;
            uc.bufferRingWidth = 1;
            uc.recenterThreshold = 0.5f;
            uc.acuityPixels = 1f;
            uc.pixelErrorFloor = 1f;
            uc.densityHysteresis = 0.75f;
            // basemapDistance is derived from acuityPixels by ValidateSettings below.
            uc.castShadows = true;
            uc.drawInstanced = true;
            uc.generateCollider = true;
            uc.enableGPUInstancing = true;
            uc.drawDistance = 1500f;
            uc.lodBias = 1f;
            uc.maxConcurrentChunks = 4;
            uc.previewQuality = PreviewQuality.Full;
            uc.autoRegenerate = true;
            uc.showWireframePreview = true;

            // Native Terrain settings. Reset leaves terrainLayers and the physics
            // material alone: those are asset references the user wired up by hand,
            // and clearing them on a settings reset would look like data loss.
            uc.drawTreesAndFoliage = true;
            // detailObjectDistance, treeDistance and treeBillboardDistance are derived from
            // acuityPixels by ValidateSettings below, not authored here.
            uc.detailObjectDensity = 1f;
            uc.treeCrossFadeLength = 5f;
            uc.treeMaximumFullLODCount = 50;
            uc.wavingGrassStrength = 0.5f;
            uc.wavingGrassAmount = 0.5f;
            uc.wavingGrassSpeed = 0.5f;
            uc.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;

            uc.ValidateSettings();
            EditorUtility.SetDirty(uc);
            Regenerate(uc, "Reset Settings");
        }

        // Every regeneration path routes through here so the background progress
        // item can never be skipped.
        //
        // Prefers the chunked path: RebuildChunks generates every cell of the virtual
        // grid into its pooled TerrainData, which is what actually puts terrain in the
        // scene. It falls back to the single-tile RegenerateAsync internally when the
        // hierarchy has no ChunkManager, so a bare root still previews.
        private static bool Regenerate(UniverseCreatorObject uc, string label, TerrainGrowthPlan? growth = null)
        {
            if (!(growth.HasValue ? uc.RebuildChunks(null, growth) : uc.RebuildChunks())) return false;
            Debug.Log("[Universe Creator] Starting Generation: " + label);

            // CurrentTask is only set by the single-tile fallback. The chunked path
            // runs many tasks and reports through its own pump, so there is nothing
            // to hand the progress bar in that case.
            if (uc.CurrentTask != null)
                AsyncProgressUI.Track(uc, uc.CurrentTask, label);
            return true;
        }

        // The vegetation path (T-VEGLAW). A library edit re-dresses the terrain that
        // already exists instead of regenerating it: RescatterVegetation runs a
        // read-only scatter pass over the live surface and only falls back to a full
        // build when nothing has been baked yet. Same progress contract as Regenerate -
        // the chunked re-scatter reports through the pump, so CurrentTask is null and
        // there is nothing to hand the bar; the single-tile fallback still sets it.
        private void Rescatter(UniverseCreatorObject uc, string label)
        {
            Debug.Log("[Universe Creator] " + label);
            if (!uc.RescatterVegetation()) return;

            if (uc.CurrentTask != null)
                AsyncProgressUI.Track(uc, uc.CurrentTask, label);
        }


        // Foldout header with an icon beside the arrow. A plain Foldout inside a box
        // rather than BeginFoldoutHeaderGroup, which has no room for the icon.
        //
        // C-12. The accent strip is drawn by the shared chrome so this inspector and
        // the chunk manager's cannot drift apart on section colour. Accent is
        // optional: a section that does not pass one keeps the plain box it had.
        private bool Section(bool state, string title, string iconName)
        {
            return Section(state, title, iconName, UCInspectorUI.HeaderGrey);
        }

        private bool Section(bool state, string title, string iconName, Color accent)
        {
            Rect row = EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            UCInspectorUI.AccentStrip(row, accent);

            GUILayout.Space(4);

            Texture2D icon = UCIcons.Get(iconName);
            if (icon != null) GUILayout.Label(icon, GUILayout.Width(16), GUILayout.Height(16));

            bool next = EditorGUILayout.Foldout(state, title, true, EditorStyles.foldoutHeader);

            EditorGUILayout.EndHorizontal();
            return next;
        }

        private GUIContent IconLabel(string iconName, string text, string tooltip)
        {
            Texture2D icon = UCIcons.Get(iconName);
            return icon != null ? new GUIContent(" " + text, icon, tooltip)
                                : new GUIContent(text, tooltip);
        }

        private void InfoRow(string message)
        {
            EditorGUILayout.LabelField(" ", message, EditorStyles.miniLabel);
        }

        private void ReadOnlyRow(string label, string value)
        {
            EditorGUILayout.LabelField(label, value, EditorStyles.miniLabel);
        }

        private void Toggle(string label, ref bool value, string tooltip)
        {
            EditorGUI.BeginChangeCheck();
            bool next = EditorGUILayout.Toggle(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = next;
                valueChanged = true;
            }
        }

        // Vector2Field draws its own sub-fields and gives no focus-out hook, so the
        // commit is deferred to whatever the user does next rather than firing a
        // regeneration per digit.
        private void Vector2Row(string label, ref Vector2 value, string tooltip)
        {
            EditorGUI.BeginChangeCheck();
            Vector2 next = EditorGUILayout.Vector2Field(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = next;
                EditorUtility.SetDirty(ucTarget);
            }
        }

        // Enum, colour and object slots are one discrete decision each, so there is
        // no half-typed state to defer - they commit immediately.
        private void EnumRow<T>(string label, ref T value, string tooltip) where T : System.Enum
        {
            EditorGUI.BeginChangeCheck();
            System.Enum next = EditorGUILayout.EnumPopup(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = (T)next;
                valueChanged = true;
            }
        }

        private void ColorRow(string label, ref Color value, string tooltip)
        {
            EditorGUI.BeginChangeCheck();
            Color next = EditorGUILayout.ColorField(new GUIContent(label, tooltip), value);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = next;
                valueChanged = true;
            }
        }

        private void DrawMeshSource(object entry, ref GameObject prefab, bool nativeDetail = false)
        {
            bool open = ReferenceEquals(meshSourceEntry, entry);
            bool nextOpen = EditorGUILayout.Foldout(open, "Create from Mesh", true);
            if (nextOpen != open)
            {
                meshSourceEntry = nextOpen ? entry : null;
                sourceMesh = null;
                sourceMaterials = System.Array.Empty<Material>();
                meshSaveProblem = null;
            }
            if (!nextOpen) return;

            using (new EditorGUI.IndentLevelScope())
            {
                var nextMesh = (Mesh)EditorGUILayout.ObjectField("Mesh", sourceMesh, typeof(Mesh), false);
                if (nextMesh != sourceMesh)
                {
                    sourceMesh = nextMesh;
                    sourceMaterials = nextMesh != null ? new Material[nextMesh.subMeshCount] : System.Array.Empty<Material>();
                    meshSaveProblem = null;
                }
                for (int i = 0; i < sourceMaterials.Length; i++)
                    sourceMaterials[i] = (Material)EditorGUILayout.ObjectField($"Material {i + 1}", sourceMaterials[i], typeof(Material), false);

                string problem = VegetationMeshSource.Validate(sourceMesh, sourceMaterials, nativeDetail);
                if (sourceMesh != null && problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);
                if (meshSaveProblem != null) EditorGUILayout.HelpBox(meshSaveProblem, MessageType.Error);
                using (new EditorGUI.DisabledScope(problem != null))
                {
                    if (!GUILayout.Button("Save and Assign Prefab")) return;
                    string path = EditorUtility.SaveFilePanelInProject("Save plant prefab", sourceMesh.name, "prefab",
                        "Save a reusable static plant prefab with these material slots.");
                    if (string.IsNullOrEmpty(path)) return;
                    GameObject saved = VegetationMeshSource.Save(sourceMesh, sourceMaterials, nativeDetail, path, out meshSaveProblem);
                    if (saved == null) return;

                    Undo.RecordObject(ucTarget, "Assign plant prefab");
                    prefab = saved;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(ucTarget);
                    valueChanged = true;
                    meshSourceEntry = null;
                    sourceMesh = null;
                    sourceMaterials = System.Array.Empty<Material>();
                }
            }
        }

        private void ObjectSlot<T>(string label, ref T value, string tooltip) where T : UnityEngine.Object
        {
            EditorGUI.BeginChangeCheck();
            T next = (T)EditorGUILayout.ObjectField(
                new GUIContent(label, tooltip), value, typeof(T), false);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(ucTarget, "Change " + label);
                value = next;
                valueChanged = true;
            }
        }

        // ------------------------------------------------------------------
        //  Focus-out text boxes
        // ------------------------------------------------------------------

        /// <summary>
        /// Int text box. Commits on Enter or focus-out, never while typing.
        /// </summary>
        private void IntBox(string label, string fieldName, ref int value,
                            int min, int max, string tooltip)
        {
            string commit = TextBoxFocusOut(label, fieldName, value.ToString(), tooltip);
            if (commit == null) return;

            long parsed;
            if (!long.TryParse(commit, out parsed)) return;

            // Clamped in long space so min/max of int.MinValue/MaxValue (the seed)
            // cannot overflow the comparison.
            parsed = System.Math.Max(min, System.Math.Min(max, parsed));
            if ((int)parsed == value) return;

            Undo.RecordObject(ucTarget, "Change " + label);
            value = (int)parsed;
            valueChanged = true;
        }

        /// <summary>
        /// Draws a text box holding <paramref name="committedText"/> and returns the
        /// new string only on the frame the user commits (Enter or focus-out).
        /// Returns null on every other frame. This is the whole focus-out contract.
        /// </summary>
        private string TextBoxFocusOut(string label, string fieldName, string committedText, string tooltip)
        {
            string commit = null;
            bool hasFocus = GUI.GetNameOfFocusedControl() == fieldName;

            // Focus-out: focused last frame, not now.
            if (!hasFocus && focusedField == fieldName)
            {
                commit = pendingText;
                focusedField = "";
                pendingText = "";
            }

            // Focus-in: seed the buffer from the committed value.
            if (hasFocus && focusedField != fieldName)
            {
                focusedField = fieldName;
                pendingText = committedText;
            }

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel(new GUIContent(label, tooltip));

            GUI.SetNextControlName(fieldName);

            if (hasFocus)
            {
                // Edits live in pendingText; the real value is untouched until commit.
                pendingText = EditorGUILayout.TextField(pendingText);

                Event e = Event.current;
                if (e.type == EventType.KeyDown &&
                    (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
                {
                    commit = pendingText;
                    focusedField = "";
                    pendingText = "";
                    GUI.FocusControl(null);
                    e.Use();
                }
                else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
                {
                    // Abandon the edit; the committed value stands.
                    focusedField = "";
                    pendingText = "";
                    GUI.FocusControl(null);
                    e.Use();
                }
            }
            else
            {
                EditorGUILayout.TextField(committedText);
            }

            EditorGUILayout.EndHorizontal();
            return commit;
        }

        // ------------------------------------------------------------------
        //  Drag-release sliders
        // ------------------------------------------------------------------

        /// <summary>
        /// Slider plus a focus-out number box. The slider commits when the drag ends
        /// (hotControl back to 0); while dragging, the pending value is shown as a
        /// plain label so it is visibly not applied yet.
        /// </summary>
        private void FloatSlider(string label, string fieldName, ref float value,
                                 float min, float max, string format, string tooltip)
        {
            if (max < min) max = min;

            bool dragging = liveSliderField == fieldName;

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel(new GUIContent(label, tooltip));

            EditorGUI.BeginChangeCheck();
            float next = GUILayout.HorizontalSlider(dragging ? liveSliderValue : value, min, max,
                                                    GUILayout.MinWidth(40));
            if (EditorGUI.EndChangeCheck())
            {
                if (liveSliderField != fieldName) sliderDragged = false;   // grab just began
                liveSliderField = fieldName;
                liveSliderValue = next;
                dragging = true;
            }

            if (dragging)
            {
                GUILayout.Label(liveSliderValue.ToString(format), EditorStyles.miniLabel, GUILayout.Width(58));
                EditorGUILayout.EndHorizontal();

                // A genuine drag emits MouseDrag events; a bare click on the track does not.
                if (Event.current.type == EventType.MouseDrag) sliderDragged = true;

                // hotControl drops to 0 the moment the mouse button is released.
                if (GUIUtility.hotControl == 0)
                {
                    liveSliderField = null;

                    // Commit ONLY if the user actually dragged. A stray click that merely
                    // jumped the track is discarded, so focusing the row cannot flatten the
                    // world (R2-10 / §19); the value is left exactly as it was.
                    if (sliderDragged)
                    {
                        float committed = Mathf.Clamp(liveSliderValue, min, max);
                        if (!Mathf.Approximately(committed, value))
                        {
                            Undo.RecordObject(ucTarget, "Change " + label);
                            value = committed;
                            valueChanged = true;
                        }
                    }
                    sliderDragged = false;
                }
                return;
            }

            string commit = NumberBoxFocusOut(fieldName + "#num", value.ToString(format));
            EditorGUILayout.EndHorizontal();

            if (commit == null) return;

            float parsed;
            if (!float.TryParse(commit, out parsed)) return;

            parsed = Mathf.Clamp(parsed, min, max);
            if (Mathf.Approximately(parsed, value)) return;

            Undo.RecordObject(ucTarget, "Change " + label);
            value = parsed;
            valueChanged = true;
        }

        /// <summary>Integer drag-release slider. Same contract as FloatSlider.</summary>
        private void IntSlider(string label, string fieldName, ref int value,
                               int min, int max, string tooltip)
        {
            if (max < min) max = min;

            bool dragging = liveSliderField == fieldName;

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PrefixLabel(new GUIContent(label, tooltip));

            EditorGUI.BeginChangeCheck();
            float next = GUILayout.HorizontalSlider(dragging ? liveSliderValue : value, min, max,
                                                    GUILayout.MinWidth(40));
            if (EditorGUI.EndChangeCheck())
            {
                if (liveSliderField != fieldName) sliderDragged = false;   // grab just began
                liveSliderField = fieldName;
                liveSliderValue = Mathf.Round(next);   // snap so the label never shows a fraction
                dragging = true;
            }

            if (dragging)
            {
                GUILayout.Label(Mathf.RoundToInt(liveSliderValue).ToString(),
                                EditorStyles.miniLabel, GUILayout.Width(58));
                EditorGUILayout.EndHorizontal();

                // A genuine drag emits MouseDrag events; a bare click on the track does not.
                if (Event.current.type == EventType.MouseDrag) sliderDragged = true;

                if (GUIUtility.hotControl == 0)
                {
                    liveSliderField = null;

                    // Commit ONLY on a real drag - a stray click that jumped the track is
                    // discarded so focusing the row cannot regenerate (R2-10 / §19).
                    if (sliderDragged)
                    {
                        int committed = Mathf.Clamp(Mathf.RoundToInt(liveSliderValue), min, max);
                        if (committed != value)
                        {
                            Undo.RecordObject(ucTarget, "Change " + label);
                            value = committed;
                            valueChanged = true;
                        }
                    }
                    sliderDragged = false;
                }
                return;
            }

            string commit = NumberBoxFocusOut(fieldName + "#num", value.ToString());
            EditorGUILayout.EndHorizontal();

            if (commit == null) return;

            int parsed;
            if (!int.TryParse(commit, out parsed)) return;

            parsed = Mathf.Clamp(parsed, min, max);
            if (parsed == value) return;

            Undo.RecordObject(ucTarget, "Change " + label);
            value = parsed;
            valueChanged = true;
        }

        // The narrow number box that sits at the right of a slider. Same focus-out
        // contract as TextBoxFocusOut but without its own prefix label, because the
        // caller has already drawn one and owns the surrounding horizontal group.
        private string NumberBoxFocusOut(string key, string committedText)
        {
            string commit = null;
            bool hasFocus = GUI.GetNameOfFocusedControl() == key;

            if (!hasFocus && focusedField == key)
            {
                commit = pendingText;
                focusedField = "";
                pendingText = "";
            }
            if (hasFocus && focusedField != key)
            {
                focusedField = key;
                pendingText = committedText;
            }

            GUI.SetNextControlName(key);

            if (hasFocus)
            {
                pendingText = EditorGUILayout.TextField(pendingText, GUILayout.Width(58));

                Event e = Event.current;
                if (e.type == EventType.KeyDown &&
                    (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
                {
                    commit = pendingText;
                    focusedField = "";
                    pendingText = "";
                    GUI.FocusControl(null);
                    e.Use();
                }
                else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
                {
                    focusedField = "";
                    pendingText = "";
                    GUI.FocusControl(null);
                    e.Use();
                }
            }
            else
            {
                EditorGUILayout.TextField(committedText, GUILayout.Width(58));
            }

            return commit;
        }
    }
}
