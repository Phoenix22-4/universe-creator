// UC-T40.2: typed Material Domain terminals for mesh surfaces, decals, light masks,
// bounded fog, camera post effects and UI colour/opacity. The node only publishes a
// description; UCMaterialDomainApplier performs the actual bind, matching the existing
// Shader Output contract so previews never mutate a scene.
using System;
using UnityEngine;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Nodes.Texturing
{
    /// <summary>Supported non-terrain consumers for a Texture Graph image or surface recipe.</summary>
    public enum MaterialDomain
    {
        MeshSurface = 0,
        Decal = 1,
        LightMask = 2,
        FogVolume = 3,
        CameraPost = 4,
        UserInterface = 5
    }

    /// <summary>
    /// Immutable description of one domain consumer. It borrows the evaluated image or
    /// surface and owns no Unity object; UCMaterialDomainApplier decides when to commit.
    /// </summary>
    public sealed class MaterialDomainProduct
    {
        public MaterialDomain Domain { get; }
        public TextureRef Texture { get; }
        public SurfaceProduct Surface { get; }
        public GameObject Target { get; }
        public string TargetName { get; }
        public Vector3 Size { get; }
        public float Opacity { get; }
        public float Intensity { get; }
        public float Falloff { get; }
        public Color Tint { get; }
        public string TextureProperty { get; }
        public string ColorProperty { get; }
        public string OutputFolder { get; }
        public bool PreviewOnly { get; }
        public bool OverrideForeignCookie { get; }
        public readonly System.Collections.Generic.List<string> notices =
            new System.Collections.Generic.List<string>();

        public MaterialDomainProduct(MaterialDomain domain, TextureRef texture, SurfaceProduct surface,
            GameObject target, string targetName, Vector3 size, float opacity, float intensity, float falloff,
            Color tint, string textureProperty, string colorProperty, string outputFolder, bool previewOnly,
            bool overrideForeignCookie)
        {
            Domain = domain;
            Texture = texture;
            Surface = surface;
            Target = target;
            TargetName = targetName ?? string.Empty;
            Size = size;
            Opacity = Mathf.Clamp01(opacity);
            Intensity = Mathf.Max(0f, intensity);
            Falloff = Mathf.Clamp01(falloff);
            Tint = tint;
            TextureProperty = string.IsNullOrEmpty(textureProperty) ? "_BaseMap" : textureProperty;
            ColorProperty = string.IsNullOrEmpty(colorProperty) ? "_BaseColor" : colorProperty;
            OutputFolder = ShaderOutputNode.SanitiseFolder(outputFolder);
            PreviewOnly = previewOnly;
            OverrideForeignCookie = overrideForeignCookie;
        }

        /// <summary>Resolves the explicit image first, then the accepted surface's first material layer.</summary>
        public TextureRef ResolveTexture()
        {
            if (Texture != null && Texture.texture != null) return Texture;
            if (Surface != null)
            {
                if (Surface.splat != null)
                    for (int i = 0; i < Surface.splat.layers.Length; i++)
                        if (Surface.splat.layers[i] != null && Surface.splat.layers[i].albedo != null &&
                            Surface.splat.layers[i].albedo.texture != null)
                            return Surface.splat.layers[i].albedo;
                foreach (var pair in Surface.textures)
                    if (pair.Value != null && pair.Value.texture != null) return pair.Value;
            }
            return null;
        }

        /// <summary>Names the consumer that must be supplied by the scene before an Apply can succeed.</summary>
        public string Requirement
        {
            get
            {
                switch (Domain)
                {
                    case MaterialDomain.MeshSurface: return "a MeshRenderer on the target";
                    case MaterialDomain.Decal: return "a URP Decal Projector on the target and an enabled Decal Renderer Feature";
                    case MaterialDomain.LightMask: return "a UCLightingSystemManager and its directional sun";
                    case MaterialDomain.FogVolume: return "a UCWeatherSystemManager and a target object for the volume bounds";
                    case MaterialDomain.CameraPost: return "a Camera on the target and URP post-process data";
                    case MaterialDomain.UserInterface: return "a CanvasRenderer on the target";
                    default: return "a supported domain consumer";
                }
            }
        }

        /// <summary>Rejects non-finite or impossible authored values before the applier touches a scene.</summary>
        public void Validate()
        {
            if (float.IsNaN(Size.x) || float.IsNaN(Size.y) || float.IsNaN(Size.z) ||
                float.IsInfinity(Size.x) || float.IsInfinity(Size.y) || float.IsInfinity(Size.z) ||
                Size.x <= 0f || Size.y <= 0f || Size.z <= 0f)
                throw new ArgumentException("Material domain bounds must be finite and greater than zero.");
            if (float.IsNaN(Opacity) || float.IsNaN(Intensity) || float.IsNaN(Falloff))
                throw new ArgumentException("Material domain numeric settings must be finite.");
            // UC-T40.2: every consumer is an explicit scene object; bounds and owners always have an unambiguous home.
            if (Target == null && string.IsNullOrEmpty(TargetName))
                throw new ArgumentException("Material domain output needs a target object or target name.");
            if (Texture == null && Surface == null &&
                (Domain == MaterialDomain.Decal || Domain == MaterialDomain.LightMask ||
                 Domain == MaterialDomain.UserInterface))
                throw new ArgumentException("Material domain " + Domain + " needs a Texture or Surface input.");
            if (Domain == MaterialDomain.LightMask && ResolveTexture() == null)
                throw new ArgumentException("Material domain Light Mask needs a connected mask image.");
        }
    }

    /// <summary>
    /// Terminal that carries an image or surface recipe into one non-terrain consumer.
    /// It deliberately does not write OutputBag.surface: a material-only graph must not
    /// replace accepted terrain material or TerrainLayers.
    /// </summary>
    [Serializable]
    public class MaterialDomainOutputNode : TextureNode, IOutputNode
    {
        public override string NodeName { get { return "Material Domain Output"; } }
        public override string Tooltip
        {
            get { return "Sends a texture or surface recipe to a mesh, decal, light mask, bounded fog volume, camera post effect or UI element."; }
        }
        public override NodeCategory Category { get { return NodeCategory.Surface; } }

        private static readonly Port[] DomainInputs =
        {
            TexturePorts.TextureIn[0],
            TexturePorts.SurfaceIn[0]
        };

        public override Port[] GetInputs() { return DomainInputs; }
        public override Port[] GetOutputs() { return SharedPorts.None; }

        [Header("Consumer")]
        [Tooltip("Which scene consumer receives this material domain.")]
        public MaterialDomain domain = MaterialDomain.UserInterface;

        [Tooltip("Scene object that owns the consumer: a MeshRenderer, Decal Projector, directional Light, Volume or CanvasRenderer host.")]
        public GameObject target;

        [Tooltip("Optional scene-object name used when the target field is empty.")]
        public string targetName = string.Empty;

        [Header("Binding")]
        [Tooltip("Texture property the consumer reads. Mesh/decal use _BaseMap; UI uses _MainTex.")]
        public string textureProperty = "_BaseMap";

        [Tooltip("Colour property the consumer reads. Mesh/decal use _BaseColor; UI uses _Color.")]
        public string colorProperty = "_BaseColor";

        [Tooltip("Tint multiplied into the material or applied as the fog/post colour.")]
        public Color tint = Color.white;

        [Range(0f, 1f)] [Tooltip("Decal/UI opacity, material alpha, or the camera-volume weight.")]
        public float opacity = 1f;

        [Range(0f, 4f)] [Tooltip("Fog density multiplier, post-effect strength or emissive mux.")]
        public float intensity = 1f;

        [Range(0f, 1f)] [Tooltip("Soft edge inside a bounded volume, as a fraction of the half extent.")]
        public float falloff = 0.25f;

        [Tooltip("World-space bounds: X/Z footprint, Y height.")]
        public Vector3 size = new Vector3(10f, 4f, 10f);

        [Header("Output")]
        [Tooltip("Preview only. The scene consumer is validated and shown but not committed.")]
        public bool previewOnly = true;

        [Tooltip("Light Mask only: replace a light cookie that was not generated by the UC lighting owner.")]
        public bool overrideForeignCookie;

        [Tooltip("Folder under Assets for generated domain materials and textures.")]
        public string outputFolder = ShaderOutputNode.DefaultOutputFolder;

        public override string SettingsDiagnostic
        {
            get
            {
                if (target == null && string.IsNullOrEmpty(targetName))
                    return "Material Domain Output needs a target object or target name.";
                if (size.x <= 0f || size.y <= 0f || size.z <= 0f)
                    return "Material Domain Output bounds must be greater than zero.";
                if (float.IsNaN(opacity) || float.IsNaN(intensity) || float.IsNaN(falloff))
                    return "Material Domain Output settings must be finite.";
                // UC-T40.2: report an installed-renderer gap in the node instead of failing silently during Apply.
                if (domain == MaterialDomain.Decal && !UCMaterialDomainPlatform.DecalFeatureAvailable())
                    return "The active renderer has no Decal Renderer Feature; enable one before Apply.";
                if (domain == MaterialDomain.CameraPost && !UCMaterialDomainPlatform.PostProcessingAvailable())
                    return "The active renderer has no Post Process Data; enable post processing before Apply.";
                return null;
            }
        }

        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            GraphExecutionGuard.Require(this, ExecutionDomain, HasCpuFallback);
            if (tile == null) return null;
            TextureRef texture = GetInputTexture(tile, 0, stop);
            SurfaceProduct surface = GetInputSurface(tile, 1, stop);
            if (surface != null) surface = surface.Copy();
            if (stop != null && stop.StopRequested) return null;
            if (surface != null) surface.ValidateTextureChannels();

            string texProperty = domain == MaterialDomain.UserInterface && textureProperty == "_BaseMap"
                ? "_MainTex" : textureProperty;
            string colProperty = domain == MaterialDomain.UserInterface && colorProperty == "_BaseColor"
                ? "_Color" : colorProperty;
            var product = new MaterialDomainProduct(domain, texture, surface, target, targetName, size,
                opacity, intensity, falloff, tint, texProperty, colProperty, outputFolder, previewOnly, overrideForeignCookie);
            try { product.Validate(); }
            catch (ArgumentException error)
            {
                // UC-T40.2: publish the rejected description so Apply reports the exact missing requirement
                // instead of the bake appearing to have no domain output at all.
                if (surface != null) surface.Notice(error.Message);
                product.notices.Add(error.Message);
            }
            tile.outputs.SetMaterialDomain(product);
            // UC-T40.2: preview decoded colour/mask data; the scene is not touched until Run/Apply commits.
            return (object)texture ?? surface;
        }
    }
}
