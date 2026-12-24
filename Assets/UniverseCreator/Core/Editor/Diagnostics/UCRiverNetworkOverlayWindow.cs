// -----------------------------------------------------------------------------
//  Universe Creator - Module 1: Terrain Core (Editor)
//
//  File:    UCRiverNetworkOverlayWindow.cs
//  Purpose: 2026-12-05 owner request - "I cannot see the river, only console
//           numbers, and clicking the log takes me to the code in VS Code." This
//           window draws the last bake's channel mask in the Scene view and flies
//           the camera to it, reachable from the console entry itself:
//
//             1. The [UC River Network] block carries a rich-text link
//                <a data="uc-river-frame">. Select that console entry, then click
//                the link in the detail pane; this window opens and frames the
//                network immediately.
//             2. Or use Tools > Universe Creator > River Network Overlay.
//
//           The data comes from RiverNetworkDiagnostics.Last, filled once per bake
//           by RiverNetworkNode.ReportNetwork. Drawing is view-only; nothing here
//           changes the generator or the baked terrain.
// -----------------------------------------------------------------------------

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UniverseCreator.Nodes.Selectors;

namespace UniverseCreator.Editor.Diagnostics
{
    /// <summary>
    /// Scene-view locator for the last river-network bake: one dot per channel-mask
    /// cell, a box around the mask footprint, and a ring at the deepest trench.
    /// </summary>
    public sealed class UCRiverNetworkOverlayWindow : EditorWindow
    {
        private const string MenuPath     = "Tools/Universe Creator/River Network Overlay";
        private const string PrefShow     = "UniverseCreator.River.NetworkOverlay";
        private const string PrefThrough  = "UniverseCreator.River.NetworkOverlay.Through";

        /// <summary>Console link attribute value; the log line carries it as <c>data="uc-river-frame"</c>.</summary>
        public const string LinkData = "uc-river-frame";

        /// <summary>Drawing cap. A solved mask is one point per cell; 6 000 dots is already
        /// far denser than a readable 6 km overview, and keeps Scene repaints light.</summary>
        private const int MaxDots = 6000;

        private static bool showOverlay;
        private static bool drawThrough;
        private static long lastSeenTicks = -1;

        private Vector2 scroll;

        [MenuItem(MenuPath, false, 931)]
        private static void OpenFromMenu()
        {
            UCRiverNetworkOverlayWindow w = GetWindow<UCRiverNetworkOverlayWindow>("River Network");
            w.minSize = new Vector2(340f, 240f);
            w.Show();
        }

        [InitializeOnLoadMethod]
        private static void Hook()
        {
            showOverlay = EditorPrefs.GetBool(PrefShow, true);
            drawThrough = EditorPrefs.GetBool(PrefThrough, false);
            // GWTS 2026-12-23: rehydrate the last bake's snapshot from Library so the overlay draws
            // right after the Editor is reopened - no regenerate needed.
            RiverNetworkDiagnostics.EnsureLoaded();

            SceneView.duringSceneGui -= OnSceneGui;
            SceneView.duringSceneGui += OnSceneGui;

            EditorGUI.hyperLinkClicked -= OnHyperLinkClicked;
            EditorGUI.hyperLinkClicked += OnHyperLinkClicked;
        }

        /// <summary>2026-12-05: the console link. The data attribute is unique to us, so
        /// filtering on the value alone is enough and survives a localized window title.</summary>
        private static void OnHyperLinkClicked(EditorWindow window, HyperLinkClickedEventArgs args)
        {
            if (window == null || args == null || args.hyperLinkData == null) return;
            string data;
            if (!args.hyperLinkData.TryGetValue("data", out data) || data != LinkData) return;

            showOverlay = true;
            EditorPrefs.SetBool(PrefShow, true);
            UCRiverNetworkOverlayWindow w = GetWindow<UCRiverNetworkOverlayWindow>("River Network");
            w.minSize = new Vector2(340f, 240f);
            w.Show();
            w.Focus();
            FrameMask();
            SceneView.RepaintAll();
        }

        private void OnEnable()
        {
            showOverlay = EditorPrefs.GetBool(PrefShow, true);
            drawThrough = EditorPrefs.GetBool(PrefThrough, false);
        }

        private void OnGUI()
        {
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            EditorGUILayout.LabelField("RIVER NETWORK LOCATOR", EditorStyles.boldLabel);

            if (snap == null)
            {
                EditorGUILayout.HelpBox(
                    "No river bake recorded yet (neither this session nor a saved snapshot in Library).\n\n" +
                    "Regenerate the world (the River Network node must run) once; every later Editor " +
                    "session restores the overlay from the saved snapshot automatically. " +
                    "The [UC River Network] console block reports what that bake found.",
                    MessageType.Info);
                return;
            }

            // A new bake fills a new snapshot; refresh the window so its numbers are live.
            long ticks = snap.utc.Ticks;
            if (ticks != lastSeenTicks)
            {
                lastSeenTicks = ticks;
                Repaint();
            }

            scroll = EditorGUILayout.BeginScrollView(scroll);

            EditorGUILayout.LabelField("Node", string.IsNullOrEmpty(snap.nodeId) ? "(unknown)" : snap.nodeId);
            EditorGUILayout.LabelField("Bake (UTC)", snap.utc.ToString("yyyy-MM-dd HH:mm:ss"));
            if (snap.resX > 0)
                EditorGUILayout.LabelField("Solve lattice",
                    snap.resX + " x " + snap.resZ + " @ " + snap.cellSize.ToString("0.###") + " m/cell");
            EditorGUILayout.LabelField("Reaches / max order", snap.reachCount + " / " + snap.maxOrder);
            EditorGUILayout.LabelField("Channel cells in mask", snap.maskCells.ToString());
            EditorGUILayout.LabelField("Carved cells / reaches", snap.carvedCells + " / " + snap.carvedReaches);
            EditorGUILayout.LabelField("Deepest cut / widest", snap.deepestCutM.ToString("0.##") + " m / " +
                                                              snap.widestM.ToString("0.##") + " m");
            EditorGUILayout.LabelField("Mask footprint (X x Z)",
                snap.maskBounds.size.x.ToString("0") + " x " + snap.maskBounds.size.z.ToString("0") + " m");
            if (snap.reachRoles != null && snap.reachRoles.Length > 0)
            {
                EditorGUILayout.LabelField("Long main rivers / strays", snap.longRivers + " / " + snap.strayRivers +
                    "   (target " + (snap.longTargetM / 1000f).ToString("0.0") + " km)");
                EditorGUILayout.LabelField("Side rivers / streams / delta branches", snap.sideRivers + " / " + snap.streamCount + " / " + snap.deltaCount);
            }

            EditorGUILayout.Space(4f);
            bool show = EditorGUILayout.ToggleLeft("Show the mask in the Scene view", showOverlay);
            if (show != showOverlay)
            {
                showOverlay = show;
                EditorPrefs.SetBool(PrefShow, showOverlay);
                SceneView.RepaintAll();
            }
            bool through = EditorGUILayout.ToggleLeft("Draw through terrain (survives hiding behind hills)", drawThrough);
            if (through != drawThrough)
            {
                drawThrough = through;
                EditorPrefs.SetBool(PrefThrough, drawThrough);
                SceneView.RepaintAll();
            }

            EditorGUILayout.Space(4f);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Frame the network")) FrameMask();
                if (GUILayout.Button("Frame deepest trench")) FrameDeepest();
            }
            if (GUILayout.Button("Clear from Scene view"))
            {
                showOverlay = false;
                EditorPrefs.SetBool(PrefShow, false);
                SceneView.RepaintAll();
            }

            EditorGUILayout.Space(6f);
            EditorGUILayout.HelpBox(
                "Lines are the carved trench courses where the river water will run, drawn at the carved bed " +
                "elevation and scaled by bankfull width: thick bright blue = long main river, medium blue = side river, " +
                "cyan = stream, teal = delta branch, orange = stray that sinks inland. Dots are the channel-mask cells, " +
                "the orange box is the footprint and the yellow ring the deepest carved cell.",
                MessageType.None);

            if (GUILayout.Button("Refresh"))
                Repaint();

            EditorGUILayout.EndScrollView();
        }

        // ------------------------------------------------------------------
        // Framing
        // ------------------------------------------------------------------

        private static void FrameMask()
        {
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            SceneView view = SceneView.lastActiveSceneView;
            if (snap == null || view == null) return;

            Bounds b = snap.maskBounds;
            if (b.size.x <= 0f || b.size.z <= 0f)
                b = new Bounds(snap.deepestCut, Vector3.one * 200f);
            float pad = Mathf.Max(b.size.x, b.size.z) * 0.15f + 20f;
            b.Expand(pad);
            view.Frame(b, false);
            view.Repaint();
        }

        private static void FrameDeepest()
        {
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            SceneView view = SceneView.lastActiveSceneView;
            if (snap == null || view == null) return;

            // Close enough for trench depth/width to read, wide enough for context.
            float size = Mathf.Max(120f, snap.cellSize * 16f);
            Bounds b = new Bounds(snap.deepestCut, Vector3.one * size);
            view.Frame(b, false);
            view.Repaint();
        }

        // ------------------------------------------------------------------
        // Scene drawing
        // ------------------------------------------------------------------

        private static void OnSceneGui(SceneView view)
        {
            if (!showOverlay) return;
            RiverNetworkDiagnostics.Snapshot snap = RiverNetworkDiagnostics.EnsureLoaded();
            if (snap == null || snap.channelWorld == null) return;

            CompareFunction oldZ = Handles.zTest;
            if (drawThrough) Handles.zTest = CompareFunction.Always;

            // D41: continuous trench courses first (the lines the rivers will run through).
            float[] rw = snap.reachWorld;
            int[] starts = snap.reachStarts;
            int[] roles = snap.reachRoles;
            int[] lengths = snap.reachLengths;
            if (rw != null && starts != null && roles != null && lengths != null && roles.Length > 0)
            {
                int rc = roles.Length;
                // Long main rivers on top of their tributaries: draw delta/stream/side/trunk first, long + stray last.
                for (int pass = 0; pass < 3; pass++)
                {
                    for (int r = 0; r < rc; r++)
                    {
                        int role = roles[r];
                        int layer = role == 2 || role == 6 ? 2 : (role == 3 || role == 1 ? 1 : 0);
                        if (layer != pass) continue;
                        int n = lengths[r];
                        if (n < 2) continue;
                        Vector3[] line = new Vector3[n];
                        int s0 = starts[r];
                        for (int k = 0; k < n; k++)
                        {
                            // Lift 2 m above the bed so the line reads as the water surface / trench floor.
                            line[k] = new Vector3(rw[(s0 + k) * 3], rw[(s0 + k) * 3 + 1] + 2f, rw[(s0 + k) * 3 + 2]);
                        }
                        float width;
                        Color col;
                        if (role == 2) { width = 7f; col = new Color(0.05f, 0.45f, 1f, 1f); }
                        else if (role == 6) { width = 6f; col = new Color(1f, 0.45f, 0.05f, 1f); }
                        else if (role == 3 || role == 1) { width = 4.5f; col = new Color(0.15f, 0.65f, 1f, 0.95f); }
                        else if (role == 4) { width = 3f; col = new Color(0.2f, 0.9f, 0.95f, 0.9f); }
                        else { width = 2.5f; col = new Color(0.1f, 0.7f, 0.6f, 0.85f); }
                        Handles.color = col;
                        Handles.DrawAAPolyLine(width, line);
                    }
                }
            }
            else
            {
                float[] pts = snap.channelWorld;
                int count = pts.Length / 3;
                if (count > 0)
                {
                    int stride = Mathf.Max(1, count / MaxDots);
                    Handles.color = new Color(0.15f, 0.65f, 1f, 0.85f);
                    for (int i = 0; i < count; i += stride)
                    {
                        Vector3 p = new Vector3(pts[i * 3], pts[i * 3 + 1], pts[i * 3 + 2]);
                        float r = HandleUtility.GetHandleSize(p) * 0.012f;
                        Handles.DrawSolidDisc(p, Vector3.up, r);
                    }
                }
            }

            if (snap.maskBounds.size.x > 0f && snap.maskBounds.size.z > 0f)
            {
                Handles.color = new Color(1f, 0.55f, 0.1f, 0.9f);
                Handles.DrawWireCube(snap.maskBounds.center, snap.maskBounds.size);
            }

            if (snap.deepestCutM > 0f)
            {
                Handles.color = Color.yellow;
                float r = HandleUtility.GetHandleSize(snap.deepestCut) * 0.05f;
                Handles.DrawWireDisc(snap.deepestCut, Vector3.up, r);
                Handles.DrawLine(snap.deepestCut, snap.deepestCut + Vector3.up * snap.deepestCutM * 3f);
            }

            Handles.zTest = oldZ;
        }
    }
}
