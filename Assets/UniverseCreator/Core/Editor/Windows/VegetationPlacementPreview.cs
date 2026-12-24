using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Scatter;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Windows
{
    // Task 39.3: retain only bounded display data and release the evaluation lease before repainting.
    internal sealed class VegetationPlacementPreview
    {
        private const int PointLimit = 512;
        private const int DetailSide = 24;
        private static readonly Color[] Colors = { new Color(0.3f, 0.78f, 0.47f), new Color(0.86f, 0.73f, 0.32f),
            new Color(0.55f, 0.81f, 0.37f), new Color(0.61f, 0.72f, 0.81f) };
        private readonly Action repaint;
        private readonly List<(UCScatterKind Kind, ScatterInstance Instance)> points = new List<(UCScatterKind, ScatterInstance)>(PointLimit);
        private readonly List<VegetationPlacementReport> reports = new List<VegetationPlacementReport>();
        private PlacementDecisionSnapshot[] decisions; // Task 39.4: bounded per-stage samples, preview lifetime only.
        private readonly bool[] detail = new bool[DetailSide * DetailSide];
        private StopToken pending;
        private Rect bounds;
        private Coord cell;
        private int selected = -1;
        private bool expanded, showStages, hasResult;
        private string status;
        private Graph graph, main;
        private UCVegetationSystemManager manager;
        private int graphStamp, worldStamp;
        private long settingsStamp;
        private GenerationRunId run;
        private Guid version;
        private long? textureRevision;

        internal VegetationPlacementPreview(Action repaint) => this.repaint = repaint;

        internal void Clear()
        {
            pending?.RequestStop();
            pending = null;
            points.Clear();
            reports.Clear();
            decisions = null;
            Array.Clear(detail, 0, detail.Length);
            selected = -1;
            hasResult = false;
            status = null;
            graph = null;
            main = null;
            manager = null;
        }

        internal void Draw(UniverseCreatorObject world)
        {
            expanded = EditorGUILayout.Foldout(expanded, "Placement sample", true);
            if (!expanded) return;
            if (!world.TryGetComponent(out UCWorldGraphBindings bindings) || bindings.VegetationGraph == null)
            {
                EditorGUILayout.HelpBox("Bind a Vegetation Graph to sample a resident terrain cell.", MessageType.Info);
                return;
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                Vector2Int next = EditorGUILayout.Vector2IntField("Terrain cell (X / Z)", new Vector2Int(cell.x, cell.z));
                if (next.x != cell.x || next.y != cell.z) { Clear(); cell = new Coord(next.x, next.y); }
                using (new EditorGUI.DisabledScope(pending != null))
                    if (GUILayout.Button("Sample", GUILayout.Width(64))) Sample(bindings);
                using (new EditorGUI.DisabledScope(pending == null))
                    if (GUILayout.Button("Cancel", GUILayout.Width(64))) Clear();
            }
            if (status != null) EditorGUILayout.HelpBox(status, MessageType.Info);
            if (!hasResult) return;
            if (!InputsMatch(bindings) || world.Chunks == null || !world.Chunks.IsVegetationPreviewGroundCurrent(run, cell, version) ||
                (textureRevision.HasValue && textureRevision.Value != bindings.TextureRevision))
            {
                Clear();
                status = "Inputs changed. Sample again to inspect current placement.";
                EditorGUILayout.HelpBox(status, MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField($"Terrain revision {run.Revision} · {bounds.width:G} × {bounds.height:G} m", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("Trees • Shrubs • Ground cover • Props  |  Select a point for its transform", EditorStyles.miniLabel);
            DrawMap(GUILayoutUtility.GetRect(160, 200, GUILayout.ExpandWidth(true)));
            if (selected >= 0)
            {
                var point = points[selected];
                EditorGUILayout.LabelField($"{point.Kind} slot {point.Instance.prototypeIndex} · {point.Instance.position:F2} m", EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.LabelField($"Scale {point.Instance.scale:F2} · Rotation {point.Instance.rotation.eulerAngles:F1}°", EditorStyles.wordWrappedMiniLabel);
                DrawDecisions(point); // Task 39.4: sample the stage that accepted this point.
            }
            showStages = EditorGUILayout.Foldout(showStages, "Placement stage counts", true);
            if (showStages)
                foreach (var report in reports)
                {
                    EditorGUILayout.LabelField($"{report.Stage}  {report.Inputs} → {report.Outputs} {report.Units}", EditorStyles.wordWrappedMiniLabel);
                    if (!string.IsNullOrEmpty(report.Guidance)) EditorGUILayout.LabelField(report.Guidance, EditorStyles.wordWrappedMiniLabel);
                }
        }

        private async void Sample(UCWorldGraphBindings bindings)
        {
            Clear();
            var world = bindings.Owner;
            graph = bindings.VegetationGraph;
            main = world.graph;
            manager = UCVegetationSystemManager.ForWorld(world.transform);
            graphStamp = EditorUtility.GetDirtyCount(graph);
            worldStamp = EditorUtility.GetDirtyCount(world);
            settingsStamp = manager != null ? manager.PlacementRevision : 0;
            var request = pending = new StopToken();
            status = "Sampling this cell with the authored graph.";
            try
            {
                using var result = await bindings.PreviewVegetationRegionAsync(cell, request);
                if (pending != request) return;
                if (!InputsMatch(bindings)) throw new OperationCanceledException();
                run = result.Outputs.RunId;
                version = result.Region.Ground.GroundVersion;
                textureRevision = result.TextureRevision;
                Vector3 origin = result.Region.Position, size = result.Region.Size;
                bounds = new Rect(origin.x, origin.z, size.x, size.z);
                Capture(result.Outputs);
                decisions = result.PlacementDecisions; // Task 39.4: copied references to bounded preview-only grids.
                hasResult = true;
                status = points.Count == 0 && Array.IndexOf(detail, true) < 0
                    ? "This sample produced no placement. Check the stage counts and graph filters."
                    : "Sample from current authoring. Apply publishes planting to the world.";
            }
            catch (OperationCanceledException)
            {
                if (pending == request) status = "Inputs changed during evaluation. Sample again.";
            }
            catch (InvalidOperationException error)
            {
                if (pending == request) status = error.Message;
            }
            catch (Exception error)
            {
                if (pending == request) status = "Placement sample failed. See the Unity Console for details.";
                Debug.LogException(error);
            }
            finally
            {
                if (pending == request) { pending = null; repaint(); }
            }
        }

        private bool InputsMatch(UCWorldGraphBindings bindings)
        {
            if (bindings == null || bindings.Owner == null || graph == null || main == null) return false;
            var world = bindings.Owner;
            var currentManager = UCVegetationSystemManager.ForWorld(world.transform);
            return graph == bindings.VegetationGraph && main == world.graph && manager == currentManager &&
                graphStamp == EditorUtility.GetDirtyCount(graph) && worldStamp == EditorUtility.GetDirtyCount(world) &&
                settingsStamp == (currentManager != null ? currentManager.PlacementRevision : 0);
        }

        private void Capture(OutputBag outputs)
        {
            int perChannel = Mathf.Max(1, PointLimit / Mathf.Max(1, outputs.scatter.Count));
            foreach (var channel in outputs.scatter)
            {
                var kind = channel.Key == "trees" ? UCScatterKind.Tree : channel.Key == "shrubs" ? UCScatterKind.Shrub : UCScatterKind.Object;
                int count = Mathf.Min(channel.Value.Count, perChannel, PointLimit - points.Count);
                for (int i = 0; i < count; i++)
                    points.Add((kind, channel.Value[(int)((long)i * channel.Value.Count / count)]));
                if (points.Count == PointLimit) break;
            }
            foreach (var layer in outputs.detailLayers.Values)
            {
                int rows = layer.GetLength(0), columns = layer.GetLength(1);
                if (rows == 0 || columns == 0) continue;
                for (int z = 0; z < DetailSide; z++)
                for (int x = 0; x < DetailSide; x++)
                    detail[z * DetailSide + x] |= layer[(2 * z + 1) * rows / (2 * DetailSide),
                        (2 * x + 1) * columns / (2 * DetailSide)] > 0;
            }
            reports.AddRange(outputs.vegetationPlacementReports.Values);
        }

        // Task 39.4: report the sampled placement decisions for the selected point.
        private void DrawDecisions((UCScatterKind Kind, ScatterInstance Instance) point)
        {
            PlacementDecisionSnapshot decision = DecisionFor(point.Kind);
            if (decision == null) return;
            Vector3 position = point.Instance.position;
            float u = Mathf.InverseLerp(decision.Bounds.xMin, decision.Bounds.xMax, position.x);
            float v = Mathf.InverseLerp(decision.Bounds.yMin, decision.Bounds.yMax, position.z);
            EditorGUILayout.LabelField($"Density target {decision.DensityTarget:F0} · spacing ≥ {decision.MinSpacingM:F1} m · seed {decision.Seed}", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.LabelField(decision.AvoidWater
                    ? decision.ShoreClearanceM > 0f ? $"Avoids water · shore clearance {decision.ShoreClearanceM:F1} m" : "Avoids water"
                    : "Water is not filtered by this scatter node",
                EditorStyles.wordWrappedMiniLabel);
            if (decision.AcceptedHeight != null && decision.AcceptedSlope != null &&
                decision.AcceptedHeight.TryRead(u, v, out float ground) && decision.AcceptedSlope.TryRead(u, v, out float slope))
                EditorGUILayout.LabelField($"Accepted ground {ground:F2} m · slope {slope:F1}°", EditorStyles.wordWrappedMiniLabel);
            if (decision.Stages == null) return;
            for (int i = 0; i < decision.Stages.Length; i++)
                if (decision.Stages[i].TryRead(u, v, out float value))
                    EditorGUILayout.LabelField($"{decision.Stages[i].Label}: {value:F3}", EditorStyles.wordWrappedMiniLabel);
        }

        private PlacementDecisionSnapshot DecisionFor(UCScatterKind kind)
        {
            if (decisions == null) return null;
            string channel = kind == UCScatterKind.Tree ? "trees" : kind == UCScatterKind.Shrub ? "shrubs" : "objects";
            for (int i = 0; i < decisions.Length; i++)
                if (string.Equals(decisions[i].Channel, channel, StringComparison.Ordinal)) return decisions[i];
            return null;
        }

        private void DrawMap(Rect area)
        {
            float ratio = bounds.width / bounds.height;
            float width = Mathf.Min(area.width, area.height * ratio);
            float height = width / ratio;
            var rect = new Rect(area.center - new Vector2(width, height) * 0.5f, new Vector2(width, height));
            Event current = Event.current;
            bool pick = current.type == EventType.MouseDown && current.button == 0 && rect.Contains(current.mousePosition);
            bool draw = current.type == EventType.Repaint;
            if (!pick && !draw) return;
            if (draw)
            {
                EditorGUI.DrawRect(rect, new Color(0.15f, 0.18f, 0.19f));
                for (int z = 0; z < DetailSide; z++)
                for (int x = 0; x < DetailSide; x++)
                {
                    if (!detail[z * DetailSide + x]) continue;
                    EditorGUI.DrawRect(new Rect(rect.x + x * width / DetailSide, rect.yMax - (z + 1) * height / DetailSide,
                        width / DetailSide, height / DetailSide), Colors[(int)UCScatterKind.Detail] * 0.6f);
                }
            }

            float nearest = 64f;
            if (pick) selected = -1;
            for (int i = 0; i < points.Count; i++)
            {
                var point = points[i];
                Vector3 position = point.Instance.position;
                var pixel = new Vector2(rect.x + (position.x - bounds.x) / bounds.width * width,
                    rect.yMax - (position.z - bounds.y) / bounds.height * height);
                if (!rect.Contains(pixel)) continue;
                if (draw)
                    EditorGUI.DrawRect(new Rect(pixel.x - 2, pixel.y - 2, 4, 4), selected == i ? Color.white : Colors[(int)point.Kind]);
                else
                {
                    float distance = (current.mousePosition - pixel).sqrMagnitude;
                    if (distance < nearest) { nearest = distance; selected = i; }
                }
            }
            if (pick) { current.Use(); repaint(); }
        }
    }
}
