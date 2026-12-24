// UC celestial repair: real catalog, coordinate/season limits and existing camera/owner publication.
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UniverseCreator.TerrainSystem;
using UniverseCreator.TerrainSystem.Lighting;
using UniverseCreator.Weather;
using LightingSettings = UniverseCreator.TerrainSystem.Lighting.LightingSettings; // UC celestial repair: distinguish the saved UC model from Unity's lightmapping asset.

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        /// <summary>Compiles celestial passes and reads bounded star-contrast pixels on the active Editor graphics backend.</summary>
        /// <remarks>Main-thread batch entry; requires graphics, not -nographics. Exits with test status after restoring fixture state.
        /// Controlled atlas/deck inputs check shader response, not host appearance, human-eye thresholds or device performance.</remarks>
        public static void RunCelestialShaderBatch()
        {
            checks = 0; failures.Clear(); Material material = null;
            try
            {
                if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                    throw new InvalidOperationException("The celestial shader gate requires an active graphics backend.");
                Shader shader = Shader.Find("UniverseCreator/Skybox");
                if (shader == null) throw new InvalidOperationException("The UC celestial sky shader is missing.");
                material = new Material(shader);
                Check(material.passCount > 0 && material.passCount <= 8, "UC celestial sky has a bounded rendered pass count.");
                for (int pass = 0; pass < Math.Min(material.passCount, 8); pass++)
                {
                    ShaderUtil.CompilePass(material, pass, true);
                    Check(ShaderUtil.IsPassCompiled(material, pass) && !ShaderUtil.ShaderHasError(shader),
                        "UC celestial sky pass " + pass + " compiles on " + SystemInfo.graphicsDeviceType + ".");
                }
                foreach (var message in ShaderUtil.GetShaderMessages(shader))
                    Check(message.severity != UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error &&
                        message.severity != UnityEditor.Rendering.ShaderCompilerMessageSeverity.Warning,
                        "UC celestial shader compiler: " + message.message);
                TestRenderedStarContrast(); // UC repair 36: compilation alone cannot establish progressive stellar contrast.
            }
            catch (Exception error) { Check(false, "UC celestial graphics compiler exception: " + error); }
            finally { if (material != null) UnityEngine.Object.DestroyImmediate(material); }
            Console.WriteLine(Report(failures.Count == 0)); EditorApplication.Exit(failures.Count == 0 ? 0 : 1);
        }

        // UC repair 36: controlled fluxes isolate the actual sky/cloud passes from catalog placement and human perception.
        private static void TestRenderedStarContrast()
        {
            var root = new GameObject("UC rendered stellar contrast fixture"); root.SetActive(false);
            Mesh mesh = null; RenderTexture target = null; Texture2D pixels = null, atlas = null;
            RenderTexture incomingTarget = RenderTexture.active;
            Vector4 incomingCamera = Shader.GetGlobalVector("_WorldSpaceCameraPos");
            var commands = new CommandBuffer { name = "UC rendered stellar contrast" };
            try
            {
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                weather.latitudeDeg = weather.longitudeDeg = weather.standardMeridianDeg = 0;
                weather.cloudCoverage = weather.fogDensity = 0;
                var lighting = root.AddComponent<UCLightingSystemManager>(); lighting.enabled = false;
                lighting.settings.exposureMode = ExposureMode.Physical;
                var camera = root.AddComponent<Camera>(); camera.enabled = false;
                root.SetActive(true); // OnDestroy must retire the actual driver's retained native caches.
                mesh = new Mesh { name = "UC stellar upward-ray fixture" };
                mesh.vertices = new[] { new Vector3(-0.2f, 1, -0.2f), new Vector3(-0.2f, 1, 0.2f),
                    new Vector3(0.2f, 1, 0.2f), new Vector3(0.2f, 1, -0.2f) };
                mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                var projection = Matrix4x4.zero;
                projection.m00 = projection.m12 = 5; projection.m21 = 0.5f; projection.m33 = 1;
                target = new RenderTexture(32, 32, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                if (!target.Create()) throw new InvalidOperationException("Stellar contrast target allocation failed.");
                pixels = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true);
                atlas = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true) { filterMode = FilterMode.Point };
                var properties = new MaterialPropertyBlock();
                float sourceFlux = 0;
                Vector4 publishedStars = Vector4.zero;
                Material sky = null;
                int skyPass = -1;
                float Luminance(Color color) => 0.2126f * color.r + 0.7152f * color.g + 0.0722f * color.b;
                Color Read(float flux, float altitude = 90, float cloud = 0, float haze = -1,
                    float azimuth = 0, float magnification = 1, bool showSun = true)
                {
                    if (sky == null || skyPass < 0)
                        throw new InvalidOperationException("The driver-bound sky pass is missing.");
                    atlas.SetPixel(0, 0, new Color(flux, flux, flux, 1)); atlas.Apply(false, false);
                    Quaternion rotation = Quaternion.AngleAxis(azimuth, Vector3.up) * Quaternion.Euler(90 - altitude, 0, 0);
                    Vector3 direction = rotation * Vector3.up;
                    properties.Clear(); properties.SetTexture("_UCStars", atlas);
                    properties.SetMatrix("_UCWorldToEquatorial", Matrix4x4.Rotate(Quaternion.FromToRotation(direction, Vector3.right)));
                    Vector4 stars = publishedStars; if (haze >= 0) stars.y = haze;
                    properties.SetVector("_UCStarParams", stars);
                    if (!showSun)
                    {
                        Vector4 discs = Shader.GetGlobalVector("_UCSkyDiscParams");
                        properties.SetVector("_UCSkyDiscParams", new Vector4(0, 0, discs.z, discs.w));
                    }
                    properties.SetTexture("_UCCloudNoise", Texture2D.whiteTexture);
                    properties.SetVector("_UCCloudShape0", new Vector4(cloud, 1, 1, 1));
                    properties.SetVector("_UCCloudShape1", Vector4.zero); properties.SetVector("_UCCloudShape2", Vector4.zero);
                    properties.SetVector("_UCCloudDrift0", new Vector4(0, 0, 1000, 0));
                    properties.SetVector("_UCCloudQuality", new Vector4(1, 0, 0, 0));
                    properties.SetVector("_UCCloudLit", Vector4.zero); properties.SetVector("_UCCloudAmbient", Vector4.zero);
                    properties.SetFloat("_UCCloudMetresPerUv", 1000);
                    commands.Clear(); commands.SetRenderTarget(target); commands.ClearRenderTarget(false, true, Color.clear);
                    commands.SetGlobalVector("_WorldSpaceCameraPos", Vector4.zero);
                    Matrix4x4 sampleProjection = projection;
                    sampleProjection.m00 *= magnification;
                    sampleProjection.m12 *= magnification;
                    commands.SetViewProjectionMatrices(Matrix4x4.Rotate(Quaternion.Inverse(rotation)), sampleProjection);
                    commands.DrawMesh(mesh, Matrix4x4.Rotate(rotation), sky, 0, skyPass, properties);
                    Graphics.ExecuteCommandBuffer(commands);
                    RenderTexture.active = target; pixels.ReadPixels(new Rect(16, 16, 1, 1), 0, 0, false); pixels.Apply(false, false);
                    Color result = pixels.GetPixel(0, 0);
                    Check(result.a > 0.99f && IsFinite(result.r) && IsFinite(result.g) && IsFinite(result.b),
                        "UC stellar shader draws finite sky pixels with the actual retained material.");
                    return result;
                }
                bool Begin(in EnvironmentSampleProduct sample, out UCLightingSystemManager.LightingViewState previous)
                {
                    lighting.ResetEnvironmentLighting();
                    bool admitted = lighting.BeginSampleLighting(camera, sample, out previous, out _);
                    Check(admitted, "UC stellar graphics view admitted.");
                    if (!admitted) return false;
                    sky = RenderSettings.skybox; publishedStars = Shader.GetGlobalVector("_UCStarParams");
                    skyPass = sky != null ? sky.FindPass("Skybox") : -1;
                    return true;
                }
                var skyWeather = weather.SampleEnvironmentAt(Vector3.zero).Weather;
                var noon = HorizonSample(skyWeather, 70, 90);
                if (Begin(noon, out var noonPrevious))
                {
                    try
                    {
                        Color upper = Read(0, 55);
                        Color lower = Read(0, -45);
                        Vector4 expected = sky.GetVector("_UCSkyGroundRadiance");
                        Check(upper.b > upper.r && Luminance(upper) > 0,
                            "UC clear noon renders a blue upper sky under the physical exposure.");
                        // Task 38: stress the bright background without changing the scene meter or solar glare.
                        float exposure = sky.GetFloat("_SkyExposure");
                        try
                        {
                            sky.SetFloat("_SkyExposure", exposure * 64);
                            Color bright = Read(0, 55, showSun: false);
                            Console.WriteLine($"UC_DAY_SKY normal={upper} bright={bright}");
                            Check(bright.b < 1 && bright.b > bright.g && bright.g > bright.r &&
                                Mathf.Abs(bright.r * upper.b - upper.r * bright.b) < 1e-4f,
                                "UC bright background retains blue without clipping or shifting the hue.");
                        }
                        finally { sky.SetFloat("_SkyExposure", exposure); }
                        Check(Luminance(lower) > 0 && Mathf.Abs(lower.r - expected.x) < 0.001f &&
                            Mathf.Abs(lower.g - expected.y) < 0.001f && Mathf.Abs(lower.b - expected.z) < 0.001f,
                            "UC clear noon below the horizon renders exposed ground rather than repeated horizon sky.");
                        // Task 37: zoom the sampling rays to resolve the half-degree disc. Leave the underlying LUT and exposure bound.
                        float GlareAt(float altitude) => Luminance(Read(0, altitude, azimuth: 90, magnification: 16) -
                            Read(0, altitude, azimuth: 90, magnification: 16, showSun: false));
                        float nearSun = GlareAt(69), awayFromSun = GlareAt(65);
                        Console.WriteLine("UC_SOLAR_HALO near=" + nearSun + " away=" + awayFromSun);
                        Check(nearSun > 0.005f && nearSun <= 0.121f && Mathf.Abs(awayFromSun) < 1e-5f &&
                            Mathf.Abs(GlareAt(-45)) < 1e-5f,
                            "UC direct solar glare falls away locally and leaves distant sky and ground unchanged.");
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(noonPrevious); }
                }
                Color ReadHorizon(float hourAngle)
                {
                    var lowSun = HorizonSample(skyWeather, 5, 90, hourAngle);
                    if (!Begin(lowSun, out var previous)) return Color.clear;
                    try { return Read(0, 9, azimuth: 90, showSun: false); }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                }
                Color dawn = ReadHorizon(-85), dusk = ReadHorizon(85);
                Console.WriteLine($"UC_TWILIGHT_SKY dawn={dawn} dusk={dusk}");
                Check(dawn.r > dawn.g && dawn.g > dawn.b && dusk.r > dusk.g && dusk.g > dusk.b &&
                    dawn.g * dusk.r > dusk.g * dawn.r,
                    "UC rendered low-sun sky shows gold at dawn and a redder dusk under matched conditions.");
                float[] elevations = { -18, -15, -12, -9, -6, 2 };
                var rising = new float[elevations.Length];
                var contrasts = new float[elevations.Length];
                for (int reverse = 0; reverse < 2; reverse++)
                    for (int step = 0; step < elevations.Length; step++)
                    {
                        int index = reverse == 0 ? step : elevations.Length - 1 - step;
                        var sample = HorizonSample(skyWeather, elevations[index], 90);
                        if (!Begin(sample, out var previous)) continue;
                        try
                        {
                            // Fixed source flux bounds the night contribution to 0.1 without changing it across twilight.
                            if (sourceFlux == 0) sourceFlux = 0.1f / Mathf.Max(publishedStars.x, 1e-6f);
                            Color background = Read(0), bright = Read(sourceFlux), faint = Read(sourceFlux * 0.01f);
                            float delta = Luminance(bright - background), faintDelta = Luminance(faint - background);
                            float contrast = delta / Mathf.Max(Luminance(background), 1e-6f);
                            Console.WriteLine("UC_STELLAR_CONTRAST elevation=" + elevations[index] + " reverse=" + reverse +
                                " background=" + background.ToString("F7") + " brightDelta=" + delta + " faintDelta=" + faintDelta + " contrast=" + contrast);
                            if (publishedStars.x > 0)
                            {
                                Check(delta >= -1e-6f && faintDelta >= -1e-6f, "UC stars add nonnegative radiance to the sky.");
                                if (delta > 1e-5f)
                                    Check(faintDelta > 0 && Mathf.Abs(delta - 100 * faintDelta) < delta * 0.02f + 1e-6f,
                                        "UC rendered stars retain the independently known five-magnitude 100:1 flux ratio.");
                            }
                            else Check(Mathf.Abs(delta) < 1e-6f, "UC rendered civil/daylight sky excludes the stellar contribution.");
                            if (reverse == 0) { rising[index] = delta; contrasts[index] = contrast; }
                            else Check(Mathf.Abs(delta - rising[index]) < Mathf.Abs(rising[index]) * 0.001f + 1e-6f,
                                "UC rendered stellar contribution is deterministic on reverse seeks at " + elevations[index]);
                            if (reverse == 0 && index == 0)
                            {
                                float halfCloud = Luminance(Read(sourceFlux, 90, 0.5f) - Read(0, 90, 0.5f));
                                float covered = Luminance(Read(sourceFlux, 90, 1) - Read(0, 90, 1));
                                Check(delta > 1e-4f && Mathf.Abs(halfCloud - delta * 0.5f) < delta * 0.02f && Mathf.Abs(covered) < 1e-6f,
                                    "UC sky cloud composition progressively attenuates and fully occludes the stellar contribution.");
                                float clear = Luminance(Read(sourceFlux, 15, 0, 1) - Read(0, 15, 0, 1));
                                float hazy = Luminance(Read(sourceFlux, 15, 0, 5) - Read(0, 15, 0, 5));
                                Check(clear > 1e-6f && hazy >= 0 && hazy < clear,
                                    "UC actual stellar shader attenuates low-altitude stars through increased atmospheric haze.");
                            }
                        }
                        finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                    }
                Check(contrasts[0] > contrasts[3] && contrasts[3] > contrasts[4] && rising[0] > 0,
                    "UC rendered stars gain sky contrast between civil twilight, deeper twilight and astronomical night.");
                int darkestDay = 1, moonlitDay = 1; float minimumMoon = float.MaxValue, maximumMoon = 0;
                for (int day = 1; day <= 30; day++)
                {
                    weather.SetCalendarTime(3000, day, 0);
                    ClockState clock = weather.SampleEnvironmentAt(Vector3.zero).Clock;
                    float moon = ExposureModel.MoonIlluminanceLux(clock.lunarElevationDeg, clock.lunarIlluminatedFraction);
                    if (moon < minimumMoon) { minimumMoon = moon; darkestDay = day; }
                    if (moon > maximumMoon) { maximumMoon = moon; moonlitDay = day; }
                }
                Check(minimumMoon < 0.001f && maximumMoon > 0.1f,
                    "UC rendered star fixture finds actual moonless and moonlit calendar nights.");
                var moonContrasts = new float[2]; float moonFlux = 0, moonlessSky = 0;
                for (int mode = 0; mode < 2; mode++)
                {
                    weather.SetCalendarTime(3000, mode == 0 ? darkestDay : moonlitDay, 0);
                    var sample = weather.SampleEnvironmentAt(Vector3.zero);
                    if (!Begin(sample, out var previous)) continue;
                    try
                    {
                        if (mode == 0) moonFlux = 0.05f / Mathf.Max(publishedStars.x, 1e-6f);
                        Color background = Read(0), star = Read(moonFlux);
                        if (mode == 0)
                        {
                            moonlessSky = Luminance(background);
                            Color horizon = Read(0, 1);
                            Check(moonlessSky > 0 && moonlessSky < 0.04f && Luminance(horizon) < 0.04f,
                                "UC clear moonless midnight keeps the exposed zenith and horizon dark.");
                        }
                        else Check(Luminance(background) > moonlessSky,
                            "UC actual moonlit midnight is brighter than a moonless night under automatic exposure.");
                        float delta = Luminance(star - background);
                        moonContrasts[mode] = delta / Mathf.Max(Luminance(background), 1e-6f);
                        Console.WriteLine("UC_STELLAR_MOON mode=" + mode + " day=" + sample.Clock.dayOfYear +
                            " background=" + background.ToString("F7") + " delta=" + delta + " contrast=" + moonContrasts[mode]);
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                }
                // UC repair 36: common exposure alone leaves local contrast unchanged. Require a clear drop above readback noise.
                Check(moonContrasts[0] > 0.01f && moonContrasts[1] > 1e-4f && moonContrasts[1] < moonContrasts[0] * 0.5f,
                    "UC actual moonlit sky substantially reduces rendered star contrast on the shared exposure while stars remain visible.");
            }
            finally
            {
                RenderTexture.active = incomingTarget; Shader.SetGlobalVector("_WorldSpaceCameraPos", incomingCamera);
                commands.Release(); UnityEngine.Object.DestroyImmediate(root);
                if (target != null) { target.Release(); UnityEngine.Object.DestroyImmediate(target); }
                if (pixels != null) UnityEngine.Object.DestroyImmediate(pixels);
                if (atlas != null) UnityEngine.Object.DestroyImmediate(atlas);
                if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh);
            }
        }

        private static void TestCatalogStars()
        {
            Check(!StarSky.TryRead(null, out _, out _, out _) && !StarSky.TryRead("invalid", out _, out _, out _),
                "UC stars reject missing/malformed catalog lines.");
            var source = Resources.Load<TextAsset>(StarSky.ResourcePath);
            Check(source != null, "UC stars original catalog is available through the runtime resource path.");
            if (source == null) return;
            Vector3 polaris = Vector3.zero; bool found = false;
            using (var reader = new System.IO.StringReader(source.text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    if (line.StartsWith(" 424") && StarSky.TryRead(line, out float ra, out float dec, out float mag))
                    {
                        float r = ra * Mathf.Deg2Rad, d = dec * Mathf.Deg2Rad;
                        polaris = new Vector3(Mathf.Cos(d) * Mathf.Cos(r), Mathf.Sin(d), Mathf.Cos(d) * Mathf.Sin(r));
                        found = Math.Abs(ra - 37.95f) < 0.1 && dec > 89 && mag < 3;
                    }
            }
            Check(found, "UC stars Polaris HR 424 uses its retained J2000 coordinates, not a random northern point.");
            Check(360f / StarSky.Width < 0.18f && 180f / StarSky.Height < 0.18f &&
                (long)StarSky.Width * StarSky.Height * 8 <= 16L * 1024 * 1024,
                "UC stars retain sub-0.18-degree sampling within 16 MiB native pixel storage.");
            Resources.UnloadAsset(source);
            Color low = SkyModel.SunColorLinear(2, 10, 2.2f), high = SkyModel.SunColorLinear(80, 10, 2.2f);
            Check(low == high, "UC sun spectrum changes through supplied atmospheric path, without a second altitude-temperature ramp.");
            float diameter = LightingConstants.SunDiscDiameterDeg;
            Check(StarSky.Visibility(-18, diameter) == 1 && StarSky.Visibility(-6, diameter) < 0.02f &&
                StarSky.Visibility(-12.001f, diameter) > StarSky.Visibility(-12, diameter) &&
                StarSky.Visibility(-12, diameter) - StarSky.Visibility(-11.999f, diameter) < 0.001,
                "UC stars fade continuously through twilight without time-band snapping.");
            Check(StarSky.Visibility(-0.25f * diameter, diameter) == 0 &&
                StarSky.Visibility(-0.4f * diameter, diameter) > 0 && StarSky.Visibility(0, diameter) == 0,
                "Task 37 stars finish fading between five and twenty percent visible solar disc.");
            var root = new GameObject("UC catalog stars acceptance"); root.SetActive(false);
            Texture nativeStars = null;
            try
            {
                var world = root.AddComponent<UniverseCreatorObject>(); world.enabled = false; world.autoRegenerate = false;
                var weather = root.AddComponent<UCWeatherSystemManager>(); weather.enabled = false;
                weather.longitudeDeg = weather.standardMeridianDeg = 0;
                weather.cloudCoverage = weather.fogDensity = 0;
                var lighting = root.AddComponent<UCLightingSystemManager>(); lighting.enabled = false;
                lighting.settings.moonIntensity = 1; // Test the clear full-moon reference with the authored trim removed.
                var camera = root.AddComponent<Camera>(); camera.enabled = false;
                // UC celestial repair: Unity dispatches OnDestroy only for previously active GameObjects.
                // Keep drivers disabled while exercising the native owner-destruction path.
                root.SetActive(true);
                var so = new SerializedObject(lighting);
                Check(so.FindProperty("settings.enableStars") != null && so.FindProperty("settings.starBrightness") != null,
                    "UC stars expose real saved Enable Stars and Star Brightness controls.");
                lighting.settings.enableStars = false;
                lighting.settings.starBrightness = 1.5f;
                var saved = JsonUtility.FromJson<LightingSettings>(JsonUtility.ToJson(lighting.settings));
                Check(!saved.enableStars && saved.starBrightness == 1.5f,
                    "UC star checkbox and brightness survive supported settings serialization.");
                int darkestDay = 1, moonlitDay = 1; float minimumMoon = float.MaxValue, maximumMoon = 0;
                for (int day = 1; day <= 30; day++)
                {
                    weather.latitudeDeg = 0; weather.SetCalendarTime(3000, day, 0);
                    ClockState clock = weather.SampleEnvironmentAt(Vector3.zero).Clock;
                    float moon = ExposureModel.MoonIlluminanceLux(clock.lunarElevationDeg, clock.lunarIlluminatedFraction);
                    if (moon < minimumMoon) { minimumMoon = moon; darkestDay = day; }
                    if (moon > maximumMoon) { maximumMoon = moon; moonlitDay = day; }
                }
                Check(maximumMoon > 0.1f && minimumMoon < 0.001f, "UC star fixture finds genuine moonless and near-full moon nights from the existing clock.");
                foreach (float latitude in new[] { -45f, 0f, 45f })
                {
                    weather.latitudeDeg = latitude; weather.SetCalendarTime(3000, 80, 0);
                    ClockState clock = weather.SampleEnvironmentAt(Vector3.zero).Clock;
                    Matrix4x4 rotation = StarSky.WorldToEquatorial(clock);
                    Vector3 local = rotation.transpose.MultiplyVector(polaris);
                    Check(Mathf.Abs(local.magnitude - 1) < 0.0001f &&
                        (latitude < 0 ? local.y < -0.69f : latitude > 0 ? local.y > 0.69f && local.z > 0.69f : Math.Abs(local.y) < 0.02),
                        "UC Polaris latitude/horizon and orthonormal rotation at latitude " + latitude);
                }
                weather.latitudeDeg = 0; weather.SetCalendarTime(3000, 80, 0);
                var midnight = weather.SampleEnvironmentAt(Vector3.zero);
                Matrix4x4 before = StarSky.WorldToEquatorial(midnight.Clock);
                weather.SetCalendarTime(3000, 80, 0.0001f);
                Matrix4x4 after = StarSky.WorldToEquatorial(weather.SampleEnvironmentAt(Vector3.zero).Clock);
                Check((before.MultiplyVector(Vector3.forward) - after.MultiplyVector(Vector3.forward)).sqrMagnitude < 1e-6f,
                    "UC star orientation advances continuously with fractional game time.");
                float darkContrast = 0;
                foreach (int mode in new[] { 0, 1, 2, 3 })
                {
                    lighting.settings.enableStars = mode != 1;
                    lighting.settings.starBrightness = mode == 2 ? 2 : 1;
                    weather.SetCalendarTime(3000, mode == 2 ? moonlitDay : mode == 3 ? 80 : darkestDay, mode == 3 ? 12 : 0);
                    var sample = weather.SampleEnvironmentAt(camera.transform.position);
                    Texture incoming = Shader.GetGlobalTexture("_UCStars");
                    Matrix4x4 incomingRotation = Shader.GetGlobalMatrix("_UCWorldToEquatorial");
                    Vector4 incomingParams = Shader.GetGlobalVector("_UCStarParams");
                    bool admitted = lighting.BeginSampleLighting(camera, sample, out var previous, out float exposure);
                    Check(admitted, "UC catalog stars use the existing lighting view owner, mode " + mode);
                    if (!admitted) continue;
                    try
                    {
                        nativeStars = Shader.GetGlobalTexture("_UCStars");
                        Check(nativeStars is Texture2D atlas && atlas.width == StarSky.Width && atlas.height == StarSky.Height && !atlas.isReadable,
                            "UC stars bounded native texture releases its CPU copy, mode " + mode);
                        float strength = Shader.GetGlobalVector("_UCStarParams").x;
                        var atmosphere = lighting.AtmosphereForSample(sample, out _);
                        Check(Shader.GetGlobalVector("_UCStarParams").y == atmosphere.turbidity &&
                            Shader.GetGlobalVector("_UCStarParams").z == AtmoConstants.AirMassDenominatorFloor,
                            "UC star attenuation receives the same captured atmospheric turbidity as the sky, mode " + mode);
                        if (mode == 0 || mode == 2)
                        {
                            // Task 37: the exposure floor limits display gain. Measure contrast against the exposed sky.
                            Color sky = lighting.SkyRadianceForSample(Vector3.up, atmosphere, sample);
                            float skyLuminance = exposure * (0.2126f * sky.r + 0.7152f * sky.g + 0.0722f * sky.b);
                            float contrast = strength / Mathf.Max(skyLuminance, 1e-6f);
                            Console.WriteLine("UC_CATALOG_MOON mode=" + mode + " strength=" + strength +
                                " sky=" + skyLuminance + " contrast=" + contrast);
                            if (mode == 0) darkContrast = contrast;
                            else Check(contrast < darkContrast * 0.1f,
                                "UC clear full-moon sky suppresses faint star contrast even at twice the authored brightness.");
                        }
                        Check(mode == 1 || mode == 3 ? strength == 0 : strength > 0 && !float.IsInfinity(strength),
                            "UC stars enabled/night versus disabled/day publication, mode " + mode);
                        var data = (StarSky)typeof(UCLightingSystemManager).GetField("starSky",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(lighting);
                        Check(data.Count > 9000 && Math.Abs(strength - (mode == 1 || mode == 3 ? 0 : data.RadianceScale * exposure * lighting.settings.starBrightness)) < 0.0001f,
                            "UC star magnitudes/shared exposure consume the saved brightness, mode " + mode);
                    }
                    finally { UCLightingSystemManager.RestoreSampleLighting(previous); }
                    Check(Shader.GetGlobalTexture("_UCStars") == incoming && Shader.GetGlobalMatrix("_UCWorldToEquatorial") == incomingRotation &&
                        Shader.GetGlobalVector("_UCStarParams") == incomingParams,
                        "UC stars restore incoming camera texture, rotation and visibility, mode " + mode);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
            Check(nativeStars == null, "UC stars owner teardown destroys its native catalog texture after views restore.");
        }
    }
}
