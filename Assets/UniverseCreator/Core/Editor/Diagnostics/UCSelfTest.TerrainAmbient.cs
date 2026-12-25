// UC repair 29: rendered forward-pass regression for the actual terrain SH contract.
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using System.Threading.Tasks;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UniverseCreator.TerrainSystem;
using UniverseCreator.TerrainSystem.Lighting;
using UniverseCreator.Weather;
#if UC_URP
using UnityEngine.Rendering.Universal;
#endif

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        /// <summary>Renders native Terrain through URP in midday sun and shadow, horizon lighting, moonlight and authored point/spot illumination.</summary>
        /// <remarks>Isolated graphics batch entry; uses 513 height samples, 512 control samples and a 64-square camera target.
        /// Checks finite pixels, light response, height/collider identity and hidden-terrain control, and saves bounded
        /// daytime sky captures beside the isolated project settings. Restores the scene/pipeline
        /// and destroys owned resources. This is a controlled camera check, not host-world appearance or device performance.</remarks>
        /// <exception cref="InvalidOperationException">Not in graphics batch mode or the installed URP cannot render the request.</exception>
        public static async void RunNativeTerrainGraphicsBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Native terrain graphics acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
#if UC_URP
            Scene previousScene = SceneManager.GetActiveScene(), fixture = default;
            bool untitled = string.IsNullOrEmpty(previousScene.path);
            string startupFolder = "Assets/UCNativeTerrainStartup_" + Guid.NewGuid().ToString("N");
            RenderPipelineAsset previousDefault = GraphicsSettings.defaultRenderPipeline, previousQuality = QualitySettings.renderPipeline;
            RenderTexture previousTarget = RenderTexture.active;
            Vector4 previousGrid = Shader.GetGlobalVector("_IrradianceGridDims");
            float previousReflection = Shader.GetGlobalFloat("_UCEnvReflectionStrength"), previousWater = Shader.GetGlobalFloat("_UCUnderwaterOn");
            UniversalRendererData renderer = null; UniversalRenderPipelineAsset pipeline = null;
            TerrainData data = null; TerrainLayer layer = null; Texture2D albedo = null, pixels = null;
            Material material = null; RenderTexture target = null;
            try
            {
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) throw new InvalidOperationException("Native terrain needs a graphics backend.");
                // UC repair 32: Unity permits an additive fixture only beside a saved scene; never replace authored startup content.
                AssetDatabase.CreateFolder("Assets", startupFolder.Substring(7));
                if (untitled)
                {
                    if (!previousScene.IsValid() || SceneManager.sceneCount != 1 || previousScene.GetRootGameObjects().Length != 0)
                        throw new InvalidOperationException("Run native terrain graphics with a saved scene or one empty untitled startup scene.");
                    if (!EditorSceneManager.SaveScene(previousScene, startupFolder + "/Startup.unity"))
                        throw new InvalidOperationException("Could not save the empty native-terrain-test startup scene.");
                }
                fixture = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.SetActiveScene(fixture);
                // Task 38: keep valid URP references across cold import refreshes during the asynchronous cloud bake.
                renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                Type reloader = Type.GetType("UnityEngine.Rendering.ResourceReloader, Unity.RenderPipelines.Core.Runtime");
                var reload = reloader?.GetMethod("ReloadAllNullIn", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static, null, new[] { typeof(UnityEngine.Object), typeof(string) }, null);
                if (reload == null) throw new InvalidOperationException("Installed URP resource reloader is unavailable.");
                reload.Invoke(null, new object[] { renderer, "Packages/com.unity.render-pipelines.universal" });
                AssetDatabase.CreateAsset(renderer, startupFolder + "/Renderer.asset");
                pipeline = UniversalRenderPipelineAsset.Create(renderer); pipeline.msaaSampleCount = 1;
                AssetDatabase.CreateAsset(pipeline, startupFolder + "/Pipeline.asset");
                Check(pipeline.additionalLightsRenderingMode == LightRenderingMode.PerPixel,
                    "UC repair 36: installed transient URP uses its verified per-pixel additional-light default.");
                GraphicsSettings.defaultRenderPipeline = pipeline; QualitySettings.renderPipeline = pipeline;
                Shader shader = Shader.Find("UniverseCreator/TerrainLit");
                if (shader == null) throw new InvalidOperationException("TerrainLit is unavailable.");
                material = new Material(shader) { enableInstancing = true };
                material.SetFloat("_OcclusionStrength", 0); material.SetFloat("_SmoothnessRemapMax", 0);
                // UC repair 36: a darker neighbouring patch makes lost material contrast observable in actual native pixels.
                albedo = new Texture2D(2, 1, TextureFormat.RGBA32, false, true) { filterMode = FilterMode.Point };
                albedo.SetPixel(0, 0, new Color(0.4f, 0.25f, 0.12f, 1));
                albedo.SetPixel(1, 0, new Color(0.2f, 0.125f, 0.06f, 1)); albedo.Apply(false, false);
                layer = new TerrainLayer { diffuseTexture = albedo, tileSize = new Vector2(32, 32), smoothness = 0 };
                data = new TerrainData { heightmapResolution = 513, alphamapResolution = 512, size = new Vector3(32, 100, 32) };
                var heights = new float[513, 513];
                for (int z = 0; z < 513; z++) for (int x = 0; x < 513; x++) heights[z, x] = 0.1f;
                data.SetHeights(0, 0, heights); data.terrainLayers = new[] { layer };
                var weights = new float[512, 512, 1];
                for (int z = 0; z < 512; z++) for (int x = 0; x < 512; x++) weights[z, x, 0] = 1;
                data.SetAlphamaps(0, 0, weights);
                GameObject ground = Terrain.CreateTerrainGameObject(data); ground.layer = 31;
                var terrain = ground.GetComponent<Terrain>(); terrain.materialTemplate = material;
                terrain.drawInstanced = true; terrain.heightmapPixelError = 1; terrain.Flush();
                var camera = new GameObject("UC native terrain camera").AddComponent<Camera>(); camera.enabled = false;
                camera.transform.SetPositionAndRotation(new Vector3(16, 40, 16), Quaternion.Euler(90, 0, 0));
                camera.orthographic = true; camera.orthographicSize = 12; camera.nearClipPlane = 0.1f; camera.farClipPlane = 100;
                camera.cullingMask = 1 << 31; camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.black;
                camera.allowHDR = true;
                var light = new GameObject("UC native terrain light").AddComponent<Light>(); light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(90, 0, 0); light.cullingMask = 1 << 31; light.shadows = LightShadows.None;
                RenderSettings.sun = light; RenderSettings.ambientMode = AmbientMode.Custom; RenderSettings.ambientProbe = new SphericalHarmonicsL2();
                RenderSettings.ambientIntensity = 0; RenderSettings.reflectionIntensity = 0; RenderSettings.fog = false;
                Shader.SetGlobalVector("_IrradianceGridDims", Vector4.zero); Shader.SetGlobalFloat("_UCEnvReflectionStrength", 0); Shader.SetGlobalFloat("_UCUnderwaterOn", 0);
                target = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                if (!target.Create()) throw new InvalidOperationException("Native terrain camera target allocation failed.");
                pixels = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true);
                // Allow installed pipeline creation and native Terrain renderer registration on Editor ticks, without blocking the UI.
                await Task.Delay(100);
                var request = new UniversalRenderPipeline.SingleCameraRequest { destination = target };
                if (!RenderPipeline.SupportsRenderRequest(camera, request)) throw new InvalidOperationException("Installed pipeline rejects the camera render request.");
                Color ReadNative(int x)
                {
                    if (!RenderPipeline.SupportsRenderRequest(camera, request))
                        throw new InvalidOperationException("The native terrain render pipeline became unavailable.");
                    RenderPipeline.SubmitRenderRequest(camera, request);
                    RenderTexture.active = target; pixels.ReadPixels(new Rect(x, 32, 1, 1), 0, 0, false); pixels.Apply(false, false);
                    return pixels.GetPixel(0, 0);
                }
                float day = 0, night = 0;
                for (int mode = 0; mode < 4; mode++)
                {
                    light.intensity = mode == 0 || mode == 3 ? 1 : mode == 1 ? 0.05f : 0;
                    light.color = mode == 1 ? new Color(0.7f, 0.8f, 1) : Color.white;
                    terrain.drawHeightmap = mode != 3;
                    Color sample = ReadNative(20); float peak = Mathf.Max(sample.r, Mathf.Max(sample.g, sample.b));
                    Console.WriteLine("UC_NATIVE_TERRAIN mode=" + mode + " rgba=" + sample.ToString("F6"));
                    Check(!float.IsNaN(peak) && !float.IsInfinity(peak), "UC repair 32: native camera pixels are finite, mode " + mode);
                    if (mode == 0) { day = peak; Check(day > 0.02f, "UC repair 32: native Terrain is visible in daylight."); }
                    else if (mode == 1) { night = peak; Check(night > 0.0001f && night < day, "UC repair 32: native Terrain remains visible and dimmer under moonlight."); }
                    else Check(peak < 0.0001f, "UC repair 32: native " + (mode == 2 ? "zero-light" : "hidden-terrain") + " control has no artificial brightness.");
                }
                terrain.drawHeightmap = true;
                var root = new GameObject("UC native horizon driver fixture"); root.SetActive(false);
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                var lighting = root.AddComponent<UCLightingSystemManager>(); lighting.enabled = false; lighting.sun = light;
                root.SetActive(true);

                // Task 37: measure the same ground pixel with and without a shadow so its albedo is controlled.
                weather.cloudCoverage = weather.fogDensity = 0;
                var noon = HorizonSample(weather.SampleEnvironmentAt(Vector3.zero).Weather, 70, 90);
                bool noonAdmitted = lighting.BeginSampleLighting(camera, noon, out var noonPrevious, out _);
                Check(noonAdmitted, "Task 37: native midday view admitted.");
                if (noonAdmitted)
                {
                    GameObject caster = null;
                    try
                    {
                        RenderSettings.fog = false;
                        Color lit = ReadNative(20), dark = ReadNative(44);
                        caster = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        caster.layer = ground.layer;
                        caster.transform.position = new Vector3(13, 14, 16);
                        caster.transform.localScale = new Vector3(4, 2, 4);
                        var casterRenderer = caster.GetComponent<MeshRenderer>();
                        casterRenderer.sharedMaterial = pipeline.defaultMaterial;
                        casterRenderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                        light.shadows = LightShadows.Hard;
                        Color shaded = ReadNative(20);
                        Console.WriteLine("UC_NATIVE_MIDDAY defaultDirectionalPeak=" + day + " lit=" + lit.ToString("F6") +
                            " dark=" + dark.ToString("F6") + " shaded=" + shaded.ToString("F6"));
                        Check(IsFinite(lit.r) && lit.r < 1 && lit.r > lit.g && lit.g > lit.b && lit.b > 0 &&
                            lit.r > dark.r * 1.5f && lit.g > dark.g * 1.5f && dark.r > 0,
                            "Task 37: midday terrain preserves brown colour and texture contrast without clipping.");
                        Check(IsFinite(shaded.r) && shaded.r > 0 && shaded.r < lit.r * 0.85f,
                            "Task 37: a noon directional shadow darkens native ground with visible diffuse fill.");
                    }
                    finally
                    {
                        if (caster != null) UnityEngine.Object.DestroyImmediate(caster);
                        light.shadows = LightShadows.None;
                        UCLightingSystemManager.RestoreSampleLighting(noonPrevious);
                    }
                }
                foreach (float cover in new[] { 0f, 1f })
                {
                    weather.cloudCoverage = cover; weather.fogDensity = 0;
                    var skyWeather = weather.SampleEnvironmentAt(Vector3.zero).Weather;
                    foreach (ExposureMode mode in new[] { ExposureMode.Physical, ExposureMode.Adaptive })
                    {
                        lighting.settings.exposureMode = mode;
                        foreach (float elevation in new[] { -10f, -8f, -6f, -4f, -2f, 0f, 2f })
                        {
                            var sample = HorizonSample(skyWeather, elevation, 90);
                            lighting.ResetEnvironmentLighting();
                            bool admitted = lighting.BeginSampleLighting(camera, sample, out var previous, out _);
                            Check(admitted, "UC repair 36: native horizon view admitted.");
                            if (!admitted) continue;
                            try
                            {
                                RenderSettings.fog = false;
                                Color bright = ReadNative(20), dark = ReadNative(44);
                                Console.WriteLine("UC_NATIVE_HORIZON elevation=" + elevation + " cloud=" + cover + " mode=" + mode +
                                    " bright=" + bright.ToString("F6") + " dark=" + dark.ToString("F6"));
                                Check(IsFinite(bright.r) && IsFinite(bright.g) && IsFinite(bright.b) && bright.r > 0.00001f && bright.maxColorComponent < 1,
                                    "UC repair 36: native horizon ground remains visible without clipping: " + elevation + "/" + cover + "/" + mode);
                                Check(bright.r > dark.r * 1.5f && bright.g > dark.g * 1.5f && dark.r > 0,
                                    "UC repair 36: native horizon material preserves light/dark texture contrast.");
                            }
                            finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                        }
                    }
                }
                await TestNativeDaytimeSky(camera, lighting, weather);
                UnityEngine.Object.DestroyImmediate(root);
                light.enabled = false; RenderSettings.ambientProbe = new SphericalHarmonicsL2(); RenderSettings.fog = false;
                var localLight = new GameObject("UC authored additional-light fixture").AddComponent<Light>();
                localLight.cullingMask = 1 << 31; localLight.color = Color.white; localLight.intensity = 10;
                localLight.range = 24; localLight.shadows = LightShadows.None;
                foreach (LightType type in new[] { LightType.Point, LightType.Spot })
                {
                    localLight.type = type; localLight.spotAngle = 30; localLight.innerSpotAngle = 20;
                    localLight.transform.SetPositionAndRotation(new Vector3(12, 14, 16), Quaternion.Euler(90, 0, 0));
                    float near = ReadNative(20).maxColorComponent, outside = ReadNative(60).maxColorComponent;
                    localLight.transform.position = new Vector3(12, 18, 16);
                    float far = ReadNative(20).maxColorComponent;
                    localLight.enabled = false; float unlit = ReadNative(20).maxColorComponent; localLight.enabled = true;
                    Console.WriteLine("UC_NATIVE_ADDITIONAL type=" + type + " near=" + near + " far=" + far + " outside=" + outside + " unlit=" + unlit);
                    Check(IsFinite(near) && near > 0.001f && far > 0 && far < near * 0.8f,
                        "UC repair 36: native Terrain responds to authored " + type + " light with distance falloff.");
                    Check(unlit < 0.0001f && outside < near,
                        "UC repair 36: additional illumination leaves unlit/distant ground darker.");
                    if (type == LightType.Spot) Check(outside < near * 0.05f, "UC repair 36: native Terrain respects the authored spot cone.");
                }
                UnityEngine.Object.DestroyImmediate(localLight.gameObject);
                Check(data.heightmapResolution == 513 && Mathf.Abs(data.GetHeight(256, 256) - 10) < 0.01f &&
                    data.alphamapResolution == 512 &&
                    terrain.terrainData == data && ground.GetComponent<TerrainCollider>().terrainData == data,
                    "UC repair 32: camera/light transitions preserve full-resolution native heights and collider identity.");
                Check(!ShaderUtil.ShaderHasError(shader), "UC repair 32: native Terrain variants compile without shader errors.");
            }
            catch (Exception error) { Check(false, "UC native terrain graphics exception: " + error); }
            finally
            {
                RenderTexture.active = previousTarget;
                Shader.SetGlobalVector("_IrradianceGridDims", previousGrid); Shader.SetGlobalFloat("_UCEnvReflectionStrength", previousReflection); Shader.SetGlobalFloat("_UCUnderwaterOn", previousWater);
                GraphicsSettings.defaultRenderPipeline = previousDefault; QualitySettings.renderPipeline = previousQuality;
                if (previousScene.IsValid()) SceneManager.SetActiveScene(previousScene);
                if (fixture.IsValid()) EditorSceneManager.CloseScene(fixture, true);
                if (target != null) { target.Release(); UnityEngine.Object.DestroyImmediate(target); }
                if (pixels != null) UnityEngine.Object.DestroyImmediate(pixels);
                if (data != null) UnityEngine.Object.DestroyImmediate(data);
                if (layer != null) UnityEngine.Object.DestroyImmediate(layer);
                if (albedo != null) UnityEngine.Object.DestroyImmediate(albedo);
                if (material != null) UnityEngine.Object.DestroyImmediate(material);
                if (pipeline != null && !AssetDatabase.Contains(pipeline)) UnityEngine.Object.DestroyImmediate(pipeline);
                if (renderer != null && !AssetDatabase.Contains(renderer)) UnityEngine.Object.DestroyImmediate(renderer);
                if (AssetDatabase.IsValidFolder(startupFolder))
                {
                    if (untitled) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(startupFolder);
                }
            }
#else
            Check(false, "UC native Terrain camera acceptance requires installed URP.");
#endif
            Console.WriteLine(Report(failures.Count == 0)); EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

#if UC_URP
        // Task 38: render the real camera skybox, including its production cloud bake and material bindings.
        private static async Task TestNativeDaytimeSky(Camera camera, UCLightingSystemManager lighting,
            UCWeatherSystemManager weather)
        {
            const int width = 480, height = 270;
            const string cloudScale = "_UCCloudMetresPerUv";
            RenderTexture incoming = RenderTexture.active;
            var target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var pixels = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
            var screenshot = new Texture2D(width, height, TextureFormat.RGB24, false);
            Vector3 position = camera.transform.position;
            Quaternion rotation = camera.transform.rotation;
            CameraClearFlags clear = camera.clearFlags;
            try
            {
                if (!target.Create()) throw new InvalidOperationException("Daytime sky target allocation failed.");
                camera.orthographic = false;
                camera.transform.SetPositionAndRotation(new Vector3(16, 17, -8), Quaternion.Euler(-4, 0, 0));
                camera.clearFlags = CameraClearFlags.Skybox;
                lighting.settings.exposureMode = ExposureMode.Physical;
                weather.fogDensity = 0;
                var request = new UniversalRenderPipeline.SingleCameraRequest { destination = target };
                Color[] Capture()
                {
                    if (!RenderPipeline.SupportsRenderRequest(camera, request))
                        throw new InvalidOperationException("The daytime sky render pipeline became unavailable.");
                    RenderPipeline.SubmitRenderRequest(camera, request);
                    RenderTexture.active = target;
                    pixels.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    pixels.Apply(false, false);
                    return pixels.GetPixels();
                }
                void Save(Color[] image, string name)
                {
                    for (int i = 0; i < image.Length; i++)
                    {
                        Color color = image[i];
                        image[i] = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.gamma : color;
                    }
                    screenshot.SetPixels(image);
                    screenshot.Apply(false, false);
                    string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), name + ".png");
                    System.IO.File.WriteAllBytes(path, screenshot.EncodeToPNG());
                    Console.WriteLine("UC_DAYTIME_CAPTURE " + path);
                }
                float Luminance(Color color) => 0.2126f * color.r + 0.7152f * color.g + 0.0722f * color.b;
                weather.cloudCoverage = 0;
                var clearSample = HorizonSample(weather.SampleEnvironmentAt(camera.transform.position).Weather, 70, 90);
                lighting.ResetEnvironmentLighting();
                if (!lighting.BeginSampleLighting(camera, clearSample, out var clearPrevious, out _))
                    throw new InvalidOperationException("Daytime clear camera was not admitted.");
                try
                {
                    Color[] image = Capture();
                    Color overhead = image[width * (height - 16) + width / 2];
                    Color horizon = image[width * (height / 2) + width / 2];
                    Console.WriteLine($"UC_CAMERA_CLEAR_SKY upper={overhead:F4} horizon={horizon:F4}");
                    Check(overhead.b > overhead.g && overhead.g > overhead.r && overhead.b - overhead.r > 0.08f &&
                        overhead.b < 1 && Luminance(horizon) > Luminance(overhead),
                        "Task 38: URP camera shows a blue upper sky and a lighter horizon at 70 degrees solar elevation.");
                    Save(image, "Task38-Daytime-Clear");
                }
                finally { UCLightingSystemManager.RestoreSampleLighting(clearPrevious); }

                // Keep this near the authored default to exercise broken cloud rather than a uniform overcast.
                weather.cloudCoverage = 0.35f;
                var broken = HorizonSample(weather.SampleEnvironmentAt(camera.transform.position).Weather, 70, 90);
                lighting.ResetEnvironmentLighting();
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    if (!lighting.BeginSampleLighting(camera, broken, out var previous, out _))
                        throw new InvalidOperationException("Daytime broken-cloud camera was not admitted.");
                    try
                    {
                        float scale = Shader.GetGlobalFloat(cloudScale);
                        if (scale > 0)
                        {
                            Color[] cloudy = Capture();
                            Shader.SetGlobalFloat(cloudScale, 0);
                            Color[] background = Capture();
                            int cloudPixels = 0, blueGaps = 0;
                            float minDelta = 0, maxDelta = 0;
                            int firstSkyPixel = width * (height * 2 / 3);
                            for (int i = firstSkyPixel; i < cloudy.Length; i++)
                            {
                                Color cloud = cloudy[i], sky = background[i];
                                float delta = Luminance(cloud - sky);
                                minDelta = Mathf.Min(minDelta, delta);
                                maxDelta = Mathf.Max(maxDelta, delta);
                                if (delta > 0.035f) cloudPixels++;
                                else if (cloud.b - cloud.r > 0.06f) blueGaps++;
                            }
                            int skyPixels = cloudy.Length - firstSkyPixel;
                            Console.WriteLine($"UC_CAMERA_BROKEN_SKY deck={broken.Weather.cloudCoverLow:F3} bright={cloudPixels}/{skyPixels} blue={blueGaps}/{skyPixels} delta=[{minDelta:F4}, {maxDelta:F4}]");
                            Check(cloudPixels > skyPixels / 50 && blueGaps > skyPixels / 10,
                                "Task 38: the production cloud deck shows distinct bright cloud and blue gaps in the URP camera.");
                            Save(cloudy, "Task38-Daytime-Clouds");
                            return;
                        }
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                    await Task.Delay(50);
                } while (deadline.Elapsed < TimeSpan.FromSeconds(30));
                Check(false, "Task 38: cloud bake did not become renderable. " + lighting.CloudRenderingDiagnostic);
            }
            finally
            {
                camera.orthographic = true;
                camera.transform.SetPositionAndRotation(position, rotation);
                camera.clearFlags = clear;
                RenderTexture.active = incoming;
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                UnityEngine.Object.DestroyImmediate(pixels);
                UnityEngine.Object.DestroyImmediate(screenshot);
            }
        }
#endif

        /// <summary>Renders bounded TerrainLit pixels with ambient alone in pixel, mixed and vertex SH modes.</summary>
        /// <remarks>Isolated graphics batch entry; uses a 32-square target and uniform-normal test geometry.
        /// Checks nonzero L0/L2 ambient, matching modes and a zero-ambient control. Restores globals and releases native resources.
        /// This verifies the shader forward pass, not the owner's native terrain, camera or device appearance.</remarks>
        /// <exception cref="InvalidOperationException">Called outside batch mode.</exception>
        public static void RunTerrainAmbientBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Terrain ambient acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            try { TestTerrainAmbientRendering(); }
            catch (Exception error) { Check(false, "UC terrain ambient graphics exception: " + error); }
            Console.WriteLine(Report(failures.Count == 0));
            EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        private static void TestTerrainAmbientRendering()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("Terrain ambient pixel acceptance requires a graphics backend.");
            string[] vectors = { "unity_SHAr", "unity_SHAg", "unity_SHAb", "unity_SHBr", "unity_SHBg", "unity_SHBb", "unity_SHC",
                "_MainLightColor", "_MainLightPosition", "_AdditionalLightsCount", "_GlossyEnvironmentColor", "_WorldSpaceCameraPos", "_IrradianceGridDims" };
            string[] scalars = { "_UCEnvReflectionStrength", "_UCUnderwaterOn" };
            var previousVectors = new Vector4[vectors.Length];
            var previousScalars = new float[scalars.Length];
            for (int i = 0; i < vectors.Length; i++) previousVectors[i] = Shader.GetGlobalVector(vectors[i]);
            for (int i = 0; i < scalars.Length; i++) previousScalars[i] = Shader.GetGlobalFloat(scalars[i]);
            Texture previousProbe = Shader.GetGlobalTexture("unity_SpecCube0");
            RenderTexture previousTarget = RenderTexture.active;
            Material material = null; Mesh mesh = null; RenderTexture target = null; Texture2D pixels = null; Cubemap blackProbe = null;
            var commands = new CommandBuffer { name = "UC bounded terrain ambient pixels" };
            try
            {
                Shader shader = Shader.Find("UniverseCreator/TerrainLit");
                if (shader == null) throw new InvalidOperationException("TerrainLit shader is unavailable.");
                material = new Material(shader);
                int pass = material.FindPass("ForwardLit");
                if (pass < 0) throw new InvalidOperationException("TerrainLit forward pass is unavailable.");
                material.SetTexture("_Splat0", Texture2D.whiteTexture);
                // UC repair 29: native Terrain supplies these non-ShaderLab layer remaps; a plain fixture Material does not.
                for (int layer = 0; layer < 4; layer++) material.SetVector("_DiffuseRemapScale" + layer, Vector4.one);
                material.SetFloat("_Smoothness0", 0);
                material.SetFloat("_SmoothnessRemapMax", 0);
                material.SetFloat("_OcclusionStrength", 0);
                mesh = new Mesh { name = "UC ambient uniform-normal fixture" };
                mesh.vertices = new[] { new Vector3(-1, -1, 0.5f), new Vector3(-1, 1, 0.5f), new Vector3(1, 1, 0.5f), new Vector3(1, -1, 0.5f) };
                mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
                mesh.uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
                mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                target = new RenderTexture(32, 32, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                if (!target.Create()) throw new InvalidOperationException("Terrain ambient target allocation failed.");
                pixels = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true);
                blackProbe = new Cubemap(1, TextureFormat.RGBAFloat, false);
                for (int face = 0; face < 6; face++) blackProbe.SetPixel((CubemapFace)face, 0, 0, Color.clear);
                blackProbe.Apply(false, false);
                Shader.SetGlobalTexture("unity_SpecCube0", blackProbe);
                foreach (string vector in vectors) Shader.SetGlobalVector(vector, Vector4.zero);
                foreach (string scalar in scalars) Shader.SetGlobalFloat(scalar, 0);
                Shader.SetGlobalVector("_WorldSpaceCameraPos", new Vector4(0, 0, -2, 1));
                Shader.SetGlobalVector("_MainLightPosition", new Vector4(0, 1, 0, 0));
                var samples = new Color[3];
                for (int mode = 0; mode < 3; mode++)
                {
                    material.DisableKeyword("EVALUATE_SH_VERTEX"); material.DisableKeyword("EVALUATE_SH_MIXED");
                    if (mode == 1) material.EnableKeyword("EVALUATE_SH_MIXED");
                    if (mode == 2) material.EnableKeyword("EVALUATE_SH_VERTEX");
                    ShaderUtil.CompilePass(material, pass, true);
                    Check(ShaderUtil.IsPassCompiled(material, pass) && !ShaderUtil.ShaderHasError(shader),
                        "UC repair 29: actual terrain ambient variant compiles, mode " + mode);
                    for (int enabled = 0; enabled < 2; enabled++)
                    {
                        // Uniform normals make all three evaluation paths equivalent; nonzero L2 catches missing/doubled terms.
                        Shader.SetGlobalVector("unity_SHAr", new Vector4(0, 0, 0, enabled * 0.25f));
                        Shader.SetGlobalVector("unity_SHAg", new Vector4(0, 0, 0, enabled * 0.20f));
                        Shader.SetGlobalVector("unity_SHAb", new Vector4(0, 0, 0, enabled * 0.15f));
                        Shader.SetGlobalVector("unity_SHC", new Vector4(enabled * 0.04f, enabled * 0.03f, enabled * 0.02f, 0));
                        commands.Clear(); commands.SetRenderTarget(target); commands.ClearRenderTarget(false, true, Color.clear);
                        commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                        commands.DrawMesh(mesh, Matrix4x4.identity, material, 0, pass);
                        Graphics.ExecuteCommandBuffer(commands);
                        RenderTexture.active = target; pixels.ReadPixels(new Rect(16, 16, 1, 1), 0, 0, false); pixels.Apply(false, false);
                        Color sample = pixels.GetPixel(0, 0);
                        Console.WriteLine("UC_TERRAIN_AMBIENT mode=" + mode + " enabled=" + enabled + " rgba=" + sample.ToString("F6"));
                        Check(sample.a > 0.99f && !float.IsNaN(sample.r) && !float.IsInfinity(sample.r) &&
                            !float.IsNaN(sample.g) && !float.IsInfinity(sample.g) && !float.IsNaN(sample.b) && !float.IsInfinity(sample.b),
                            "UC repair 29: terrain forward pass draws finite pixels, mode " + mode + " ambient " + enabled);
                        if (enabled == 0) Check(Mathf.Max(sample.r, Mathf.Max(sample.g, sample.b)) < 0.0001f,
                            "UC repair 29: zero ambient/direct illumination remains dark without an artificial floor, mode " + mode);
                        else
                        {
                            samples[mode] = sample;
                            Check(sample.r > 0.05f && sample.g > 0.04f && sample.b > 0.03f,
                                "UC repair 29: real nonzero ambient reaches terrain pixels, mode " + mode);
                        }
                    }
                }
                for (int mode = 1; mode < 3; mode++)
                    Check(Mathf.Abs(samples[mode].r - samples[0].r) < 0.002f && Mathf.Abs(samples[mode].g - samples[0].g) < 0.002f &&
                        Mathf.Abs(samples[mode].b - samples[0].b) < 0.002f,
                        "UC repair 29: uniform-normal terrain preserves L0/L2 ambient across SH modes, mode " + mode);
            }
            finally
            {
                RenderTexture.active = previousTarget;
                for (int i = 0; i < vectors.Length; i++) Shader.SetGlobalVector(vectors[i], previousVectors[i]);
                for (int i = 0; i < scalars.Length; i++) Shader.SetGlobalFloat(scalars[i], previousScalars[i]);
                Shader.SetGlobalTexture("unity_SpecCube0", previousProbe);
                commands.Release();
                if (target != null) { target.Release(); UnityEngine.Object.DestroyImmediate(target); }
                if (pixels != null) UnityEngine.Object.DestroyImmediate(pixels);
                if (blackProbe != null) UnityEngine.Object.DestroyImmediate(blackProbe);
                if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh);
                if (material != null) UnityEngine.Object.DestroyImmediate(material);
            }
        }

#if UC_URP
        /// <summary>
        /// GWTS L-01/L-02 lighting acceptance: renders the production URP skybox through the real
        /// UCLightingSystemManager at noon, dawn, dusk and night (clear), plus an overcast and a fog
        /// condition, saving PNG captures beside the isolated project settings for visual comparison.
        /// </summary>
        /// <exception cref="InvalidOperationException">Called outside isolated batch mode.</exception>
        public static void RunLightingRenderBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Lighting render acceptance requires isolated batch mode.");
            checks = 0; failures.Clear();
            try { TestLightingDayCycleRenders(); }
            catch (Exception error) { Check(false, "UC lighting render exception: " + error); }
            Console.WriteLine(Report(failures.Count == 0));
            EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        private static void TestLightingDayCycleRenders()
        {
            const int width = 640, height = 360;
            RenderTexture incoming = RenderTexture.active;
            var target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            var pixels = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
            var screenshot = new Texture2D(width, height, TextureFormat.RGB24, false);
            var root = new GameObject("UC lighting day cycle render fixture"); root.SetActive(false);
            try
            {
                if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                    throw new InvalidOperationException("Lighting render acceptance needs a graphics backend.");
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                weather.latitudeDeg = 40f; weather.longitudeDeg = weather.standardMeridianDeg = 0f;
                weather.cloudCoverage = weather.fogDensity = 0f;
                var lighting = root.AddComponent<UCLightingSystemManager>(); lighting.enabled = false;
                lighting.settings.exposureMode = ExposureMode.Physical;
                var camera = root.AddComponent<Camera>(); camera.enabled = false;
                root.SetActive(true);
                camera.orthographic = false;
                camera.transform.SetPositionAndRotation(new Vector3(0f, 120f, 0f), Quaternion.Euler(-12f, 0f, 0f));
                camera.clearFlags = CameraClearFlags.Skybox;
                camera.fieldOfView = 60f;
                camera.nearClipPlane = 0.3f;
                camera.farClipPlane = 1000f;
                camera.allowHDR = true;
                if (!target.Create()) throw new InvalidOperationException("Lighting render target allocation failed.");
                var request = new UniversalRenderPipeline.SingleCameraRequest { destination = target };
                Color[] Capture()
                {
                    if (!RenderPipeline.SupportsRenderRequest(camera, request))
                        throw new InvalidOperationException("The lighting render pipeline became unavailable.");
                    RenderPipeline.SubmitRenderRequest(camera, request);
                    RenderTexture.active = target;
                    pixels.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    pixels.Apply(false, false);
                    return pixels.GetPixels();
                }
                void Save(Color[] image, string name)
                {
                    for (int i = 0; i < image.Length; i++)
                    {
                        Color color = image[i];
                        image[i] = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.gamma : color;
                    }
                    screenshot.SetPixels(image);
                    screenshot.Apply(false, false);
                    string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), name + ".png");
                    System.IO.File.WriteAllBytes(path, screenshot.EncodeToPNG());
                    Console.WriteLine("UC_LIGHTING_RENDER " + path);
                }
                float Luminance(Color color) => 0.2126f * color.r + 0.7152f * color.g + 0.0722f * color.b;
                float noonLum = 0f, nightLum = 0f;
                foreach (var entry in new[] { ("noon", 12f), ("dawn", 5.9f), ("dusk", 18.1f), ("night", 0f) })
                {
                    weather.cloudCoverage = weather.fogDensity = 0f;
                    weather.SetCalendarTime(3000, 80, entry.Item2);
                    var sample = weather.SampleEnvironmentAt(Vector3.zero);
                    lighting.ResetEnvironmentLighting();
                    if (!lighting.BeginSampleLighting(camera, sample, out var previous, out float exposure))
                        throw new InvalidOperationException("Lighting render camera was not admitted at " + entry.Item1 + ".");
                    try
                    {
                        Color[] image = Capture();
                        Color top = image[width * (height - 24) + width / 2];
                        Color mid = image[width * (height / 2) + width / 2];
                        float lum = Luminance(top);
                        Console.WriteLine($"UC_LIGHTING_RENDER_STEP {entry.Item1} hour={entry.Item2:F2} elev={sample.Clock.elevationDeg:F2} " +
                            $"exposure={exposure:F4} top={top:F4} mid={mid:F4} lum={lum:F4}");
                        Check(IsFinite(top.r) && IsFinite(top.g) && IsFinite(top.b), "Lighting render is finite at " + entry.Item1 + ".");
                        if (entry.Item1 == "noon") noonLum = lum;
                        if (entry.Item1 == "night") nightLum = lum;
                        if (entry.Item1 == "noon")
                            Check(top.b > top.r && lum > 0.05f, "Lighting render noon sky is blue and bright.");
                        if (entry.Item1 == "night")
                            Check(lum < 0.05f && lum < noonLum * 0.5f, "Lighting render night sky is dark.");
                        if (entry.Item1 == "dawn" || entry.Item1 == "dusk")
                            Check(top.r > top.b * 0.5f, "Lighting render " + entry.Item1 + " horizon keeps warm light.");
                        Save(image, "LightingRender-" + entry.Item1);
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                }
                Check(noonLum > nightLum * 2f, "Lighting render noon is brighter than night.");
                // GWTS L-02 weather conditions: overcast and fog sky captures through the same driver.
                foreach (var condition in new[] { WeatherCondition.Overcast, WeatherCondition.Fog })
                {
                    WeatherConditionTargets targets = WeatherConditions.Targets(condition);
                    weather.cloudCoverage = targets.cloudCover;
                    weather.fogDensity = targets.fogDensity;
                    weather.SetCalendarTime(3000, 80, 12f);
                    var sample = weather.SampleEnvironmentAt(Vector3.zero);
                    lighting.ResetEnvironmentLighting();
                    if (!lighting.BeginSampleLighting(camera, sample, out var previous, out float exposure))
                        throw new InvalidOperationException("Lighting render camera was not admitted for " + condition + ".");
                    try
                    {
                        Color[] image = Capture();
                        Color top = image[width * (height - 24) + width / 2];
                        Console.WriteLine($"UC_LIGHTING_RENDER_STEP {condition} cloud={targets.cloudCover:F2} fog={targets.fogDensity:F5} " +
                            $"exposure={exposure:F4} top={top:F4}");
                        Check(IsFinite(top.r) && IsFinite(top.g) && IsFinite(top.b), "Lighting render is finite for " + condition + ".");
                        Save(image, "LightingRender-" + condition);
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                }
            }
            finally
            {
                RenderTexture.active = incoming;
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                UnityEngine.Object.DestroyImmediate(pixels);
                UnityEngine.Object.DestroyImmediate(screenshot);
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
#endif
    }
}
