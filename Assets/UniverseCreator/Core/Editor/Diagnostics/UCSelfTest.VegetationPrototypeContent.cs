// UC-T06-13: synthetic geometry verifies real inspector/reference owners; it supplies no visual/device or redistributed-art claim.
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator.Editor.Inspectors;
using UniverseCreator.Editor.Utilities;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private static void TestVegetationPrototypeContent()
        {
            TestSavedVegetationMeshSource();
            var root = new GameObject("UC prototype content acceptance"); root.SetActive(false);
            var prototype = new GameObject("Offset root prototype"); prototype.SetActive(false); prototype.transform.localScale = new Vector3(1, 2, 1);
            var shape = GameObject.CreatePrimitive(PrimitiveType.Cube); shape.transform.SetParent(prototype.transform, false); shape.transform.localPosition = Vector3.up * 2;
            var material = new Material(Shader.Find("UniverseCreator/VegetationLit")); shape.GetComponent<Renderer>().sharedMaterial = material;
            var texture = new Texture2D(2, 2); var invalidMesh = new Mesh();
            var invalid = new GameObject("Missing normal prototype"); invalid.SetActive(false);
            var groupRoot = new GameObject("Missing LOD renderer prototype"); groupRoot.SetActive(false);
            VegetationPrototypeReference.Result reference = null;
            Scene previous = SceneManager.GetActiveScene();
            try
            {
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                world.scatterLibrary.trees.Add(new TreePrototypeDef { prefab = prototype });
                world.scatterLibrary.shrubs.Add(new ShrubPrototypeDef { prefab = prototype });
                world.scatterLibrary.objects.Add(new ObjectPrototypeDef { prefab = prototype });
                world.scatterLibrary.details.Add(new DetailPrototypeDef { billboardTexture = texture });
                world.scatterLibrary.objects.Add(new ObjectPrototypeDef());
                material.SetFloat("_PivotHeight", 123); material.SetFloat("_OcclusionFromVertexColor", 1);
                string worldBefore = EditorJsonUtility.ToJson(world), materialBefore = EditorJsonUtility.ToJson(material);
                var report = UCVegetationValidation.InspectPrototypeContent(world.scatterLibrary);
                Check(report.prototypes.Count == 5 && report.errors == 1 && report.prototypes.Last().source == null &&
                    report.prototypes.Last().notes.Any(n => n.Contains("cannot render")),
                    "UC-T06-13 actual prototype inspection retains and explains empty buyer slots without renumbering valid content.");
                var tree = report.prototypes.First();
                Check(Mathf.Abs(tree.baseY - 1.5f) < 0.001f && Mathf.Abs(tree.heightM - 2) < 0.001f && !tree.invalid,
                    "UC-T06-13 actual native contact/height owners measure offset pivots and apply authored root scale exactly once.");
                Check(tree.notes.Any(n => n.Contains("differs from this mesh-local Y span")) && tree.notes.Any(n => n.Contains("wind weights use mesh-local height")) &&
                    tree.notes.Any(n => n.Contains("Vertex-colour AO")),
                    "UC-T06-13 inspected UC shader contracts distinguish mesh-height wind anchoring from missing vertex-colour AO.");
                Check(tree.notes.Any(n => n.Contains("wind anchoring assumes Y zero")) &&
                    report.prototypes[1].notes.Any(n => n.Contains("differs from the Shrub wind model")),
                    "UC-T06-13 mesh-local wind base and per-category material mismatch produce guidance without altering borrowed materials.");
                var offsetDetails = new ScatterPrototypeLibrary(); offsetDetails.details.Add(new DetailPrototypeDef { prefabMesh = prototype });
                var offsetReport = UCVegetationValidation.InspectPrototypeContent(offsetDetails);
                Check(offsetReport.errors == 1 && offsetReport.prototypes[0].notes.Any(n => n.Contains("base at root-local Y zero")),
                    "UC-T06-13 native detail validation rejects offset mesh bases that native placement cannot correct.");
                invalidMesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }; invalidMesh.triangles = new[] { 0, 1, 2 }; invalidMesh.RecalculateBounds();
                invalid.AddComponent<MeshFilter>().sharedMesh = invalidMesh; invalid.AddComponent<MeshRenderer>().sharedMaterial = material;
                var malformed = new ScatterPrototypeLibrary(); malformed.objects.Add(new ObjectPrototypeDef { prefab = invalid });
                var bad = UCVegetationValidation.InspectPrototypeContent(malformed);
                Check(bad.errors == 1 && bad.prototypes[0].notes.Any(n => n.Contains("no normal attribute")),
                    "UC-T06-13 actual mesh normal-attribute validation identifies invalid content without generating replacement normals.");
                var lod = groupRoot.AddComponent<LODGroup>(); lod.SetLODs(new[] { new LOD(0.5f, new Renderer[] { null }) });
                Check(UCPrefabIntegrity.InspectPrototype(groupRoot).Any(f => f.Kind == UCPrefabIntegrity.Kind.NullRenderer),
                    "UC-T06-13 selected-prototype inspection reuses the existing native LOD renderer defect check.");
                reference = VegetationPrototypeReference.Create(world, false);
                Check(reference.scene.IsValid() && reference.scene.isLoaded && reference.modelCount == 3 && reference.detailCount == 1 &&
                    reference.root.GetComponentsInChildren<Camera>(true).Length == 3,
                    "UC-T06-13 Editor APIs create a bounded tree/shrub/object gallery, native detail patch and close/medium/far reference cameras.");
                var renderers = reference.root.GetComponentsInChildren<MeshRenderer>(true);
                Check(renderers.Length == 3 && renderers.All(r => Mathf.Abs(r.bounds.min.y) < 0.005f) &&
                    reference.ground.GetDetailLayer(2, 20, 1, 1, 0)[0, 0] == 8,
                    "UC-T06-13 reference copies use actual final-ground root seating and declared per-square-metre native detail counts.");
                Check(reference.evidence.text.Contains("licences have not been verified") && reference.evidence.text.Contains("20/60/160") &&
                    EditorJsonUtility.ToJson(world) == worldBefore && EditorJsonUtility.ToJson(material) == materialBefore,
                    "UC-T06-13 reference evidence keeps content/licence limits explicit and never mutates source world/material authoring or runs a graph.");
                reference.Dispose(); reference = null;
                Check(prototype != null && material != null && texture != null, "UC-T06-13 reference cleanup retains borrowed source prototypes/materials/textures.");
                var many = new ScatterPrototypeLibrary(); for (int i = 0; i < 257; i++) many.objects.Add(new ObjectPrototypeDef());
                var bounded = UCVegetationValidation.InspectPrototypeContent(many);
                Check(bounded.truncated && bounded.prototypes.Count == 256, "UC-T06-13 content inspection reports its 256-slot work envelope explicitly.");
            }
            catch (Exception error) { Check(false, "UC-T06-13 prototype/reference acceptance exception: " + error); }
            finally
            {
                reference?.Dispose();
                if (previous.IsValid() && previous.isLoaded) SceneManager.SetActiveScene(previous);
                UnityEngine.Object.DestroyImmediate(root); UnityEngine.Object.DestroyImmediate(prototype); UnityEngine.Object.DestroyImmediate(invalid);
                UnityEngine.Object.DestroyImmediate(groupRoot); UnityEngine.Object.DestroyImmediate(invalidMesh);
                UnityEngine.Object.DestroyImmediate(texture); UnityEngine.Object.DestroyImmediate(material);
            }
        }

        private static void TestSavedVegetationMeshSource()
        {
            string folder = AssetDatabase.GenerateUniqueAssetPath("Assets/UC_Task39_MeshSource_Test");
            string folderId = AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            if (string.IsNullOrEmpty(folderId)) throw new InvalidOperationException("Could not create the isolated plant source fixture folder.");
            var data = new TerrainData();
            try
            {
                var shader = Shader.Find("UniverseCreator/VegetationLit");
                var bark = new Material(shader);
                var leaf = new Material(shader);
                AssetDatabase.CreateAsset(bark, folder + "/Bark.mat");
                AssetDatabase.CreateAsset(leaf, folder + "/Leaf.mat");
                var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.up, Vector3.right, Vector3.forward } };
                mesh.subMeshCount = 2;
                mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
                mesh.SetTriangles(new[] { 0, 3, 1 }, 1);
                mesh.RecalculateNormals();
                mesh.RecalculateBounds();
                AssetDatabase.CreateAsset(mesh, folder + "/Tree.asset");

                Check(VegetationMeshSource.Validate(mesh, new[] { bark, null }, false)?.Contains("slot 2") == true,
                    "Task 39.2 validates the missing material by submesh slot before assignment.");
                Check(VegetationMeshSource.Validate(mesh, new[] { bark, leaf }, true)?.Contains("single-submesh") == true,
                    "Task 39.2 directs a multi-material mesh away from the single-submesh detail authoring path.");

                string treePath = folder + "/Tree.prefab";
                GameObject tree = VegetationMeshSource.Save(mesh, new[] { bark, leaf }, false, treePath, out string problem);
                Check(tree != null && problem == null, "Task 39.2 saves a renderable woody prototype. " + problem);
                if (tree == null) return;
                AssetDatabase.ImportAsset(treePath, ImportAssetOptions.ForceSynchronousImport);
                tree = AssetDatabase.LoadAssetAtPath<GameObject>(treePath);
                var renderer = tree.GetComponent<MeshRenderer>();
                Check(tree.GetComponent<MeshFilter>().sharedMesh == mesh && renderer.sharedMaterials.SequenceEqual(new[] { bark, leaf }),
                    "Task 39.2 the saved prefab reloads with its borrowed mesh and ordered materials.");
                Check(VegetationMeshSource.Save(mesh, new[] { leaf, bark }, false, treePath, out _) == null,
                    "Task 39.2 an existing prefab cannot be overwritten from the mesh form.");

                var detailMesh = UnityEngine.Object.Instantiate(mesh);
                detailMesh.subMeshCount = 1;
                AssetDatabase.CreateAsset(detailMesh, folder + "/Detail.asset");
                GameObject detail = VegetationMeshSource.Save(detailMesh, new[] { leaf }, true, folder + "/Detail.prefab", out problem);
                Check(detail != null && problem == null, "Task 39.2 saves a native mesh detail source. " + problem);
                if (detail == null) return;

                var billboard = new Texture2D(2, 2);
                AssetDatabase.CreateAsset(billboard, folder + "/Billboard.asset");
                var detailDefinition = new DetailPrototypeDef { prefabMesh = detail, billboardTexture = billboard, useInstancing = true };
                var library = new ScatterPrototypeLibrary();
                library.trees.Add(new TreePrototypeDef { prefab = tree });
                library.details.Add(detailDefinition);
                ScatterApplier.ApplyPrototypes(data, library);
                Check(data.treePrototypes.Length == 1 && data.treePrototypes[0].prefab == tree &&
                    data.detailPrototypes.Length == 1 && data.detailPrototypes[0].prototype == detail && data.detailPrototypes[0].usePrototypeMesh,
                    "Task 39.2 the placement owner registers the saved tree and detail mesh with native Terrain.");
                string persistentId = detailDefinition.persistentId;
                detailDefinition.prefabMesh = null;
                ScatterApplier.ApplyPrototypes(data, library);
                Check(data.detailPrototypes.Length == 1 && data.detailPrototypes[0].prototypeTexture == billboard &&
                    detailDefinition.RenderSource == billboard && detailDefinition.persistentId == persistentId,
                    "Task 39.2 switching to billboard keeps the detail identity and agrees with the production native source.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(data);
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
