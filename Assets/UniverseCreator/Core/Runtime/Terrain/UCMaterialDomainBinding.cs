// UC-T40.3–T40.5: scene-side consumer for a Material Domain Output.
// The graph publishes a description; this component owns the reversible bind to a
// mesh material, decal projector, the accepted lighting cookie owner, the accepted
// weather/fog owner, a scoped URP camera volume or a CanvasRenderer material.
// Everything it creates is DontSave and restored on disable.
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UniverseCreator.Nodes.Texturing;
#if UC_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UniverseCreator.TerrainSystem
{
    /// <summary>
    /// Applies one graph-authored colour/opacity/mask recipe to a real scene consumer.
    /// Attach it to the consumer object, or let UCMaterialDomainApplier add it there.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [AddComponentMenu("Universe Creator/Material Domain Binding")]
    public sealed class UCMaterialDomainBinding : MonoBehaviour
    {
        [Header("Domain")]
        public MaterialDomain domain = MaterialDomain.UserInterface;

        [Header("Recipe")]
        public Texture2D texture;
        public Material material;
        public Color tint = Color.white;
        [Range(0f, 1f)] public float opacity = 1f;
        [Range(0f, 4f)] public float intensity = 1f;
        [Range(0f, 1f)] public float falloff = 0.25f;
        public Vector3 size = new Vector3(10f, 4f, 10f);

        [Header("Resolved consumer")]
        public MeshRenderer meshRenderer;
#if UC_URP
        public DecalProjector decalProjector;
#endif
        public UCLightingSystemManager lightingOwner;
        public UCWeatherSystemManager weatherOwner;
        public Camera targetCamera;
        public CanvasRenderer canvasRenderer;

        [Header("Safety")]
        [Tooltip("Replace an authored or cloud light cookie. Off by default so authored lighting wins.")]
        public bool overrideForeignCookie;

        // UC-T40.3: originals stay serialized so a saved scene restores the pre-Apply consumer after a domain reload.
        [SerializeField, HideInInspector] private bool configured;
        [SerializeField, HideInInspector] private bool applied;
        [SerializeField, HideInInspector] private Material originalMeshMaterial;
        [SerializeField, HideInInspector] private Material originalCanvasMaterial;
#if UC_URP
        [SerializeField, HideInInspector] private Material originalDecalMaterial;
        [SerializeField, HideInInspector] private Vector3 originalDecalSize;
#endif
        [NonSerialized] private bool ownsCollider;
#if UC_URP
        [NonSerialized] private GameObject ownedVolumeObject;
        [NonSerialized] private VolumeProfile runtimeProfile;
#endif
        [NonSerialized] private string lastProblem;

        /// <summary>UC-T40.3: world metres one authored light-mask repeat covers.</summary>
        public Vector2 LightMaskSpan
        {
            get { return new Vector2(Mathf.Max(0.01f, size.x), Mathf.Max(0.01f, size.z)); }
        }

        /// <summary>The reason the most recent Apply was refused, or null when it succeeded.</summary>
        public string LastProblem { get { return lastProblem; } }

        // UC-T40.3: only a component the applier configured re-applies on load; a freshly added component stays inert until Apply.
        private void OnEnable() { if (configured) ApplyDomain(); }
        private void OnDisable() { RestoreDomain(); }

        private void OnValidate()
        {
            opacity = Mathf.Clamp01(opacity);
            intensity = Mathf.Max(0f, intensity);
            falloff = Mathf.Clamp01(falloff);
            size = new Vector3(Mathf.Max(0.01f, size.x), Mathf.Max(0.01f, size.y), Mathf.Max(0.01f, size.z));
        }

        /// <summary>Validates the recipe and binds the current consumer. Returns false when it is absent or unsupported.</summary>
        public bool ApplyDomain()
        {
            if (!isActiveAndEnabled) return false;
            if (applied) RestoreDomain();
            lastProblem = null;
            if (!ValidateDomain(out string problem)) lastProblem = problem;
            else
            {
                switch (domain)
                {
                    case MaterialDomain.MeshSurface: ApplyMeshSurface(); break;
                    case MaterialDomain.Decal: ApplyDecal(); break;
                    case MaterialDomain.LightMask: ApplyLightMask(); break;
                    case MaterialDomain.FogVolume: ApplyFogVolume(); break;
                    case MaterialDomain.CameraPost: ApplyCameraPost(); break;
                    case MaterialDomain.UserInterface: ApplyInterface(); break;
                    default: lastProblem = "Unsupported material domain."; break;
                }
            }
            if (!string.IsNullOrEmpty(lastProblem)) Debug.LogWarning("[UC] " + lastProblem, this);
            applied = string.IsNullOrEmpty(lastProblem);
            if (applied) configured = true;
            return applied;
        }

        /// <summary>Checks the consumer, installed renderer features and required inputs without changing the scene.</summary>
        public bool ValidateDomain(out string problem)
        {
            if (!CanBind(gameObject, domain, texture, lightingOwner, weatherOwner, overrideForeignCookie, out problem))
                return false;
            if ((domain == MaterialDomain.MeshSurface || domain == MaterialDomain.Decal ||
                 domain == MaterialDomain.UserInterface) && material == null)
            {
                problem = "Material Domain " + domain + " has no material; apply a saved domain material first.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Shared pre-flight used by the applier before any world write: the host must supply the
        /// consumer, the installed renderer must support the domain, and the mask must be readable.
        /// </summary>
        public static bool CanBind(GameObject host, MaterialDomain domain, Texture2D texture,
            UCLightingSystemManager lightingOwner, UCWeatherSystemManager weatherOwner,
            bool overrideForeignCookie, out string problem)
        {
            problem = null;
            if (host == null) { problem = "Material Domain " + domain + " has no scene target."; return false; }
            switch (domain)
            {
                case MaterialDomain.MeshSurface:
                    if (host.GetComponent<MeshRenderer>() == null)
                    { problem = "Material Domain Mesh Surface needs a MeshRenderer on '" + host.name + "'."; return false; }
                    return true;
                case MaterialDomain.Decal:
#if UC_URP
                    if (!UCMaterialDomainPlatform.DecalFeatureAvailable())
                    { problem = "Material Domain Decal needs a Decal Renderer Feature on the active URP renderer."; return false; }
                    if (host.GetComponent<DecalProjector>() == null)
                    { problem = "Material Domain Decal needs a URP Decal Projector on '" + host.name + "'."; return false; }
                    return true;
#else
                    problem = "Material Domain Decal requires the URP package.";
                    return false;
#endif
                case MaterialDomain.LightMask:
                    UCLightingSystemManager owner = lightingOwner != null ? lightingOwner : FindOwner<UCLightingSystemManager>(host);
                    if (owner == null)
                    { problem = "Material Domain Light Mask needs a UCLightingSystemManager in the scene."; return false; }
                    Light sun = owner.sun;
                    if (sun == null || sun.type != LightType.Directional)
                    { problem = "Material Domain Light Mask needs the lighting owner's directional sun."; return false; }
                    if (texture == null)
                    { problem = "Material Domain Light Mask has no mask texture."; return false; }
                    if (!texture.isReadable)
                    { problem = "Material Domain Light Mask needs a Read/Write mask texture so the lighting owner can compose it."; return false; }
                    if (sun.cookie != null && !owner.IsOwnedCookie(sun.cookie) && !overrideForeignCookie)
                    { problem = "A light cookie is already authored on '" + sun.name + "'. Enable Override Foreign Cookie to replace it."; return false; }
                    return true;
                case MaterialDomain.FogVolume:
                    if (weatherOwner == null && FindOwner<UCWeatherSystemManager>(host) == null)
                    { problem = "Material Domain Fog Volume needs a UCWeatherSystemManager in the scene."; return false; }
                    return true;
                case MaterialDomain.CameraPost:
#if UC_URP
                    if (host.GetComponent<Camera>() == null)
                    { problem = "Material Domain Camera Post needs a Camera on '" + host.name + "'."; return false; }
                    if (!UCMaterialDomainPlatform.PostProcessingAvailable())
                    { problem = "Material Domain Camera Post needs Post Process Data on the active URP renderer."; return false; }
                    return true;
#else
                    problem = "Material Domain Camera Post requires the URP package.";
                    return false;
#endif
                case MaterialDomain.UserInterface:
                    if (host.GetComponent<CanvasRenderer>() == null)
                    { problem = "Material Domain UI needs a CanvasRenderer on '" + host.name + "'."; return false; }
                    return true;
                default:
                    problem = "Unsupported material domain " + domain + ".";
                    return false;
            }
        }

        /// <summary>Restores every value this component changed. Safe to call repeatedly.</summary>
        public void RestoreDomain()
        {
            if (!applied) return;
            switch (domain)
            {
                case MaterialDomain.MeshSurface:
                    if (meshRenderer != null) meshRenderer.sharedMaterial = originalMeshMaterial;
                    break;
#if UC_URP
                case MaterialDomain.Decal:
                    if (decalProjector != null)
                    {
                        decalProjector.material = originalDecalMaterial;
                        decalProjector.size = originalDecalSize;
                    }
                    break;
#endif
                case MaterialDomain.LightMask:
                    UCLightMaskProvider.Unregister(this);
                    break;
                case MaterialDomain.FogVolume:
                    UCFogVolumeProvider.Unregister(this);
                    break;
#if UC_URP
                case MaterialDomain.CameraPost:
                    if (runtimeProfile != null)
                    {
                        for (int i = runtimeProfile.components.Count - 1; i >= 0; i--)
                            if (runtimeProfile.components[i] != null) DestroyNow(runtimeProfile.components[i]);
                        DestroyNow(runtimeProfile);
                        runtimeProfile = null;
                    }
                    if (ownedVolumeObject != null)
                    {
                        DestroyNow(ownedVolumeObject);
                        ownedVolumeObject = null;
                    }
                    break;
#endif
                case MaterialDomain.UserInterface:
                    // UC-T40.5: CanvasRenderer has no texture getter; the saved material's own main texture is the equivalent restore.
                    if (canvasRenderer != null)
                        canvasRenderer.SetMaterial(originalCanvasMaterial,
                            originalCanvasMaterial != null ? originalCanvasMaterial.mainTexture : null);
                    break;
            }
            if (ownsCollider)
            {
                var box = GetComponent<BoxCollider>();
                if (box != null) DestroyNow(box);
                ownsCollider = false;
            }
            applied = false;
        }

        private static void DestroyNow(UnityEngine.Object target)
        {
            if (target == null) return;
            if (Application.isPlaying) Destroy(target); else DestroyImmediate(target);
        }

        private void ApplyMeshSurface()
        {
            if (meshRenderer == null) meshRenderer = GetComponent<MeshRenderer>();
            if (meshRenderer == null) { lastProblem = "Material Domain Mesh Surface needs a MeshRenderer on this object."; return; }
            originalMeshMaterial = meshRenderer.sharedMaterial;
            meshRenderer.sharedMaterial = material;
        }

        private void ApplyDecal()
        {
#if UC_URP
            if (decalProjector == null) decalProjector = GetComponent<DecalProjector>();
            if (decalProjector == null) { lastProblem = "Material Domain Decal needs a URP Decal Projector on this object."; return; }
            originalDecalMaterial = decalProjector.material;
            originalDecalSize = decalProjector.size;
            decalProjector.material = material;
            decalProjector.size = size;
#endif
        }

        private void ApplyLightMask()
        {
            if (lightingOwner == null) lightingOwner = ResolveOwner<UCLightingSystemManager>();
            UCLightMaskProvider.Register(this);
        }

        private void ApplyFogVolume()
        {
            if (weatherOwner == null) weatherOwner = ResolveOwner<UCWeatherSystemManager>();
            EnsureTriggerBox();
            UCFogVolumeProvider.Register(this);
        }

        private void ApplyCameraPost()
        {
#if UC_URP
            if (targetCamera == null) targetCamera = GetComponent<Camera>();
            if (ownedVolumeObject == null)
            {
                ownedVolumeObject = new GameObject("UC Material Domain Volume");
                ownedVolumeObject.hideFlags = HideFlags.DontSave;
                ownedVolumeObject.transform.SetParent(transform, false);
                var box = ownedVolumeObject.AddComponent<BoxCollider>();
                box.isTrigger = true;
                SetBoxSize(box);
            }
            Volume volume = ownedVolumeObject.GetComponent<Volume>();
            if (volume == null) volume = ownedVolumeObject.AddComponent<Volume>();
            runtimeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            runtimeProfile.hideFlags = HideFlags.DontSave;
            var grade = runtimeProfile.Add<ColorAdjustments>(true);
            grade.colorFilter.overrideState = true; grade.colorFilter.value = tint;
            grade.saturation.overrideState = true; grade.saturation.value = Mathf.Clamp(intensity * 20f - 20f, -100f, 100f);
            var vignette = runtimeProfile.Add<Vignette>(true);
            vignette.intensity.overrideState = true; vignette.intensity.value = Mathf.Clamp01(opacity * 0.5f);
            vignette.smoothness.overrideState = true; vignette.smoothness.value = Mathf.Clamp01(falloff);
            vignette.color.overrideState = true; vignette.color.value = tint;
            volume.sharedProfile = runtimeProfile;
            volume.isGlobal = false;
            volume.priority = 10f;
            volume.weight = Mathf.Clamp01(opacity);
#endif
        }

        private void ApplyInterface()
        {
            if (canvasRenderer == null) canvasRenderer = GetComponent<CanvasRenderer>();
            if (canvasRenderer == null) { lastProblem = "Material Domain UI needs a CanvasRenderer on this object."; return; }
            // UC-T40.5: only the material is readable back; the texture override has no getter on CanvasRenderer.
            originalCanvasMaterial = canvasRenderer.GetMaterial();
            canvasRenderer.SetMaterial(material, texture != null ? (Texture)texture : Texture2D.whiteTexture);
        }

        private T ResolveOwner<T>() where T : Component
        {
            return FindOwner<T>(gameObject);
        }

        private static T FindOwner<T>(GameObject host) where T : Component
        {
            if (host == null) return null;
            T parent = host.GetComponentInParent<T>(true);
            if (parent != null) return parent;
            // UC-T40.5: the sort-mode overload is deprecated in Unity 6000.5; order is irrelevant for a single-owner lookup.
            var found = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude);
            return found.Length == 1 ? found[0] : null;
        }

        private void EnsureTriggerBox()
        {
            var box = GetComponent<BoxCollider>();
            if (box == null) { box = gameObject.AddComponent<BoxCollider>(); ownsCollider = true; }
            box.isTrigger = true;
            SetBoxSize(box);
        }

        private void SetBoxSize(BoxCollider box)
        {
            Vector3 scale = transform.lossyScale;
            box.size = new Vector3(
                size.x / Mathf.Max(0.0001f, Mathf.Abs(scale.x)),
                size.y / Mathf.Max(0.0001f, Mathf.Abs(scale.y)),
                size.z / Mathf.Max(0.0001f, Mathf.Abs(scale.z)));
        }

        /// <summary>UC-T40.3: soft inside/outside weight for the bounded fog volumes.</summary>
        public float VolumeWeight(Vector3 worldPosition)
        {
            Vector3 local = transform.InverseTransformPoint(worldPosition);
            Vector3 scale = transform.lossyScale;
            float halfX = Mathf.Max(0.0001f, size.x * 0.5f / Mathf.Max(0.0001f, Mathf.Abs(scale.x)));
            float halfY = Mathf.Max(0.0001f, size.y * 0.5f / Mathf.Max(0.0001f, Mathf.Abs(scale.y)));
            float halfZ = Mathf.Max(0.0001f, size.z * 0.5f / Mathf.Max(0.0001f, Mathf.Abs(scale.z)));
            float edge = Mathf.Max(Mathf.Abs(local.x) / halfX, Mathf.Max(Mathf.Abs(local.y) / halfY, Mathf.Abs(local.z) / halfZ));
            if (edge > 1f) return 0f;
            float inner = 1f - falloff;
            if (edge <= inner || falloff <= 0.0001f) return Mathf.Clamp01(opacity);
            return Mathf.Clamp01(opacity * (1f - Mathf.SmoothStep(0f, 1f, (edge - inner) / falloff)));
        }
    }
}
