// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 2: PCG Extended Capability Port
//
//  File:    TextureGraphWindow.cs
//  Purpose: The Texture Graph canvas. Same GraphView, same asset type and same
//           evaluator as the height graph; a filtered node menu and a terminal
//           Apply step are the whole of the difference.
//
//  WHY IT SHARES THE HEIGHT GRAPH'S CANVAS
//  ---------------------------------------
//  A texture node and a height node are both Generators. They serialise through
//  the same Graph asset, cache through the same TileData dictionary and are
//  pulled by the same GraphEvaluator, because that machinery was written against
//  `object` rather than against Matrix. Giving this window its own canvas class
//  would have duplicated every wire-dragging, trash-bin and undo bug in the
//  project, and the two copies would have drifted the first time one was fixed.
//
//  So the differences are three, and they are all small:
//    1. CategoryFilter narrows the add-node search to Texture/Surface/Water.
//    2. The presets come from TextureGraphTemplates, not GraphTemplates.
//    3. There is an Apply step, because a texture graph's result is a Material
//       rather than a heightfield the chunk system was already going to write.
//
//  World bindings apply as accepted ground becomes available. Run / Apply
//  captures further authoring edits in the open canvas.
// -----------------------------------------------------------------------------

using UnityEngine;
using UnityEditor;
using UnityEngine.UIElements;
using UnityEditor.UIElements;
using UniverseCreator.Nodes;
using UniverseCreator.Editor.GraphUI;
using UniverseCreator.Editor.Utilities;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Windows
{
    public class TextureGraphWindow : EditorWindow
    {
        // Serialized so the open graph and the chosen terrain survive a domain
        // reload. Both are assets or scene objects with stable ids, so this works
        // for the same reason NodeGraphWindow's graph field does.
        [SerializeField] private Graph graph;
        [SerializeField] private UnityEngine.Terrain targetTerrain;
        [SerializeField] private UniverseCreatorObject targetWorld; // UC-T05-06: inspector-opened texture work stays on the explicitly bound world.
        [SerializeField] private Graph targetMainGraph;
        [SerializeField] private int bakeResolution = 257;

        private UCGraphView view;
        private VisualElement emptyState;
        private Label statusLabel;
        private Label nameLabel;
        private ObjectField terrainField;
        private ObjectField mainGraphField;
        private UCWorldGraphBindings applyingBinding;
        private UniverseCreatorObject applyingWorld;
        private GenerationRunId applyingRun;
        private long retryBudgetLimit;
        private TextureGraphBake bake; // UC-T07-09: one explicit captured world run, yielding between graph outputs.
        private readonly TextureBakeCache bakeCache = new TextureBakeCache();
        internal bool IsBakeRunning => bake != null && !bake.IsComplete;

        /// <summary>
        /// Bake sizes offered in the toolbar. These are the heightmap-style
        /// (2^n)+1 values, because the bakers march a Matrix whose edge samples
        /// must line up with a terrain's, and 256 would be one sample short.
        /// </summary>
        private static readonly int[] BakeSizes = { 129, 257, 513 };

        // No [MenuItem] here - UniverseCreatorMenus owns every menu path so the
        // ordering stays in one file. A duplicate path would shadow that entry.
        public static void OpenWindow()
        {
            TextureGraphWindow window = GetWindow<TextureGraphWindow>("Universe Creator - Texture Graph");
            window.minSize = new Vector2(400, 300);
            window.Show();
        }

        /// <summary>Loads a graph into the canvas. Safe before the UI is built:
        /// CreateGUI populates from the serialized field.</summary>
        public void SetGraph(Graph g)
        {
            CancelBake(); bakeCache.Dispose(); // UC-T07-09: replacements retire the former graph's bake/cache owner.
            graph = g;
            if (view != null) view.Populate(graph);
            RefreshChrome();
        }

        /// <summary>Selects the owning world for texture application without running a graph or changing terrain.</summary>
        /// <param name="world">Target UC world, or null for explicit standalone terrain authoring.</param>
        /// <remarks>A changed world clears a foreign terrain selection; Apply still validates the actual terrain owner.</remarks>
        public void SetWorld(UniverseCreatorObject world)
        {
            CancelBake(); bakeCache.Dispose(); // UC-T07-09: a world switch cannot publish the former owner's staged material.
            targetWorld = world;
            targetMainGraph = world != null ? world.graph : null;
            mainGraphField?.SetValueWithoutNotify(targetMainGraph);
            if (targetTerrain != null && targetTerrain.GetComponentInParent<UniverseCreatorObject>(true) != world)
            { targetTerrain = null; terrainField?.SetValueWithoutNotify(null); }
        }

        private void CreateGUI()
        {
            view?.Dispose(); rootVisualElement.Clear(); // UC-T05-02: retire a previous UI's resources before replacing it.
            view = new UCGraphView();
            rootVisualElement.Add(BuildToolbar());
            view.Controller.AutomaticGeneration = false; // UC-T05-02: authoring is pending until the explicit Apply button.
            view.style.flexGrow = 1f;
            view.HostWindow = this;   // so the add-node picker opens over this window
            // UC-T07-09: captured Apply yields between graph outputs; native dependencies still require their declared owner thread.
            view.AllowedExecutionDomains = NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu;

            // The one line that makes this a texture graph rather than a second
            // height graph. Everything else in this window is chrome.
            view.EntryFilter = AcceptNode; // UC-T05-05: shared utilities/field combiners are available when supported by the explicit texture domain.

            view.StructureChanged += RefreshChrome;
            rootVisualElement.Add(view);

            emptyState = BuildEmptyState();
            rootVisualElement.Add(emptyState);

            view.Populate(graph);
            RefreshChrome();
        }

        private void OnDisable()
        {
            CancelBake(); bakeCache.Dispose(); // UC-T07-09: no captured bake or retained texture products survive closing the window.
            view?.Dispose(); view = null; // UC-T05-02: no retained provider or editor callbacks after window close.
        }

        // ------------------------------------------------------------------
        //  Toolbar
        // ------------------------------------------------------------------

        private VisualElement BuildToolbar()
        {
            Toolbar bar = new Toolbar();
            bar.Add(view.CreateNavigationToolbar()); // UC-T08-15: shared hand/pointer navigation.

            bar.Add(new ToolbarButton(() => { if (graph != null) view.ShowAddNodeMenu(); })
            { text = "Add Node" });

            bar.Add(new ToolbarButton(() => { if (view != null) view.FrameAll(); })
            { text = "Frame All" });

            bar.Add(new ToolbarButton(() =>
            {
                if (graph == null) return;
                GraphAssetUtility.MarkDirty(graph);
                GraphAssetUtility.SavePending();
            })
            { text = "Save" });

            bar.Add(new ToolbarButton(() =>
            {
                if (graph == null) return;
                string written = GraphSerializer.ExportWithDialog(graph);
                if (!string.IsNullOrEmpty(written))
                    ShowNotification(new GUIContent("Exported " + System.IO.Path.GetFileName(written)));
            })
            { text = "Export" });

            bar.Add(new ToolbarButton(() =>
            {
                Graph imported = GraphSerializer.ImportWithDialog();
                if (imported == null) return;
                SetGraph(imported);
                ShowNotification(new GUIContent("Imported " + imported.name));
            })
            { text = "Import" });

            // ---- apply group -------------------------------------------------

            VisualElement gap = new VisualElement();
            gap.style.width = 12f;
            bar.Add(gap);

            mainGraphField = new ObjectField("Main Node Graph")
            {
                objectType = typeof(Graph),
                allowSceneObjects = false,
                value = targetMainGraph,
                tooltip = "Main Node Graph assigned to the target UC world. Select a terrain to distinguish worlds sharing that graph."
            };
            mainGraphField.style.width = 250f;
            mainGraphField.RegisterValueChangedCallback(evt =>
            {
                CancelBake(); bakeCache.Dispose();
                targetMainGraph = evt.newValue as Graph;
                if (targetWorld != null && targetWorld.graph != targetMainGraph) targetWorld = null;
                if (targetMainGraph != null && targetTerrain != null &&
                    targetTerrain.GetComponentInParent<UniverseCreatorObject>(true)?.graph != targetMainGraph)
                { targetTerrain = null; terrainField.SetValueWithoutNotify(null); }
            });
            bar.Add(mainGraphField);

            terrainField = new ObjectField
            {
                objectType = typeof(UnityEngine.Terrain),
                allowSceneObjects = true,
                value = targetTerrain,
                tooltip = "Optional world terrain or a standalone terrain."
            };
            terrainField.style.width = 180f;
            terrainField.RegisterValueChangedCallback(evt =>
            {
                CancelBake(); bakeCache.Dispose(); // UC-T07-09: changing the target withdraws the former request and cache ownership.
                targetTerrain = evt.newValue as UnityEngine.Terrain;
                if (targetTerrain != null)
                {
                    var terrainWorld = targetTerrain.GetComponentInParent<UniverseCreatorObject>(true);
                    if (targetWorld != terrainWorld) targetWorld = null;
                    targetMainGraph = terrainWorld != null ? terrainWorld.graph : null;
                    mainGraphField.SetValueWithoutNotify(targetMainGraph);
                }
            });
            bar.Add(terrainField);

            // A popup rather than a free int: the bakers are O(pixels x rays x
            // steps), so the difference between 257 and 1025 is a two second wait
            // and a forty second one. Three named steps make that cost visible.
            PopupField<int> bakeField = new PopupField<int>(
                new System.Collections.Generic.List<int>(BakeSizes),
                IndexOfBakeSize(bakeResolution),
                v => "Bake " + v,
                v => v + " x " + v);
            bakeField.tooltip = "Resolution used for baked maps (occlusion, snow traction). " +
                                "Image nodes declare their own dimensions and colour/data channels; Image to Texture uploads them for material use."; // UC-T07-02: distinguish CPU images from material parameters.
            bakeField.style.width = 90f;
            bakeField.RegisterValueChangedCallback(evt => { CancelBake(); bakeResolution = evt.newValue; }); // UC-T07-09: changing size invalidates the pending request.
            bar.Add(bakeField);

            bar.Add(new ToolbarButton(ApplyToTerrain)
            {
                text = "Run / Apply",
                tooltip = "Capture current graph/world inputs, bake incrementally, then apply each loaded terrain cell using its own accepted fields."
            });
            bar.Add(new ToolbarButton(CancelBake) { text = "Cancel Bake" }); // UC-T07-09: cancellation is available while graph/pixel work is staged.

            nameLabel = new Label();
            nameLabel.style.unityTextAlign = TextAnchor.MiddleLeft;
            nameLabel.style.marginLeft = 8f;
            bar.Add(nameLabel);

            VisualElement spacer = new VisualElement();
            spacer.style.flexGrow = 1f;
            bar.Add(spacer);

            statusLabel = new Label();
            statusLabel.style.unityTextAlign = TextAnchor.MiddleRight;
            statusLabel.style.marginRight = 8f;
            bar.Add(statusLabel);

            // A narrow window used to crush this bar: each ToolbarButton shrank
            // below its own label until the names collided and clipped into one
            // another ("Add Node" reading as "dd No", overlapping "Frame All").
            // Stop every control from shrinking below its content, and let the bar
            // wrap onto a second row instead of overlapping when the width runs out.
            // A wide window still lays out as one row, so its look is unchanged.
            foreach (VisualElement child in bar.Children())
                child.style.flexShrink = 0f;
            bar.style.flexWrap = Wrap.Wrap;
            bar.style.height = StyleKeyword.Auto;

            return bar;
        }

        private static int IndexOfBakeSize(int value)
        {
            for (int i = 0; i < BakeSizes.Length; i++)
                if (BakeSizes[i] == value) return i;
            return 1;   // 257
        }

        private void RefreshChrome()
        {
            bool loaded = graph != null;
            if (view != null) view.CategoryFilter = loaded && graph.Domain == UCGraphDomain.LegacyMixed ?
                (System.Func<NodeCategory, bool>)NodeCategoryColors.IsTextureGraph : null; // UC-T05-05: preserve the legacy palette until migration.

            if (emptyState != null)
                emptyState.style.display = loaded ? DisplayStyle.None : DisplayStyle.Flex;

            if (view != null)
                view.style.display = loaded ? DisplayStyle.Flex : DisplayStyle.None;

            if (nameLabel != null)
                nameLabel.text = loaded ? graph.name : "No graph";

            if (statusLabel != null)
            {
                statusLabel.text = loaded
                    ? graph.nodes.Count + " nodes  |  " + graph.connections.Count + " links  |  " +
                        (graph.Domain == UCGraphDomain.LegacyMixed ? "Legacy mixed graph — preserved for migration" :
                         graph.Domain == UCGraphDomain.TextureMaterialShader ? "Textures / Materials / Shaders" : "Incompatible domain — preserved for inspection")
                    : string.Empty;
            }
        }

        // UC-T05-05: metadata controls new authoring; loading another domain remains a non-destructive inspection.
        private bool AcceptNode(NodeCatalogEntry entry) => graph != null && graph.HasSupportedDomainMetadata &&
            (graph.Domain == UCGraphDomain.LegacyMixed ||
             (graph.Domain == UCGraphDomain.TextureMaterialShader && GraphDomainRules.Supports(entry.graphDomains, UCGraphDomain.TextureMaterialShader)));

        // ------------------------------------------------------------------
        //  Apply
        // ------------------------------------------------------------------

        /// <summary>
        /// UC-T07-09: captures one explicit world texture run, yielding between bounded graph outputs before applying its regions.
        /// </summary>
        internal void ApplyToTerrain()
        {
            CancelBake();
            if (graph == null)
            {
                ShowNotification(new GUIContent("No graph loaded."));
                return;
            }

            if (!graph.HasSupportedDomainMetadata ||
                (graph.Domain != UCGraphDomain.LegacyMixed && graph.Domain != UCGraphDomain.TextureMaterialShader))
            {
                ShowNotification(new GUIContent("Select a Texture Graph; this asset is preserved for inspection and migration."));
                return; // UC-T05-05: inspecting a main/companion asset cannot accidentally run its outputs through texture Apply.
            }

            // UC-T01-09: analyze before evaluating any node or allocating/applying generated resources.
            GraphValidationReport report = view != null ? view.RefreshValidation() : GraphValidationReport.Analyze(graph,
                NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
            if (!report.IsValid)
            {
                Debug.LogError("Universe Creator: texture graph is invalid. " + string.Join("\n", graph.Validate()));
                ShowNotification(new GUIContent("Fix the graph errors shown on its nodes before applying."));
                return;
            }

            try
            {
                UniverseCreatorObject world = ResolveWorld();
                if (world == null && targetTerrain == null)
                    throw new System.InvalidOperationException("Select the Main Node Graph or a terrain in the toolbar.");
                if (world != null && targetMainGraph == null)
                {
                    targetMainGraph = world.graph;
                    mainGraphField?.SetValueWithoutNotify(targetMainGraph);
                }
                if (!TextureGraphBake.ReserveExplicit(world, this))
                    throw new System.InvalidOperationException("Another Texture Graph window is applying to this world.");
                applyingWorld = world;
                applyingRun = world != null ? world.GenerationScheduler.CurrentRun : default;
                applyingBinding = world != null ? world.GetComponent<UCWorldGraphBindings>() : null;
                if (applyingBinding != null && applyingBinding.TextureGraph == graph) applyingBinding.TakeTextureRefresh();
            }
            catch (System.Exception ex)
            {
                ShowNotification(new GUIContent(ex.Message));
                return;
            }
            EditorApplication.update += PumpBake;
            StartBake();
        }

        private void StartBake()
        {
            long limit = bakeCache.MemoryFor(applyingWorld).LimitBytes;
            try
            {
                retryBudgetLimit = 0;
                bake = new TextureGraphBake(graph, targetTerrain, applyingWorld, BakeSizes[IndexOfBakeSize(bakeResolution)], bakeCache, targetMainGraph);
                ShowBakeStatus(bake.Status);
            }
            catch (System.Exception ex)
            {
                FinishAttempt(ex.Message, false, limit);
            }
        }

        private void ShowBakeStatus(string message)
        {
            if (statusLabel != null) statusLabel.text = message;
            if (applyingBinding != null) applyingBinding.TextureStatus = message;
        }

        internal void PumpBake()
        {
            if (!TextureGraphBake.OwnsExplicit(applyingWorld, this)) { CancelBake(); return; }
            if (retryBudgetLimit != 0)
            {
                if (applyingWorld == null || applyingWorld.graph != targetMainGraph ||
                    !applyingWorld.GenerationScheduler.CurrentRun.Equals(applyingRun))
                { CancelBake(); return; }
                if (applyingWorld.ProductMemory.LimitBytes > retryBudgetLimit) StartBake();
                return;
            }
            if (bake == null) { CancelBake(); return; }
            bake.Pump(); if (statusLabel != null) statusLabel.text = bake.Status;
            if (!bake.IsComplete) return;
            FinishAttempt(bake.Status, bake.Succeeded, bake.AttemptedLimit);
        }

        private void FinishAttempt(string message, bool succeeded, long limit)
        {
            bake?.Dispose();
            bake = null;
            bool waitForBudget = applyingWorld != null && ProductMemoryBudget.IsCapacityFailure(message);
            if (waitForBudget)
            {
                retryBudgetLimit = limit;
                bakeCache.Dispose();
                message += " Raise Generated Payload Budget to retry this bake.";
            }
            bool waitingForGround = message.StartsWith("Pending:", System.StringComparison.Ordinal);
            // Task 38: a shortcut used before saved ground is ready must leave the bound refresh queued.
            if (waitingForGround && applyingBinding != null && applyingBinding.TextureGraph == graph)
                applyingBinding.QueueTextureRefresh();
            ShowBakeStatus(message);
            if (!waitForBudget) ReleaseRequest();
            if (!succeeded && !waitingForGround)
                Debug.LogWarning("Universe Creator: " + message);
            ShowNotification(new GUIContent(message));
        }

        private void CancelBake()
        {
            if (bake != null) { bake.Cancel(); bake.Dispose(); bake = null; }
            if (applyingBinding != null) applyingBinding.TextureStatus = "Texture bake cancelled.";
            ReleaseRequest();
            if (statusLabel != null) statusLabel.text = "Bake cancelled; Run / Apply publishes current settings.";
        }

        private void ReleaseRequest()
        {
            TextureGraphBake.ReleaseExplicit(applyingWorld, this);
            applyingWorld = null;
            applyingBinding = null;
            retryBudgetLimit = 0;
            EditorApplication.update -= PumpBake;
        }

        private UniverseCreatorObject ResolveWorld()
        {
            if (targetWorld != null) return targetWorld;
            if (targetTerrain != null) return targetTerrain.GetComponentInParent<UniverseCreatorObject>(true);
            if (targetMainGraph == null) return null;
            UniverseCreatorObject found = null;
            foreach (var world in Object.FindObjectsByType<UniverseCreatorObject>(FindObjectsInactive.Exclude))
            {
                if (world.graph != targetMainGraph) continue;
                if (found != null)
                    throw new System.InvalidOperationException("Several worlds use this Main Node Graph. Select terrain from the intended world.");
                found = world;
            }
            if (found == null) throw new System.InvalidOperationException("The selected Main Node Graph is not assigned to an open UC world.");
            return found;
        }

        // UC-T07-09: TextureGraphBake replaces the former single-cell sibling-copy path;
        // spatially baked resources now belong to each accepted region instead of the final copied cell.

        // ------------------------------------------------------------------
        //  No-graph-loaded panel
        // ------------------------------------------------------------------

        private VisualElement BuildEmptyState()
        {
            VisualElement panel = new VisualElement();
            panel.style.position = Position.Absolute;
            panel.style.left = 0f;
            panel.style.right = 0f;
            panel.style.top = 0f;
            panel.style.bottom = 0f;
            panel.style.alignItems = Align.Center;
            panel.style.justifyContent = Justify.Center;
            panel.style.backgroundColor = new Color(0.14f, 0.14f, 0.14f);

            VisualElement box = new VisualElement();
            box.style.width = 360f;
            panel.Add(box);

            Label heading = new Label("No Texture Graph Loaded");
            heading.style.unityFontStyleAndWeight = FontStyle.Bold;
            heading.style.fontSize = 15f;
            heading.style.marginBottom = 6f;
            box.Add(heading);

            Label blurb = new Label(
                "A texture graph describes the terrain material: layers, cliffs, " +
                "snow, wetness and water. Pick one below, or start from a preset.");
            blurb.style.whiteSpace = WhiteSpace.Normal;
            blurb.style.marginBottom = 12f;
            box.Add(blurb);

            ObjectField picker = new ObjectField("Graph")
            { objectType = typeof(Graph), allowSceneObjects = false };
            picker.RegisterValueChangedCallback(evt =>
            {
                Graph picked = evt.newValue as Graph;
                if (picked != null) SetGraph(picked);
            });
            box.Add(picker);

            box.Add(new Button(() => CreateAndLoad(TextureGraphTemplates.Template.Empty))
            { text = "Create Empty Texture Graph" });

            box.Add(new Button(() => CreateAndLoad(TextureGraphTemplates.Template.BasicSurface))
            {
                text = "Create Basic Surface",
                tooltip = "Four albedo layers, splatted, budgeted and written."
            });

            box.Add(new Button(() => CreateAndLoad(TextureGraphTemplates.Template.FullPbrSurface))
            {
                text = "Create Full PBR Surface",
                tooltip = "Basic Surface plus cliff, macro variation, snow, wetness, distance fade and grade."
            });

            // UC-T39.6a: start with accepted spatial coverage wired into the terrain layer stack.
            box.Add(new Button(() => CreateAndLoad(TextureGraphTemplates.Template.AcceptedCoastalSurface))
            {
                text = "Create Accepted Coastal Surface",
                tooltip = "Grass, forest floor, rock and sand. Build the bound world with biome coverage before applying."
            });

            return panel;
        }

        private void CreateAndLoad(TextureGraphTemplates.Template template)
        {
            Graph created = TextureGraphTemplates.CreateAsset(template);
            if (created != null) SetGraph(created);
        }
    }
}
