// UC-T40.3/T40.4: shared admission for graph-authored light masks and fog volumes.
// The binding components only register; the existing UC owners (lighting cookie and
// weather/fog) pull the recipe at their own cadence, so neither system writes scene
// state behind the other's back.
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UniverseCreator.Nodes.Texturing;
#if UC_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UniverseCreator.TerrainSystem
{
    /// <summary>UC-T40.3: graph light masks consumed by the directional-cookie owner.</summary>
    internal static class UCLightMaskProvider
    {
        private static readonly List<UCMaterialDomainBinding> masks = new List<UCMaterialDomainBinding>();

        internal static void Register(UCMaterialDomainBinding binding)
        {
            if (binding != null && !masks.Contains(binding)) masks.Add(binding);
        }

        internal static void Unregister(UCMaterialDomainBinding binding)
        {
            masks.Remove(binding);
        }

        /// <summary>Returns the strongest active mask for one lighting owner, or false when none is authored.</summary>
        internal static bool TryGet(UCLightingSystemManager owner, out UCMaterialDomainBinding binding)
        {
            binding = null;
            for (int i = masks.Count - 1; i >= 0; i--)
            {
                UCMaterialDomainBinding candidate = masks[i];
                if (candidate == null || !candidate.isActiveAndEnabled || candidate.domain != MaterialDomain.LightMask ||
                    !ReferenceEquals(candidate.lightingOwner, owner) || candidate.texture == null)
                { if (candidate == null || !candidate.isActiveAndEnabled) masks.RemoveAt(i); continue; }
                if (binding == null || candidate.opacity > binding.opacity) binding = candidate;
            }
            return binding != null;
        }

        /// <summary>Bilinear luminance sample of a readable mask; false leaves the caller's transmittance unchanged.</summary>
        internal static bool TrySample(Texture2D mask, float u, float v, out float value)
        {
            value = 1f;
            if (mask == null || !mask.isReadable) return false;
            Color texel = mask.GetPixelBilinear(Mathf.Repeat(u, 1f), Mathf.Repeat(v, 1f));
            value = Mathf.Clamp01(texel.r * 0.299f + texel.g * 0.587f + texel.b * 0.114f);
            return true;
        }
    }

    /// <summary>UC-T40.4: bounded fog volumes blended by the accepted weather owner for one admitted camera.</summary>
    internal static class UCFogVolumeProvider
    {
        private static readonly List<UCMaterialDomainBinding> volumes = new List<UCMaterialDomainBinding>();

        internal static void Register(UCMaterialDomainBinding binding)
        {
            if (binding != null && !volumes.Contains(binding)) volumes.Add(binding);
        }

        internal static void Unregister(UCMaterialDomainBinding binding)
        {
            volumes.Remove(binding);
        }

        /// <summary>Blends the strongest enclosing volume over the owner's weather fog; false leaves it untouched.</summary>
        internal static bool TryBlend(UCWeatherSystemManager owner, Vector3 cameraPosition,
            Color baseColor, float baseDensity, out Color color, out float density)
        {
            color = baseColor;
            density = baseDensity;
            float best = 0f;
            UCMaterialDomainBinding winner = null;
            for (int i = volumes.Count - 1; i >= 0; i--)
            {
                UCMaterialDomainBinding candidate = volumes[i];
                if (candidate == null || !candidate.isActiveAndEnabled || candidate.domain != MaterialDomain.FogVolume ||
                    !ReferenceEquals(candidate.weatherOwner, owner))
                { if (candidate == null || !candidate.isActiveAndEnabled) volumes.RemoveAt(i); continue; }
                float weight = candidate.VolumeWeight(cameraPosition);
                if (weight <= best) continue;
                best = weight;
                winner = candidate;
            }
            if (winner == null || best <= 0.0001f) return false;
            color = Color.Lerp(baseColor, winner.tint, best);
            density = Mathf.Lerp(baseDensity, Mathf.Max(0f, winner.intensity), best);
            return true;
        }
    }

    /// <summary>UC-T40.3/T40.4: installed-URP capabilities a graph-authored consumer depends on.</summary>
    internal static class UCMaterialDomainPlatform
    {
        internal static bool DecalFeatureAvailable()
        {
#if UC_URP
            UniversalRenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) return false;
            var renderers = pipeline.rendererDataList;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] == null || renderers[i].rendererFeatures == null) continue;
                for (int f = 0; f < renderers[i].rendererFeatures.Count; f++)
                    if (renderers[i].rendererFeatures[f] is DecalRendererFeature) return true;
            }
#endif
            return false;
        }

        internal static bool PostProcessingAvailable()
        {
#if UC_URP
            UniversalRenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (pipeline == null) return false;
            var renderers = pipeline.rendererDataList;
            for (int i = 0; i < renderers.Length; i++)
                if (renderers[i] is UniversalRendererData data && data.postProcessData != null) return true;
#endif
            return false;
        }

        internal static string ActivePipelineName()
        {
            RenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline;
            return pipeline != null ? pipeline.name : "Built-in Render Pipeline";
        }
    }
}
