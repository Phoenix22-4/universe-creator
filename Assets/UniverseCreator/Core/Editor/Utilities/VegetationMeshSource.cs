using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UniverseCreator.Editor.Utilities
{
    // Task 39.2: use a saved Unity prefab so native terrain and scatter share the same source.
    internal static class VegetationMeshSource
    {
        /// <summary>Checks the persistent mesh and its material slots before authoring a scatter source.</summary>
        /// <param name="mesh">Project mesh or imported mesh subasset with drawable triangles and normals.</param>
        /// <param name="materials">Project materials in mesh submesh order.</param>
        /// <param name="nativeDetail">Whether Unity Terrain will render the mesh as a detail.</param>
        /// <returns>An actionable issue, or null when the source can be saved.</returns>
        internal static string Validate(Mesh mesh, IReadOnlyList<Material> materials, bool nativeDetail)
        {
            if (mesh == null || !AssetDatabase.Contains(mesh)) return "Assign a Mesh from the Project window.";
            if (mesh.vertexCount == 0 || mesh.subMeshCount == 0) return "The mesh needs drawable geometry.";
            if (!mesh.HasVertexAttribute(VertexAttribute.Normal)) return "Import or calculate vertex normals on the source mesh.";
            Bounds bounds = mesh.bounds;
            if (!TerrainSystem.ScatterApplier.Finite(bounds.min) || !TerrainSystem.ScatterApplier.Finite(bounds.max) || bounds.size.y <= 0f)
                return "The mesh needs finite bounds and a positive height.";
            if (nativeDetail && mesh.subMeshCount != 1) return "Use a single-submesh mesh for a Terrain detail. Trees and shrubs accept multiple material slots.";
            if (nativeDetail && Mathf.Abs(bounds.min.y) > 0.005f) return "Move the detail mesh base to local Y = 0 m before importing it.";
            if (materials == null || materials.Count != mesh.subMeshCount) return "Assign one material per submesh.";
            for (int slot = 0; slot < mesh.subMeshCount; slot++)
            {
                if (mesh.GetTopology(slot) != MeshTopology.Triangles || mesh.GetIndexCount(slot) == 0)
                    return $"Submesh {slot + 1} needs a triangle surface.";
                Material material = materials[slot];
                if (material == null || !AssetDatabase.Contains(material) || material.shader == null || material.shader.name == "Hidden/InternalErrorShader")
                    return $"Assign a saved material with a valid shader to slot {slot + 1}.";
            }
            return null;
        }

        /// <summary>Saves a static render source with the specified mesh and material assets.</summary>
        /// <param name="mesh">Persistent mesh with drawable triangles and normals.</param>
        /// <param name="materials">Persistent materials in submesh order.</param>
        /// <param name="nativeDetail">Whether Unity Terrain will render the mesh as a detail.</param>
        /// <param name="path">Unused .prefab path under the project's Assets folder.</param>
        /// <param name="problem">Validation or save error when the method returns null.</param>
        /// <returns>The persistent prefab root, or null when creation fails.</returns>
        internal static GameObject Save(Mesh mesh, Material[] materials, bool nativeDetail, string path, out string problem)
        {
            problem = Validate(mesh, materials, nativeDetail);
            if (problem != null) return null;
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", System.StringComparison.Ordinal) ||
                !path.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase) ||
                !AssetDatabase.IsValidFolder(Path.GetDirectoryName(path)?.Replace('\\', '/')) ||
                File.Exists(path) || AssetDatabase.LoadMainAssetAtPath(path) != null)
            {
                problem = "Choose a new prefab path in the Assets folder.";
                return null;
            }

            GameObject root = EditorUtility.CreateGameObjectWithHideFlags(Path.GetFileNameWithoutExtension(path), HideFlags.HideInHierarchy,
                typeof(MeshFilter), typeof(MeshRenderer));
            try
            {
                root.GetComponent<MeshFilter>().sharedMesh = mesh;
                root.GetComponent<MeshRenderer>().sharedMaterials = materials;
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                if (prefab == null) problem = "Unity could not save the plant prefab at the selected path.";
                return prefab;
            }
            finally { Object.DestroyImmediate(root); }
        }
    }
}
