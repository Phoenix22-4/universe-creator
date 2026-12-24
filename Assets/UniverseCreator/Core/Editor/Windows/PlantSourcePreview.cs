using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UniverseCreator.Editor.Windows
{
    // Task 39.3: draw borrowed meshes and materials directly so prefab scripts do not run in the browser.
    internal sealed class PlantSourcePreview : IDisposable
    {
        private const int RendererLimit = 128;
        private const int SkinnedVertexLimit = 100000;
        private readonly List<MeshDraw> draws = new List<MeshDraw>();
        private readonly List<Mesh> ownedMeshes = new List<Mesh>();
        private PreviewRenderUtility renderer;
        private Bounds bounds;
        private string status;
        private float yaw = 145f;
        private float pitch = 18f;
        private float zoom = 1f;

        private readonly struct MeshDraw
        {
            internal readonly Mesh Mesh;
            internal readonly Material[] Materials;
            internal readonly Matrix4x4 Transform;

            internal MeshDraw(Mesh mesh, Material[] materials, Matrix4x4 transform)
            {
                Mesh = mesh;
                Materials = materials;
                Transform = transform;
            }
        }

        /// <summary>Captures the selected source's static meshes or a bounded skinned pose, retaining its material slots and root-relative transforms.</summary>
        internal PlantSourcePreview(GameObject source)
        {
            var root = source.transform;
            var excluded = new HashSet<Renderer>();
            var lodZero = new HashSet<Renderer>();
            foreach (var group in source.GetComponentsInChildren<LODGroup>(true))
            {
                if (!group.enabled) continue;
                LOD[] levels = group.GetLODs();
                for (int level = 0; level < levels.Length; level++)
                foreach (var child in levels[level].renderers)
                {
                    if (level == 0) lodZero.Add(child);
                    else excluded.Add(child);
                }
            }
            excluded.ExceptWith(lodZero);
            Matrix4x4 toRoot = Matrix4x4.Scale(root.localScale) * root.worldToLocalMatrix;
            int bakeBudget = SkinnedVertexLimit;
            bool limited = false;
            foreach (var child in source.GetComponentsInChildren<Renderer>(true))
            {
                if (draws.Count == RendererLimit) { limited = true; break; }
                if (!child.enabled || excluded.Contains(child) || !IsActiveUnderRoot(child.transform, root)) continue;
                Mesh mesh;
                if (child is SkinnedMeshRenderer skinned && skinned.sharedMesh != null)
                {
                    int vertexCount = skinned.sharedMesh.vertexCount;
                    if (vertexCount > bakeBudget) { limited = true; continue; }
                    bakeBudget -= vertexCount;
                    mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                    ownedMeshes.Add(mesh);
                    skinned.BakeMesh(mesh, false);
                }
                else if (child is MeshRenderer && child.TryGetComponent(out MeshFilter filter))
                    mesh = filter.sharedMesh;
                else continue;

                var materials = child.sharedMaterials;
                if (mesh == null || mesh.vertexCount == 0 || materials.Length == 0) continue;
                Matrix4x4 matrix = toRoot * child.localToWorldMatrix;
                ExtendBounds(matrix, mesh.bounds, draws.Count == 0);
                draws.Add(new MeshDraw(mesh, materials, matrix));
            }
            if (draws.Count == 0) status = "No supported renderer with a mesh and material was found for preview.";
            if (limited) status = draws.Count == 0 ? "This source exceeds the skinned preview limit." : "Preview shows a subset within the renderer and skinning limits.";
        }

        private static bool IsActiveUnderRoot(Transform node, Transform root)
        {
            for (; node != root; node = node.parent)
                if (!node.gameObject.activeSelf) return false;
            return true;
        }

        private void ExtendBounds(Matrix4x4 matrix, Bounds local, bool first)
        {
            if (first) bounds = new Bounds(matrix.MultiplyPoint3x4(local.min), Vector3.zero);
            for (int x = 0; x <= 1; x++)
            for (int y = 0; y <= 1; y++)
            for (int z = 0; z <= 1; z++)
                bounds.Encapsulate(matrix.MultiplyPoint3x4(local.min + Vector3.Scale(local.size, new Vector3(x, y, z))));
        }

        /// <summary>Renders one editor viewport with orbit, zoom, a metre grid and the source root. Returns true when user input changed the camera.</summary>
        internal bool Draw(Rect rect)
        {
            if (draws.Count == 0)
            {
                EditorGUI.HelpBox(rect, status, MessageType.Info);
                return false;
            }
            Event current = Event.current;
            if (rect.Contains(current.mousePosition))
            {
                if (current.type == EventType.MouseDrag && current.button == 0)
                {
                    yaw += current.delta.x;
                    pitch = Mathf.Clamp(pitch + current.delta.y, -10f, 80f);
                    current.Use();
                    return true;
                }
                if (current.type == EventType.ScrollWheel)
                {
                    zoom = Mathf.Clamp(zoom * Mathf.Exp(current.delta.y * 0.045f), 0.5f, 3f);
                    current.Use();
                    return true;
                }
            }
            if (current.type != EventType.Repaint || rect.width <= 1 || rect.height <= 1) return false;

            renderer ??= new PreviewRenderUtility();
            Camera camera = renderer.camera;
            float span = Mathf.Max(0.1f, bounds.extents.magnitude);
            float distance = span * 3.5f * zoom * Mathf.Max(1f, rect.height / rect.width);
            Quaternion orbit = Quaternion.Euler(pitch, yaw, 0);
            camera.transform.SetPositionAndRotation(bounds.center - orbit * Vector3.forward * distance, orbit);
            camera.fieldOfView = 40f;
            camera.nearClipPlane = Mathf.Max(0.001f, distance - span * 2f);
            camera.farClipPlane = distance + span * 4f;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.24f, 0.26f, 0.28f);
            renderer.lights[0].transform.rotation = Quaternion.Euler(40, 35, 0);
            renderer.lights[0].intensity = 1.25f;
            renderer.BeginPreview(rect, GUIStyle.none);
            try
            {
                foreach (MeshDraw draw in draws)
                {
                    int count = Mathf.Min(draw.Mesh.subMeshCount, draw.Materials.Length);
                    for (int i = 0; i < count; i++)
                        if (draw.Materials[i] != null) renderer.DrawMesh(draw.Mesh, draw.Transform, draw.Materials[i], i, null);
                }
                renderer.Render(true, false);
            }
            finally
            {
                var image = renderer.EndPreview();
                if (image != null) GUI.DrawTexture(rect, image, ScaleMode.StretchToFill, false);
            }
            DrawGrid(rect, camera, span);
            if (status != null) GUI.Label(rect, status, EditorStyles.wordWrappedMiniLabel);
            return false;
        }

        private static void DrawGrid(Rect rect, Camera camera, float span)
        {
            // Project the ground guides over the render, with bounded line count at any asset size.
            float step = Mathf.Max(0.1f, Mathf.Pow(10f, Mathf.Floor(Mathf.Log10(span))));
            float extent = step * 4f;
            GUI.BeginGroup(rect);
            Handles.BeginGUI();
            using (new Handles.DrawingScope(new Color(0.77f, 0.82f, 0.86f, 0.38f)))
            {
                for (int i = -4; i <= 4; i++)
                {
                    float axis = i * step;
                    DrawLine(new Vector3(axis, 0, -extent), new Vector3(axis, 0, extent));
                    DrawLine(new Vector3(-extent, 0, axis), new Vector3(extent, 0, axis));
                }
            }
            using (new Handles.DrawingScope(Color.yellow))
            {
                DrawLine(Vector3.left * step * 0.2f, Vector3.right * step * 0.2f);
                DrawLine(Vector3.back * step * 0.2f, Vector3.forward * step * 0.2f);
            }
            Handles.EndGUI();
            GUI.Label(new Rect(5, rect.height - 20, rect.width - 10, 18), $"Grid {step:G} m · yellow root", EditorStyles.whiteMiniLabel);
            GUI.EndGroup();

            void DrawLine(Vector3 a, Vector3 b)
            {
                Vector3 u = camera.WorldToViewportPoint(a);
                Vector3 v = camera.WorldToViewportPoint(b);
                if (u.z < camera.nearClipPlane || v.z < camera.nearClipPlane) return;
                Handles.DrawLine(new Vector3(u.x * rect.width, (1f - u.y) * rect.height),
                    new Vector3(v.x * rect.width, (1f - v.y) * rect.height));
            }
        }

        /// <summary>Releases the preview camera and pose meshes; leaves imported assets unchanged.</summary>
        public void Dispose()
        {
            renderer?.Cleanup();
            renderer = null;
            foreach (var mesh in ownedMeshes) UnityEngine.Object.DestroyImmediate(mesh);
            ownedMeshes.Clear();
            draws.Clear();
        }
    }
}
