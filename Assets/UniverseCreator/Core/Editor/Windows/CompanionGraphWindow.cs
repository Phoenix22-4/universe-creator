// UC-T05-03: shared companion chrome, canvas, persistence and explicit world Run/Cancel controls.
using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Scatter;
using UniverseCreator.TerrainSystem;
using UniverseCreator.Editor.GraphUI;
using UniverseCreator.Editor.Utilities;

namespace UniverseCreator.Editor.Windows
{
    /// <summary>Shared editor host for explicitly applied companion domains, using the existing canvas and runtime binding services.</summary>
    public abstract class CompanionGraphWindow : EditorWindow
    {
        [SerializeField] private Graph graph;
        [SerializeField] private UniverseCreatorObject world;
        [SerializeField] private Vector2Int vegetationRegionCell; // UC-T06-03: window-owned region scope survives reload; it is not another placement authority.
        [SerializeField] private Vector2 vegetationPatchMinimum, vegetationPatchSize = new Vector2(100, 100);
        [SerializeField] private bool editVegetationVolume;
        private BoxBoundsHandle vegetationVolumeHandle;
        private VegetationRegionMaskNode shownVegetationRegion;
        private bool refreshVolumeFields;
        private UCGraphView view;
        private Label status;
        private Task<bool> run;
        private double nextStatus;
        private ObjectField graphPicker, worldPicker, mainPicker;
        private Graph appliedGraph;
        private int appliedDirtyCount;
        protected abstract UCGraphDomain Domain { get; }

        /// <summary>Opens an asset without rewriting or pruning its saved nodes; incompatible assets remain visible with diagnostics.</summary>
        /// <param name="asset">Graph asset, or null to clear the canvas.</param>
        public void SetGraph(Graph asset)
        {
            graph = asset; graphPicker?.SetValueWithoutNotify(graph); view?.Populate(graph); RefreshStatus();
            if (editVegetationVolume) SceneView.RepaintAll();
        }

        /// <summary>Selects the owning UC world without applying or changing its graph bindings.</summary>
        /// <param name="owner">Existing world, or null to clear the binding selection.</param>
        public void SetWorld(UniverseCreatorObject owner)
        {
            world = owner; worldPicker?.SetValueWithoutNotify(world);
            if (graph == null && world != null)
            {
                var bindings = world.GetComponent<UCWorldGraphBindings>();
                SetGraph(Domain == UCGraphDomain.Vegetation ? bindings?.VegetationGraph : bindings?.LightingGraph);
            }
            RefreshStatus();
            if (editVegetationVolume) SceneView.RepaintAll();
        }

        private void CreateGUI()
        {
            view?.Dispose(); rootVisualElement.Clear();
            var bar = new Toolbar(); bar.style.flexWrap = Wrap.Wrap; bar.style.height = StyleKeyword.Auto;
            graphPicker = new ObjectField("Graph") { objectType = typeof(Graph), allowSceneObjects = false, value = graph };
            graphPicker.RegisterValueChangedCallback(evt => SetGraph(evt.newValue as Graph)); bar.Add(graphPicker);
            worldPicker = new ObjectField("World") { objectType = typeof(UniverseCreatorObject), allowSceneObjects = true, value = world };
            worldPicker.RegisterValueChangedCallback(evt => SetWorld(evt.newValue as UniverseCreatorObject)); bar.Add(worldPicker);
            mainPicker = new ObjectField("Main Node Graph") { objectType = typeof(Graph), allowSceneObjects = false };
            mainPicker.SetEnabled(false); bar.Add(mainPicker); // UC-T05-03: show the authoritative world dependency without creating a second main binding.
            bar.Add(new ToolbarButton(() => SetGraph(CreateGraphAsset(false))) { text = "New Empty" });
            bar.Add(new ToolbarButton(() => SetGraph(CreateGraphAsset(true))) { text = "New Starter" });
            bar.Add(new ToolbarButton(() => view?.ShowAddNodeMenu()) { text = "Add Node" });
            bar.Add(new ToolbarButton(() => view?.FrameAll()) { text = "Frame All" });
            bar.Add(new ToolbarButton(() => { if (graph != null) { GraphAssetUtility.MarkDirty(graph); GraphAssetUtility.SavePending(); } }) { text = "Save" });
            bar.Add(new ToolbarButton(() => { if (graph != null) GraphSerializer.ExportWithDialog(graph); }) { text = "Export" });
            bar.Add(new ToolbarButton(() => { Graph imported = GraphSerializer.ImportWithDialog(); if (imported != null) SetGraph(imported); }) { text = "Import" });
            bar.Add(new ToolbarButton(RunGraph) { text = "Run / Apply", tooltip = "Capture and validate this graph, then apply it to the bound world." });
            if (Domain == UCGraphDomain.Vegetation)
            {
                // Task 39.3: the dockable browser is bound explicitly and survives graph selection changes.
                bar.Add(new ToolbarButton(() => VegetationPlantBrowser.Open(world)) { text = "Plant Browser" });
                var editVolume = new ToolbarToggle { text = "Edit Volume", value = editVegetationVolume,
                    tooltip = "Select one Vegetation Region Mask node to move or resize its bounds in the Scene view. Run / Apply publishes the change." };
                editVolume.RegisterValueChangedCallback(evt =>
                {
                    editVegetationVolume = evt.newValue;
                    SceneView.RepaintAll();
                });
                bar.Add(editVolume);
                SceneView.duringSceneGui -= DrawVegetationVolume;
                SceneView.duringSceneGui += DrawVegetationVolume;
                var region = new Vector2IntField("Region cell (X/Z)") { name = "uc-vegetation-region-cell", value = vegetationRegionCell,
                    tooltip = "Integer terrain-region X/Z in this world. Run Region applies only this resident accepted cell; regional density shapes are authored with Vegetation Region Mask." };
                region.RegisterValueChangedCallback(evt => vegetationRegionCell = evt.newValue); bar.Add(region);
                bar.Add(new ToolbarButton(() => RunGraph(false, true)) { text = "Run Region", tooltip = "Apply the current graph to the selected accepted terrain region without rebuilding terrain." });
                var patchMinimum = new Vector2Field("Patch min XZ (m)") { name = "uc-vegetation-patch-minimum", value = vegetationPatchMinimum };
                patchMinimum.RegisterValueChangedCallback(evt => vegetationPatchMinimum = evt.newValue); bar.Add(patchMinimum);
                var patchSize = new Vector2Field("Patch size XZ (m)") { name = "uc-vegetation-patch-size", value = vegetationPatchSize,
                    tooltip = "Positive world-metre width/depth. Patch Run preserves accepted placement outside this half-open rectangle; apply intersecting regions first." };
                patchSize.RegisterValueChangedCallback(evt => vegetationPatchSize = evt.newValue); bar.Add(patchSize);
                bar.Add(new ToolbarButton(() => RunGraph(false, false, true)) { text = "Run Patch", tooltip = "Replace only placement inside the world rectangle, preserving accepted placement outside it." });
            }
            if (Domain == UCGraphDomain.LightingClimateWeather)
                bar.Add(new ToolbarButton(() => RunGraph(true)) { text = "Run Baseline Climate", tooltip = "Apply terrain-independent weather/climate fields before terrain generation; the clock keeps running." });
            bar.Add(new ToolbarButton(() =>
            {
                var bindings = world != null ? world.GetComponent<UCWorldGraphBindings>() : null;
                if (Domain == UCGraphDomain.Vegetation) bindings?.CancelVegetation(); else bindings?.CancelLighting();
            }) { text = "Cancel" });
            foreach (var child in bar.Children()) child.style.flexShrink = 0;
            rootVisualElement.Add(bar);
            status = new Label(); status.style.whiteSpace = WhiteSpace.Normal; rootVisualElement.Add(status);
            view = new UCGraphView { HostWindow = this };
            bar.Insert(0, view.CreateNavigationToolbar()); // UC-T08-15: vegetation/lighting retain the same navigation owner.
            view.Controller.AutomaticGeneration = false;
            view.EntryFilter = entry => GraphDomainRules.Supports(entry.graphDomains, Domain);
            view.StructureChanged += RefreshStatus; view.style.flexGrow = 1;
            rootVisualElement.Add(view); view.Populate(graph);
            EditorApplication.update -= Tick; EditorApplication.update += Tick;
            RefreshStatus();
        }

        protected virtual Graph CreateGraphAsset(bool starter)
        {
            var created = ScriptableObject.CreateInstance<Graph>(); created.SetDomain(Domain);
            if (starter && Domain == UCGraphDomain.Vegetation)
            {
                var input = new WorldGraphInputNode { editorPosition = new Vector2(30, 100) };
                created.AddNode(input);
                var tree = new UniverseCreator.Nodes.Scatter.TreeScatterNode { editorPosition = new Vector2(430, 50) };
                var shrub = new UniverseCreator.Nodes.Scatter.ShrubScatterNode { editorPosition = new Vector2(430, 300) };
                var grass = new UniverseCreator.Nodes.Scatter.GrassDetailScatterNode { editorPosition = new Vector2(430, 550) };
                foreach (var output in new Generator[] { tree, shrub, grass })
                {
                    output.OnCreatedFresh(); created.AddNode(output);
                    created.connections.Add(new Connection(input.id, 0, output.id, 0));
                    created.connections.Add(new Connection(input.id, 1, output.id, 1));
                }
            }
            else if (starter) // UC-T05-04: neutral climate/weather and lighting starter; baseline has no final-ground dependency.
            {
                var zero = new UniverseCreator.Nodes.Creators.ConstantNode { value = 0, editorPosition = new Vector2(30, 100) };
                var weather = new UniverseCreator.Nodes.Outputs.WeatherOutputNode { editorPosition = new Vector2(430, 50) };
                var light = new UniverseCreator.Nodes.Outputs.LightingOutputNode { editorPosition = new Vector2(430, 350) };
                created.AddNode(zero); created.AddNode(weather); created.AddNode(light);
                created.AddNode(new WorldGraphInputNode { editorPosition = new Vector2(30, 450) });
                created.connections.Add(new Connection(zero.id, 0, weather.id, 1));
                created.connections.Add(new Connection(zero.id, 0, light.id, 4));
            }
            return GraphAssetUtility.SaveAsset(created, GraphAssetUtility.DefaultFolder,
                Domain == UCGraphDomain.Vegetation ? "Vegetation Graph" : Domain + " Graph");
        }

        private void RunGraph() => RunGraph(false);

        private void RunGraph(bool baselineClimate, bool regionOnly = false, bool patchOnly = false)
        {
            if (graph == null || world == null) { ShowNotification(new GUIContent("Select a graph and its UC world.")); return; }
            if (!graph.HasSupportedDomainMetadata || graph.Domain != Domain || !view.RefreshValidation().IsValid)
            { ShowNotification(new GUIContent("Fix domain/graph errors before applying; preserve legacy assets for migration.")); return; }
            var patch = new Rect(vegetationPatchMinimum, vegetationPatchSize);
            if (patchOnly)
                try { GraphVegetationPatch.ValidateBounds(patch); }
                catch (ArgumentException error) { ShowNotification(new GUIContent(error.Message)); return; }
            var bindings = world.GetComponent<UCWorldGraphBindings>();
            if (bindings == null) bindings = Undo.AddComponent<UCWorldGraphBindings>(world.gameObject);
            Undo.RecordObject(bindings, "Bind companion graph");
            if (Domain == UCGraphDomain.Vegetation) VegetationGraphAuthoring.Bind(bindings, graph); else bindings.LightingGraph = graph; // UC-T06-15: share manager Undo/binding behavior.
            EditorUtility.SetDirty(bindings);
            appliedGraph = regionOnly || patchOnly ? null : graph; appliedDirtyCount = EditorUtility.GetDirtyCount(graph); // UC-T06-03: partial application must not claim every resident region is current.
            run = Domain == UCGraphDomain.Vegetation ? VegetationGraphAuthoring.Run(bindings,
                regionOnly ? new Coord(vegetationRegionCell.x, vegetationRegionCell.y) : (Coord?)null, patchOnly ? patch : (Rect?)null) : bindings.RunLightingAsync(baselineClimate);
            RefreshStatus();
        }

        private void Tick()
        {
            if (EditorApplication.timeSinceStartup < nextStatus) return;
            nextStatus = EditorApplication.timeSinceStartup + 0.25;
            RefreshStatus();
            var region = editVegetationVolume ? SelectedVegetationRegion() : null;
            if (!ReferenceEquals(region, shownVegetationRegion))
            {
                shownVegetationRegion = region;
                SceneView.RepaintAll();
            }
        }

        private VegetationRegionMaskNode SelectedVegetationRegion() =>
            view != null && view.selection.Count == 1 && view.selection[0] is UCNodeView nodeView
                ? nodeView.Node as VegetationRegionMaskNode : null;

        // Task 39.5: edit the existing world-metre mask, leaving accepted planting with Run / Apply.
        private void DrawVegetationVolume(SceneView scene)
        {
            if (refreshVolumeFields && GUIUtility.hotControl == 0)
            {
                refreshVolumeFields = false;
                view?.ReloadView();
            }
            if (!editVegetationVolume || world == null || graph == null || scene != SceneView.lastActiveSceneView) return;
            var region = SelectedVegetationRegion();
            if (region == null) return;

            Vector2 size = region.sizeMetres;
            Vector2 centre = region.minimumWorldXZ + size * 0.5f;
            float height = region.limitElevation ? region.elevationMetres.y - region.elevationMetres.x : 0f;
            float y = region.limitElevation ? region.elevationMetres.x + height * 0.5f : world.transform.position.y;
            if (!float.IsFinite(centre.x) || !float.IsFinite(centre.y) || !float.IsFinite(y) ||
                !float.IsFinite(size.x) || !float.IsFinite(size.y) || size.x <= 0f || size.y <= 0f ||
                (region.limitElevation && (!float.IsFinite(height) || height <= 0f))) return;

            var handle = vegetationVolumeHandle ??= new BoxBoundsHandle();
            handle.axes = region.limitElevation ? PrimitiveBoundsHandle.Axes.All
                : PrimitiveBoundsHandle.Axes.X | PrimitiveBoundsHandle.Axes.Z;
            handle.center = new Vector3(centre.x, y, centre.y);
            handle.size = new Vector3(size.x, height, size.y);
            EditorGUI.BeginChangeCheck();
            Vector3 moved = region.limitElevation ? Handles.PositionHandle(handle.center, Quaternion.identity)
                : Handles.Slider2D(handle.center, Vector3.up, Vector3.right, Vector3.forward,
                    HandleUtility.GetHandleSize(handle.center) * 0.12f, Handles.RectangleHandleCap, Vector2.zero);
            handle.center = moved;
            handle.DrawHandle();
            DrawVolumeCoverage(handle.center, region, size); // Task 39.5: coverage and affected cells before Apply.
            if (!EditorGUI.EndChangeCheck()) return;

            Undo.RecordObject(graph, "Edit vegetation volume");
            size = new Vector2(Mathf.Max(0.01f, handle.size.x), Mathf.Max(0.01f, handle.size.z));
            region.minimumWorldXZ = new Vector2(handle.center.x, handle.center.z) - size * 0.5f;
            region.sizeMetres = size;
            if (region.limitElevation)
            {
                float halfHeight = Mathf.Max(0.01f, handle.size.y) * 0.5f;
                region.elevationMetres = new Vector2(handle.center.y - halfHeight, handle.center.y + halfHeight);
            }
            view.MarkGraphDirty();
            refreshVolumeFields = true;
        }

        // Task 39.5: report the authored volume's area and the resident world cells it intersects.
        private void DrawVolumeCoverage(Vector3 center, VegetationRegionMaskNode region, Vector2 size)
        {
            string text = $"Volume {size.x:0.#} × {size.y:0.#} m · {size.x * size.y:0} m²";
            if (region.limitElevation) text += $" · {region.elevationMetres.x:0.#}–{region.elevationMetres.y:0.#} m";
            if (world != null)
            {
                TerrainGridLayout grid = world.GetTerrainGrid();
                if (grid.CellSize > 0.001f && grid.Cells.size.x > 0 && grid.Cells.size.z > 0)
                {
                    // Half-open cell ownership: a boundary that lands on a cell edge belongs to the next cell only.
                    int x0 = Mathf.FloorToInt((region.minimumWorldXZ.x - grid.Anchor.x) / grid.CellSize);
                    int x1 = Mathf.FloorToInt((region.minimumWorldXZ.x + size.x - grid.Anchor.x - 1e-4f) / grid.CellSize);
                    int z0 = Mathf.FloorToInt((region.minimumWorldXZ.y - grid.Anchor.z) / grid.CellSize);
                    int z1 = Mathf.FloorToInt((region.minimumWorldXZ.y + size.y - grid.Anchor.z - 1e-4f) / grid.CellSize);
                    x0 = Mathf.Max(x0, grid.Cells.offset.x); x1 = Mathf.Min(x1, grid.Cells.Max.x - 1);
                    z0 = Mathf.Max(z0, grid.Cells.offset.z); z1 = Mathf.Min(z1, grid.Cells.Max.z - 1);
                    text += x1 < x0 || z1 < z0
                        ? "\nNo resident world cells"
                        : $"\nCells X {x0}..{x1} / Z {z0}..{z1} ({(x1 - x0 + 1) * (z1 - z0 + 1)} of {grid.Cells.size.x * grid.Cells.size.z})";
                }
            }
            Handles.Label(center + Vector3.up * (region.limitElevation ? 1f : 2f), text, EditorStyles.whiteBoldLabel);
        }

        private void RefreshStatus()
        {
            if (status == null) return;
            mainPicker?.SetValueWithoutNotify(world != null ? world.graph : null);
            if (graph == null) { status.text = "Select or create a " + Domain + " graph; assign your licensed prototypes on its UC world."; return; }
            string prefix = graph.name + " — " + graph.nodes.Count + " nodes, " + graph.connections.Count + " links. ";
            if (graph.Domain != Domain) { status.text = prefix + "Incompatible/legacy domain: retained for inspection and migration."; return; }
            if (world == null) { status.text = prefix + "Pending: select the UC world whose accepted main ground this graph uses."; return; }
            var bindings = world.GetComponent<UCWorldGraphBindings>();
            bindings?.RefreshVegetationDependencies();
            status.text = prefix + (bindings != null ? (Domain == UCGraphDomain.Vegetation ? bindings.VegetationStatus : bindings.LightingStatus) :
                "Pending: Run / Apply binds this graph to the selected world.");
            if (run != null && run.Status == TaskStatus.RanToCompletion && run.Result &&
                (!ReferenceEquals(graph, appliedGraph) || EditorUtility.GetDirtyCount(graph) != appliedDirtyCount))
                status.text += " Unapplied authored changes: Run / Apply captures them; streaming keeps the accepted plan.";
            if (run != null && run.IsFaulted) status.text += " Run failed: " + run.Exception.GetBaseException().Message;
            if (Domain == UCGraphDomain.Vegetation && VegetationGraphAuthoring.HasPendingChanges(bindings))
                status.text += " Current authoring needs Run / Apply; accepted streaming retains its captured inputs."; // UC-T06-15: manager and graph edits share the pending readout.
        }

        private void OnDisable()
        {
            EditorApplication.update -= Tick;
            SceneView.duringSceneGui -= DrawVegetationVolume;
            view?.Dispose(); view = null; // Runtime Run belongs to the world; closing authoring UI does not cancel accepted streaming.
        }
    }
}
