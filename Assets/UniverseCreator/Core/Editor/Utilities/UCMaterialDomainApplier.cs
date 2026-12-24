// UC-T40.2–T40.5: commits Material Domain descriptions to real scene consumers.
// The graph and its previews never mutate a scene; this editor-only applier validates
// every selected target and installed renderer feature first, materialises owned
// textures/materials, then lets UCMaterialDomainBinding perform the reversible bind.
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Texturing;
using UniverseCreator.TerrainSystem;
#if UC_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UniverseCreator.Editor.Utilities
{
    /// <summary>Routes evaluated Material Domain products to their production consumers.</summary>
    internal static class UCMaterialDomainApplier
    {
        private sealed class Candidate
        {
            internal MaterialDomainProduct Product;
            internal GameObject Host;
            internal Texture2D Texture;
            internal Material Material;
            internal UCMaterialDomainBinding Binding;
        }

        /// <summary>
        /// Commits every non-preview domain in the bag. Validates all targets before any
        /// world write; returns false and changes nothing when one requirement is missing.
        /// Preview-only products are validated by the node and never committed here.
        /// </summary>
        internal static bool Apply(OutputBag outputs, ProductMemoryBudget memory)
        {
            var candidates = new List<Candidate>();
            bool complete = true;
            if (outputs == null || outputs.materialDomains.Count == 0)
            { Debug.LogWarning("[UC] Material Domain Apply has no domain output."); return false; }

            // Phase 1: validate the output description and its scene consumer without writing anything.
            foreach (var pair in outputs.materialDomains)
            {
                MaterialDomainProduct product = pair.Value;
                if (product == null || product.PreviewOnly) continue;
                product.notices.Clear();
                GameObject host = ResolveTarget(product);
                if (host == null)
                { product.notices.Add("Material Domain " + product.Domain + " has no scene target."); complete = false; continue; }
                try { product.Validate(); }
                catch (ArgumentException error) { product.notices.Add(error.Message); complete = false; continue; }
                TextureRef resolved = product.ResolveTexture();
                Texture2D texture = resolved != null ? resolved.texture : null;
                if (!UCMaterialDomainBinding.CanBind(host, product.Domain, texture, null, null,
                    product.OverrideForeignCookie, out string problem))
                { product.notices.Add(problem); complete = false; continue; }
                candidates.Add(new Candidate { Product = product, Host = host, Texture = texture });
            }
            if (candidates.Count == 0 && complete)
            { Debug.LogWarning("[UC] Material Domain Apply has only preview-only outputs; enable Apply on the node to commit."); return false; }

            // Phase 2: materialise the materials and textures the chosen consumers read.
            if (complete)
                foreach (Candidate candidate in candidates)
                    if (!TryResolveMaterial(candidate, memory, out string problem))
                    { candidate.Product.notices.Add(problem); complete = false; }
            if (!complete) { Report(outputs); return false; }

            // Phase 3: bind. A failure restores every binding this call changed so no partial world remains.
            var applied = new List<UCMaterialDomainBinding>();
            foreach (Candidate candidate in candidates)
            {
                if (!TryBind(candidate, applied))
                {
                    for (int i = applied.Count - 1; i >= 0; i--) applied[i].RestoreDomain();
                    Report(outputs);
                    return false;
                }
                applied.Add(candidate.Binding);
            }
            Report(outputs);
            return true;
        }

        private static GameObject ResolveTarget(MaterialDomainProduct product)
        {
            if (product.Target != null) return product.Target;
            return string.IsNullOrEmpty(product.TargetName) ? null : GameObject.Find(product.TargetName);
        }

        private static bool TryResolveMaterial(Candidate candidate, ProductMemoryBudget memory, out string problem)
        {
            problem = null;
            MaterialDomainProduct product = candidate.Product;
            if (product.Domain == MaterialDomain.LightMask || product.Domain == MaterialDomain.FogVolume ||
                product.Domain == MaterialDomain.CameraPost) return true;

            string folder = UCTextureGraphApplier.EnsureFolder(product.OutputFolder);
            if (folder == null)
            { problem = "Material Domain output folder is not under Assets: " + product.OutputFolder; return false; }
            Shader shader = ResolveShader(product.Domain);
            if (shader == null)
            { problem = "Material Domain " + product.Domain + " has no supported shader in this project."; return false; }

            string targetName = candidate.Host.name;
            string assetName = "UC_Domain_" + product.Domain + "_" + targetName.Replace(' ', '_');
            string path = folder + "/" + assetName + ".mat";
            string scope = "domain|" + assetName;
            try
            {
                if (product.Surface != null)
                    UCTextureGraphApplier.PersistDomainTextures(product.Surface, folder, scope, memory);
                TextureRef resolved = product.ResolveTexture();
                if (resolved != null && resolved.isGenerated)
                    UCTextureGraphApplier.PersistGeneratedTexture(resolved, folder, scope + "|input", memory);

                Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (material == null) { material = new Material(shader); AssetDatabase.CreateAsset(material, path); }
                else if (material.shader != shader) material.shader = shader;

                Texture2D texture = resolved != null ? resolved.texture : null;
                if (texture != null)
                {
                    resolved.Apply();
                    if (material.HasProperty(product.TextureProperty)) material.SetTexture(product.TextureProperty, texture);
                    if (material.HasProperty("_MainTex")) material.SetTexture("_MainTex", texture);
                    if (material.HasProperty("_BaseMap")) material.SetTexture("_BaseMap", texture);
                }
                Color tinted = product.Tint;
                tinted.a *= product.Opacity;
                if (material.HasProperty(product.ColorProperty)) material.SetColor(product.ColorProperty, tinted);
                if (material.HasProperty("_Color")) material.SetColor("_Color", tinted);
                if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", tinted);
                if (material.HasProperty("_DecalOpacity")) material.SetFloat("_DecalOpacity", product.Opacity);
                if (product.Surface != null) ShaderOutputDescriptor.ApplyParameters(product.Surface, material);
                EditorUtility.SetDirty(material);
                candidate.Texture = texture;
                candidate.Material = material;
                return true;
            }
            catch (Exception error)
            { problem = "Material Domain " + product.Domain + " resources: " + error.Message; return false; }
        }

        private static bool TryBind(Candidate candidate, List<UCMaterialDomainBinding> applied)
        {
            MaterialDomainProduct product = candidate.Product;
            var binding = candidate.Host.GetComponent<UCMaterialDomainBinding>();
            bool added = binding == null;
            if (added) binding = Undo.AddComponent<UCMaterialDomainBinding>(candidate.Host);
            else Undo.RecordObject(binding, "Apply Material Domain");

            binding.domain = product.Domain;
            binding.texture = candidate.Texture;
            binding.material = candidate.Material;
            binding.tint = product.Tint;
            binding.opacity = product.Opacity;
            binding.intensity = product.Intensity;
            binding.falloff = product.Falloff;
            binding.size = product.Size;
            binding.overrideForeignCookie = product.OverrideForeignCookie;
            binding.meshRenderer = candidate.Host.GetComponent<MeshRenderer>();
            binding.canvasRenderer = candidate.Host.GetComponent<CanvasRenderer>();
            binding.targetCamera = candidate.Host.GetComponent<Camera>();
#if UC_URP
            binding.decalProjector = candidate.Host.GetComponent<DecalProjector>();
#endif
            if (binding.lightingOwner == null) binding.lightingOwner = candidate.Host.GetComponentInParent<UCLightingSystemManager>(true);
            if (binding.weatherOwner == null) binding.weatherOwner = candidate.Host.GetComponentInParent<UCWeatherSystemManager>(true);
            candidate.Binding = binding;
            if (!binding.ApplyDomain())
            {
                product.notices.Add("Material Domain " + product.Domain + " could not bind '" + candidate.Host.name + "'.");
                if (added) Undo.DestroyObjectImmediate(binding); // UC-T40.2: a refused first bind leaves no inert component.
                return false;
            }
            EditorUtility.SetDirty(binding);
            return true;
        }

        private static Shader ResolveShader(MaterialDomain domain)
        {
            switch (domain)
            {
                case MaterialDomain.Decal: return Shader.Find("Universal Render Pipeline/Decal");
                case MaterialDomain.UserInterface: return Shader.Find("UI/Default");
                default: return Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            }
        }

        private static void Report(OutputBag outputs)
        {
            foreach (var pair in outputs.materialDomains)
            {
                MaterialDomainProduct product = pair.Value;
                if (product == null || product.notices.Count == 0) continue;
                Debug.LogWarning("[UC] Material Domain " + product.Domain + ": " + string.Join(" ", product.notices));
                product.notices.Clear();
            }
        }
    }
}
