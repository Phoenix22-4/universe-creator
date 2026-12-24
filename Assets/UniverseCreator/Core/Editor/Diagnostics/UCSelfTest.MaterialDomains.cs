// UC-T40.2–T40.5: registered checks for Material Domain terminals, pre-flight validation,
// owner-side providers and the real graph Run/Apply path.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Texturing;
using UniverseCreator.TerrainSystem;
using UniverseCreator.Editor.Utilities;
using TileData = UniverseCreator.Nodes.TileData; // UC-T40.2: URP also declares a TileData type.
#if UC_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private static void TestMaterialDomains()
        {
            var objects = new List<GameObject>();
            var graphs = new List<UnityEngine.Object>();
            var assets = new List<UnityEngine.Object>();
            var snapshots = new List<GenerationSnapshot>();
            var tiles = new List<TileData>();
            var context = new SnapshotRetirementContext();
            var previousContext = System.Threading.SynchronizationContext.Current;
            string folder = "Assets/UCMaterialDomainAcceptance_" + Guid.NewGuid().ToString("N");
            TextureBakeCache bakeCache = null;
            Texture2D mask = null;
            try
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);

                // Terminal shape and catalog admission.
                var probe = new MaterialDomainOutputNode();
                Port[] inputs = probe.GetInputs(), outputs = probe.GetOutputs();
                Check(inputs.Length == 2 && inputs[0].type == PortType.Texture && inputs[0].direction == PortDirection.Input &&
                    inputs[1].type == PortType.Surface && inputs[1].direction == PortDirection.Input && outputs.Length == 0,
                    "UC-T40.2 Material Domain Output exposes one typed texture and one surface input and no output port.");
                Check(NodeCatalog.All.Exists(entry => entry.type == typeof(MaterialDomainOutputNode)),
                    "UC-T40.2 the reflection catalog admits the Material Domain Output terminal.");

                // Product validation rejects missing requirements before any scene is touched.
                var probeTarget = new GameObject("UC domain validation target"); objects.Add(probeTarget);
                var noTarget = new MaterialDomainProduct(MaterialDomain.UserInterface, null, null, null, string.Empty,
                    Vector3.one, 1f, 1f, 0.25f, Color.white, "_MainTex", "_Color", folder, false, false);
                bool rejectedTarget = false;
                try { noTarget.Validate(); } catch (ArgumentException) { rejectedTarget = true; }
                var noMask = new MaterialDomainProduct(MaterialDomain.LightMask, null, null, probeTarget, string.Empty,
                    Vector3.one, 1f, 1f, 0.25f, Color.white, "_BaseMap", "_BaseColor", folder, false, false);
                bool rejectedMask = false;
                try { noMask.Validate(); } catch (ArgumentException) { rejectedMask = true; }
                Check(rejectedTarget && rejectedMask,
                    "UC-T40.2 domain products reject a missing target and a light mask without a connected image.");

                mask = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp };
                assets.Add(mask);
                var pixels = new Color[16];
                for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) pixels[y * 4 + x] = x < 2 ? Color.black : Color.white;
                mask.SetPixels(pixels); mask.Apply(false, false);

                // Real graph -> Run/Apply -> UI consumer. The graph has no Shader Output, so terrain must stay untouched.
                var uiObject = new GameObject("UC domain ui target"); objects.Add(uiObject);
                var canvas = uiObject.AddComponent<CanvasRenderer>();
                var graph = ScriptableObject.CreateInstance<Graph>(); graphs.Add(graph);
                graph.SetDomain(UCGraphDomain.TextureMaterialShader);
                var sampler = new TextureSamplerNode { id = "domain-sampler", texture = mask, wrapMode = TextureWrapKind.Clamp };
                var output = new MaterialDomainOutputNode
                {
                    id = "domain-output", domain = MaterialDomain.UserInterface, target = uiObject,
                    previewOnly = false, outputFolder = folder, opacity = 0.5f, tint = new Color(0.4f, 0.6f, 0.8f, 1f)
                };
                graph.nodes.Add(sampler); graph.nodes.Add(output);
                graph.connections.Add(new Connection(sampler.id, 0, output.id, 0));

                var terrainData = new TerrainData { heightmapResolution = 33, size = new Vector3(32, 100, 32) };
                assets.Add(terrainData);
                var terrainObject = UnityEngine.Terrain.CreateTerrainGameObject(terrainData);
                objects.Add(terrainObject);
                var terrain = terrainObject.GetComponent<UnityEngine.Terrain>();
                Material initialTerrainMaterial = terrain.materialTemplate;
                // UC-T40.2: a domain Apply must preserve every accepted terrain sample, not only the material.
                float[,] initialHeights = terrainData.GetHeights(0, 0, terrainData.heightmapResolution, terrainData.heightmapResolution);
                bakeCache = new TextureBakeCache();
                using (var bake = new TextureGraphBake(graph, terrain, null, 129, bakeCache))
                {
                    var timeout = Stopwatch.StartNew();
                    while (!bake.IsComplete && timeout.Elapsed.TotalSeconds < 10) bake.Pump();
                    var binding = uiObject.GetComponent<UCMaterialDomainBinding>();
                    Material applied = canvas.GetMaterial();
                    Check(bake.IsComplete && bake.Succeeded && bake.AppliedRegions == 1 && terrain.materialTemplate == initialTerrainMaterial,
                        "UC-T40.2 a Material Domain graph runs through the production Apply path and leaves accepted terrain materials untouched.");
                    float[,] appliedHeights = terrainData.GetHeights(0, 0, terrainData.heightmapResolution, terrainData.heightmapResolution);
                    bool heightsSame = initialHeights.GetLength(0) == appliedHeights.GetLength(0) &&
                        initialHeights.GetLength(1) == appliedHeights.GetLength(1);
                    if (heightsSame)
                        for (int y = 0; y < initialHeights.GetLength(0) && heightsSame; y++)
                            for (int x = 0; x < initialHeights.GetLength(1); x++)
                                if (!initialHeights[y, x].Equals(appliedHeights[y, x])) { heightsSame = false; break; }
                    Check(heightsSame,
                        "UC-T40.2 a domain Apply preserves every accepted terrain height sample.");
                    Check(binding != null && binding.domain == MaterialDomain.UserInterface && applied != null &&
                        AssetDatabase.GetAssetPath(applied) == folder + "/UC_Domain_UserInterface_UC_domain_ui_target.mat",
                        "UC-T40.5 Run/Apply materialises the UI shader recipe and binds it to the real CanvasRenderer.");
                    Check(applied != null && Mathf.Approximately(applied.GetColor("_Color").a, 0.5f) && applied.HasProperty("_MainTex"),
                        "UC-T40.5 the applied UI material carries the authored opacity and texture property.");
                    if (binding != null) binding.RestoreDomain();
                    Check(canvas.GetMaterial() == null,
                        "UC-T40.5 restoring a UI binding returns the CanvasRenderer to its saved material and texture.");
                }

                // Preview/evaluation still publishes the domain description without a scene write.
                var previewObject = new GameObject("UC domain preview target"); objects.Add(previewObject);
                previewObject.AddComponent<CanvasRenderer>();
                var previewGraph = ScriptableObject.CreateInstance<Graph>(); graphs.Add(previewGraph);
                previewGraph.SetDomain(UCGraphDomain.TextureMaterialShader);
                var previewSampler = new TextureSamplerNode { id = "domain-preview-sampler", texture = mask };
                var previewOutput = new MaterialDomainOutputNode
                { id = "domain-preview-output", domain = MaterialDomain.UserInterface, target = previewObject, outputFolder = folder };
                previewGraph.nodes.Add(previewSampler); previewGraph.nodes.Add(previewOutput);
                previewGraph.connections.Add(new Connection(previewSampler.id, 0, previewOutput.id, 0));
                var snapshot = GenerationSnapshot.CaptureForDomains(previewGraph,
                    NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
                snapshots.Add(snapshot);
                var tile = new TileData(Coord.Zero, new CoordRect(0, 0, 3, 3), Vector3.zero, new Vector3(32, 100, 32), 100);
                tile.AttachMemory(new ProductMemoryBudget(64L * 1024 * 1024)); tiles.Add(tile);
                tile.RetainGenerationInputs(snapshot);
                var evaluation = new IncrementalGraphEvaluation(snapshot.Graph, tile, new StopToken(),
                    snapshot.Graph.GetNodeById(previewOutput.id));
                while (evaluation.StepNext()) { }
                Check(evaluation.IsComplete && tile.outputs.materialDomains.ContainsKey(MaterialDomain.UserInterface) &&
                    tile.outputs.materialDomains[MaterialDomain.UserInterface].PreviewOnly &&
                    tile.GetCached(previewOutput.id, 0) is TextureRef && previewObject.GetComponent<UCMaterialDomainBinding>() == null,
                    "UC-T40.2 evaluating a preview-only domain publishes the description and decoded image without touching the scene.");

                // Save/reopen: node identity, wire and every authored domain field survive an asset round-trip.
                var serialGraph = ScriptableObject.CreateInstance<Graph>(); graphs.Add(serialGraph);
                serialGraph.SetDomain(UCGraphDomain.TextureMaterialShader);
                var serialSampler = new TextureSamplerNode { id = "domain-serial-sampler" };
                var serialOutput = new MaterialDomainOutputNode
                {
                    id = "domain-serial-output", domain = MaterialDomain.MeshSurface, targetName = "UC domain ui target",
                    previewOnly = false, outputFolder = folder, opacity = 0.35f,
                    tint = new Color(0.2f, 0.4f, 0.6f, 0.8f), size = new Vector3(6f, 2f, 9f),
                    textureProperty = "_BaseMap", colorProperty = "_BaseColor"
                };
                serialGraph.nodes.Add(serialSampler); serialGraph.nodes.Add(serialOutput);
                serialGraph.connections.Add(new Connection(serialSampler.id, 0, serialOutput.id, 0));
                Graph savedGraph = GraphAssetUtility.SaveAsset(UnityEngine.Object.Instantiate(serialGraph), folder, "UC_DomainGraph");
                string savedPath = AssetDatabase.GetAssetPath(savedGraph);
                AssetDatabase.ImportAsset(savedPath, ImportAssetOptions.ForceUpdate);
                Graph reopened = AssetDatabase.LoadAssetAtPath<Graph>(savedPath);
                var reopenedNode = reopened != null
                    ? reopened.nodes.Find(node => node is MaterialDomainOutputNode) as MaterialDomainOutputNode : null;
                Check(reopened != null && reopenedNode != null && reopenedNode.id == serialOutput.id &&
                    reopenedNode.domain == MaterialDomain.MeshSurface && reopenedNode.targetName == "UC domain ui target" &&
                    !reopenedNode.previewOnly && Mathf.Approximately(reopenedNode.opacity, 0.35f) &&
                    reopenedNode.size == new Vector3(6f, 2f, 9f) && reopened.connections.Count == 1 &&
                    reopened.connections[0].targetNodeId == serialOutput.id,
                    "UC-T40.2 a saved domain graph reopens with its node identity, wire and authored domain settings intact.");

                // Pre-flight: one unusable consumer refuses the whole bag instead of partially updating the world.
                var secondCanvasObject = new GameObject("UC domain ui preflight"); objects.Add(secondCanvasObject);
                var secondCanvas = secondCanvasObject.AddComponent<CanvasRenderer>();
                var missingMesh = new GameObject("UC domain no mesh"); objects.Add(missingMesh);
                var good = new MaterialDomainProduct(MaterialDomain.UserInterface, new TextureRef(mask), null, secondCanvasObject,
                    string.Empty, new Vector3(10, 4, 10), 1f, 1f, 0.25f, Color.white, "_MainTex", "_Color", folder, false, false);
                var bad = new MaterialDomainProduct(MaterialDomain.MeshSurface, null, null, missingMesh,
                    string.Empty, new Vector3(10, 4, 10), 1f, 1f, 0.25f, Color.white, "_BaseMap", "_BaseColor", folder, false, false);
                var bag = new OutputBag(); bag.SetMaterialDomain(good); bag.SetMaterialDomain(bad);
                bool mixedApplied = UCMaterialDomainApplier.Apply(bag, new ProductMemoryBudget(64L * 1024 * 1024));
                Check(!mixedApplied && secondCanvasObject.GetComponent<UCMaterialDomainBinding>() == null &&
                    secondCanvas.GetMaterial() == null &&
                    !AssetDatabase.LoadAssetAtPath<Material>(folder + "/UC_Domain_UserInterface_UC_domain_ui_preflight.mat"),
                    "UC-T40.2 a deliberately missing mesh consumer refuses the whole Apply without partially updating the scene.");

                // Mesh surface: the Task 39 recipe commits to a compatible assigned mesh material and restores it.
                var meshObject = new GameObject("UC domain mesh target"); objects.Add(meshObject);
                var meshRenderer = meshObject.AddComponent<MeshRenderer>();
                var meshBag = new OutputBag();
                meshBag.SetMaterialDomain(new MaterialDomainProduct(MaterialDomain.MeshSurface,
                    // UC-T40.2: Apply writes the authored sampling intent, so pin clamp before it reaches the shared fixture mask.
                    new TextureRef(mask) { wrap = TextureWrapKind.Clamp }, null,
                    meshObject, string.Empty, new Vector3(4, 4, 4), 1f, 1f, 0.25f, Color.white, "_BaseMap", "_BaseColor",
                    folder, false, false));
                bool meshApplied = UCMaterialDomainApplier.Apply(meshBag, new ProductMemoryBudget(64L * 1024 * 1024));
                Material meshAppliedMaterial = meshRenderer.sharedMaterial;
                Check(meshApplied && meshAppliedMaterial != null &&
                    AssetDatabase.GetAssetPath(meshAppliedMaterial) == folder + "/UC_Domain_MeshSurface_UC_domain_mesh_target.mat" &&
                    meshAppliedMaterial.HasProperty("_BaseMap") && meshAppliedMaterial.GetTexture("_BaseMap") == mask,
                    "UC-T40.2 the shared surface recipe commits to an authored mesh renderer and feeds its base map.");
                var meshBinding = meshObject.GetComponent<UCMaterialDomainBinding>();
                if (meshBinding != null) meshBinding.RestoreDomain();
                Check(meshRenderer.sharedMaterial == null,
                    "UC-T40.2 restoring a mesh surface binding returns the renderer to its saved material.");

                // Light mask: the existing lighting owner pulls the strongest matching mask; sampling is luminance-based.
                var lightingRoot = new GameObject("UC domain lighting"); objects.Add(lightingRoot); lightingRoot.SetActive(false);
                var lighting = lightingRoot.AddComponent<UCLightingSystemManager>();
                var sunObject = new GameObject("UC domain sun"); objects.Add(sunObject);
                sunObject.transform.SetParent(lightingRoot.transform);
                var sun = sunObject.AddComponent<Light>(); sun.type = LightType.Directional;
                lighting.sun = sun;
                var maskObject = new GameObject("UC domain mask target"); objects.Add(maskObject); maskObject.SetActive(false);
                var maskBinding = maskObject.AddComponent<UCMaterialDomainBinding>();
                maskBinding.domain = MaterialDomain.LightMask; maskBinding.texture = mask;
                maskBinding.lightingOwner = lighting; maskBinding.opacity = 0.8f; maskBinding.size = new Vector3(10f, 4f, 10f);
                maskObject.SetActive(true);
                bool maskApplied = maskBinding.ApplyDomain();
                Check(maskApplied && UCLightMaskProvider.TryGet(lighting, out var found) && ReferenceEquals(found, maskBinding) &&
                    maskBinding.LightMaskSpan == new Vector2(10f, 10f),
                    "UC-T40.3 a light mask binds to the existing lighting owner with its authored world-metre span.");
                Check(UCLightMaskProvider.TrySample(mask, 0.125f, 0.125f, out float darkSample) && darkSample < 0.01f &&
                    UCLightMaskProvider.TrySample(mask, 0.875f, 0.125f, out float lightSample) && lightSample > 0.99f,
                    "UC-T40.3 the lighting owner samples the readable mask by bilinear luminance.");
                maskBinding.RestoreDomain();
                Check(!UCLightMaskProvider.TryGet(lighting, out _),
                    "UC-T40.3 restoring a light mask unregisters it from the lighting owner.");

                // Authored lighting wins: a foreign cookie blocks the mask unless its override is enabled.
                var foreignCookie = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp };
                assets.Add(foreignCookie); sun.cookie = foreignCookie;
                bool blockedByCookie = !UCMaterialDomainBinding.CanBind(maskObject, MaterialDomain.LightMask, mask,
                    lighting, null, false, out string cookieProblem);
                bool allowedByOverride = UCMaterialDomainBinding.CanBind(maskObject, MaterialDomain.LightMask, mask,
                    lighting, null, true, out _);
                sun.cookie = null;
                Check(blockedByCookie && !string.IsNullOrEmpty(cookieProblem) && allowedByOverride,
                    "UC-T40.3 an authored foreign light cookie blocks the mask until Override Foreign Cookie is enabled.");

                // Bounded fog: the weather owner blends the strongest enclosing authored volume and restores its own fog.
                var weatherRoot = new GameObject("UC domain weather"); objects.Add(weatherRoot); weatherRoot.SetActive(false);
                var weather = weatherRoot.AddComponent<UCWeatherSystemManager>();
                var fogObject = new GameObject("UC domain fog target"); objects.Add(fogObject); fogObject.SetActive(false);
                var fogBinding = fogObject.AddComponent<UCMaterialDomainBinding>();
                fogBinding.domain = MaterialDomain.FogVolume; fogBinding.weatherOwner = weather;
                fogBinding.tint = new Color(0.2f, 0.3f, 0.4f, 1f); fogBinding.opacity = 1f; fogBinding.intensity = 0.05f;
                fogBinding.falloff = 0.2f; fogBinding.size = new Vector3(10f, 4f, 10f);
                fogObject.SetActive(true);
                bool fogApplied = fogBinding.ApplyDomain();
                bool insideBlend = UCFogVolumeProvider.TryBlend(weather, new Vector3(0f, 1f, 0f), Color.black, 0.001f,
                    out Color fogColor, out float fogDensity);
                bool outsideBlend = UCFogVolumeProvider.TryBlend(weather, new Vector3(100f, 0f, 0f), Color.black, 0.001f,
                    out _, out _);
                Check(fogApplied && insideBlend && fogDensity > 0.04f && fogColor.r > 0.1f && !outsideBlend,
                    "UC-T40.4 a bounded fog volume blends inside its world bounds and leaves the camera untouched outside them.");

                // Overlap: the strongest enclosing volume wins, and both release their own bounds.
                var overlapObject = new GameObject("UC domain fog overlap"); objects.Add(overlapObject); overlapObject.SetActive(false);
                var overlapBinding = overlapObject.AddComponent<UCMaterialDomainBinding>();
                overlapBinding.domain = MaterialDomain.FogVolume; overlapBinding.weatherOwner = weather;
                overlapBinding.tint = new Color(0.9f, 0.1f, 0.1f, 1f); overlapBinding.opacity = 1f;
                overlapBinding.intensity = 0.05f; overlapBinding.falloff = 0.2f; overlapBinding.size = new Vector3(10f, 4f, 10f);
                overlapObject.SetActive(true);
                bool overlapApplied = overlapBinding.ApplyDomain();
                fogBinding.opacity = 0.8f; // the stronger registered volume must win
                bool overlapBlend = UCFogVolumeProvider.TryBlend(weather, Vector3.zero, Color.black, 0.001f,
                    out Color overlapColor, out _);
                fogBinding.opacity = 1f;
                Check(overlapApplied && overlapBlend && overlapColor.r > 0.8f && overlapColor.g < 0.2f,
                    "UC-T40.4 overlapping bounded fog volumes blend only the strongest enclosing volume.");
                overlapBinding.RestoreDomain();
                Check(overlapObject.GetComponent<BoxCollider>() == null,
                    "UC-T40.4 restoring the overlapping volume retires its trigger bounds.");

                fogBinding.RestoreDomain();
                Check(!UCFogVolumeProvider.TryBlend(weather, Vector3.zero, Color.black, 0.001f, out _, out _) &&
                    fogObject.GetComponent<BoxCollider>() == null,
                    "UC-T40.4 restoring a fog volume unregisters it and retires the trigger bounds it created.");

                // Camera post: either a real local volume or a precise installed-renderer diagnostic, never a partial write.
                var cameraObject = new GameObject("UC domain camera target"); objects.Add(cameraObject); cameraObject.SetActive(false);
                cameraObject.AddComponent<Camera>();
                var postBinding = cameraObject.AddComponent<UCMaterialDomainBinding>();
                postBinding.domain = MaterialDomain.CameraPost; postBinding.opacity = 0.5f; postBinding.falloff = 0.3f;
                postBinding.size = new Vector3(10f, 4f, 10f);
                cameraObject.SetActive(true);
                bool postApplied = postBinding.ApplyDomain();
                if (postApplied)
                {
                    Check(cameraObject.transform.Find("UC Material Domain Volume") != null,
                        "UC-T40.4 a camera post binds a local URP Volume scoped to the target camera.");
                    postBinding.RestoreDomain();
                    Check(cameraObject.transform.Find("UC Material Domain Volume") == null,
                        "UC-T40.4 restoring a camera post retires its runtime volume and profile.");
                }
                else
                {
                    Check(!string.IsNullOrEmpty(postBinding.LastProblem) &&
                        cameraObject.transform.Find("UC Material Domain Volume") == null,
                        "UC-T40.4 a renderer without post-process data reports the gap without creating a partial volume.");
                    if (!string.IsNullOrEmpty(postBinding.LastProblem))
                        UnityEngine.Debug.Log("UC-T40.4 camera post path: " + postBinding.LastProblem);
                }

                // Decal: report the missing consumer/feature instead of silently binding nothing.
                var decalObject = new GameObject("UC domain decal target"); objects.Add(decalObject); decalObject.SetActive(false);
                var decalBinding = decalObject.AddComponent<UCMaterialDomainBinding>();
                decalBinding.domain = MaterialDomain.Decal; decalBinding.size = new Vector3(2f, 1f, 2f);
                decalObject.SetActive(true);
#if UC_URP
                Check(!decalBinding.ApplyDomain() && !string.IsNullOrEmpty(decalBinding.LastProblem) &&
                    decalObject.GetComponent<DecalProjector>() == null,
                    "UC-T40.3 a decal without its projector or renderer feature reports the requirement and adds nothing.");
#else
                Check(!decalBinding.ApplyDomain() && !string.IsNullOrEmpty(decalBinding.LastProblem),
                    "UC-T40.3 a decal domain outside URP reports the missing package support.");
#endif

                // Undo/Redo: Apply is a real editor transaction; Undo restores the consumer and Redo re-applies it.
                var undoObject = new GameObject("UC domain undo target"); objects.Add(undoObject);
                var undoCanvas = undoObject.AddComponent<CanvasRenderer>();
                var undoBag = new OutputBag();
                undoBag.SetMaterialDomain(new MaterialDomainProduct(MaterialDomain.UserInterface,
                    new TextureRef(mask) { wrap = TextureWrapKind.Clamp }, null,
                    undoObject, string.Empty, new Vector3(10, 4, 10), 1f, 1f, 0.25f, Color.white, "_MainTex", "_Color",
                    folder, false, false));
                bool undoApplied = UCMaterialDomainApplier.Apply(undoBag, new ProductMemoryBudget(64L * 1024 * 1024));
                Material undoMaterial = undoCanvas.GetMaterial();
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                bool undone = undoObject.GetComponent<UCMaterialDomainBinding>() == null && undoCanvas.GetMaterial() == null;
                Undo.PerformRedo();
                var redoBinding = undoObject.GetComponent<UCMaterialDomainBinding>();
                Check(undoApplied && undoMaterial != null && undone,
                    "UC-T40.2 Undo of a domain Apply removes the binding and restores the consumer's saved material.");
                Check(redoBinding != null && redoBinding.domain == MaterialDomain.UserInterface && undoCanvas.GetMaterial() != null,
                    "UC-T40.2 Redo re-applies the authored domain recipe to the same consumer.");
                if (redoBinding != null) redoBinding.RestoreDomain();
            }
            finally
            {
                foreach (var tile in tiles) tile.ReleaseProductMemory();
                bakeCache?.Dispose();
                foreach (var snapshot in snapshots) snapshot.Release();
                foreach (var go in objects) if (go != null) UnityEngine.Object.DestroyImmediate(go);
                foreach (var asset in assets) if (asset != null) UnityEngine.Object.DestroyImmediate(asset);
                foreach (var graph in graphs) if (graph != null) UnityEngine.Object.DestroyImmediate(graph);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                System.Threading.SynchronizationContext.SetSynchronizationContext(previousContext);
                context.Drain();
            }
        }
    }
}
