// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Texture.cs - GWTS terrain material path:
//    world_texture masks    build UC_Mask_* packed textures (R metal, G AO, B height, A smoothness)
//    world_texture layers   author the 8 TerrainLayer assets (guide channel order, slot 4 = Snow) + creator.terrainLayers
//    world_texture setlayers [probe|all]  write the palette into every TerrainData (keeps alphamaps)
//    world_texture build    author the V6.5 23-node texture graph (GrandWorld_Texture.asset)
//    world_texture validate GraphValidationReport on the texture graph
//    world_texture apply [129|257|513]  bind + run the stock Texture Graph window on accepted ground
//    world_texture alphaprobe [label] [count]  mean layer coverage of sampled terrains
//    world_texture monitor  report the live texture monitor state
//    world_texture ground [restore]  how much accepted ground the texture bake can offer
//    world_texture cancel   stop a running texture bake (TextureGraphBake.CancelAll)
//    world_texture status   report layer assets, palette and texture status
//    world_texture all      masks + layers + setlayers all + build
//  Channel contract (guide p.38, D38): 0 Rock, 1 Cliff Rock, 2 Mud/Silt, 3 Sand, 4 Snow,
//  5 Reserved Road, 6 Grass, 7 Forest Floor. Water-bare beds/shore resolve to layer 2.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator;
using UniverseCreator.Editor.Windows;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Texturing;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        public const string GeneratedFolder = "Assets/GWTS/World/GrandWorld/Generated";
        public const string MasksFolder = GeneratedFolder + "/Masks";
        private const string SurfacesRoot = "Assets/UniverseCreator/Content/Surfaces";
        private const string TerrainLayersRoot = "Assets/Terrain Layer";
        private const string TextureMaterialName = "GrandWorld_Terrain";

        private static readonly string[] TerrainLayerNames = { "Rock", "Cliff Rock", "Mud", "Sand", "Snow", "Reserved Road", "Grass", "Forest Floor" };
        private static readonly string[] TerrainLayerSets = { "Rock051", "Rock063", "Ground094B", "DampBeachSand", "Snow015", "Rock051", "Grass001", "Ground108" };
        private static readonly string[] TerrainLayerColorFiles =
        {
            "Rock051_2K-PNG_Color.png", "Rock063_2K-PNG_Color.png", "Ground094B_1K-PNG_Color.png", "damp_beach_sand_1K_Color.jpg",
            "Snow015_2K-PNG_Color.png", "Rock051_2K-PNG_Color.png", "Grass001_2K-PNG_Color.png", "Ground108_2K-PNG_Color.png"
        };
        private static readonly string[] TerrainLayerNormalFiles =
        {
            "Rock051_2K-PNG_NormalGL.png", "Rock063_2K-PNG_NormalGL.png", "Ground094B_1K-PNG_NormalGL.png", "damp_beach_sand_1K_NormalGL.exr",
            "Snow015_2K-PNG_NormalGL.png", "Rock051_2K-PNG_NormalGL.png", "Grass001_2K-PNG_NormalGL.png", "Ground108_2K-PNG_NormalGL.png"
        };
        private static readonly string[] TerrainLayerMaskNames =
        {
            "UC_Mask_Rock051", "UC_Mask_Rock063", "UC_Mask_Ground094B", "UC_Mask_DampBeachSand",
            "UC_Mask_Snow015", "UC_Mask_Rock051", "UC_Mask_Grass001", "UC_Mask_Ground108"
        };
        private static readonly float[] TerrainLayerTiles = { 6f, 9f, 4f, 7f, 10f, 2f, 2f, 2f };
        private static readonly float[] TerrainLayerSmoothness = { 0.2f, 0.18f, 0.25f, 0.15f, 0.1f, -1f, -1f, -1f };

        private static bool texMonActive;
        private static GameObject texMonRoot;
        private static UCWorldGraphBindings texMonBindings;
        private static DateTime texMonStart;
        private static DateTime texMonLastLog;
        private static DateTime texMonLastFile;
        private static string texMonLastStatus = string.Empty;

        public static void WorldTexture(string[] parts)
        {
            string sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "status";
            switch (sub)
            {
                case "status": TextureStatusReport(); break;
                case "masks": TextureBuildMasks(); break;
                case "layers": TextureFixLayers(); break;
                case "setlayers": TextureAssignPalette(parts.Length > 2 ? parts[2].ToLowerInvariant() : "probe"); break;
                case "all": TextureBuildMasks(); TextureFixLayers(); TextureAssignPalette("all"); TextureBuildGraph(); break;
                case "build": TextureBuildGraph(); break;
                case "validate": TextureValidate(); break;
                case "apply": TextureApply(parts); break;
                case "alphaprobe": AlphaProbe(parts.Length > 2 ? parts[2] : "probe", parts.Length > 3 ? (int)F(parts, 3, 4f) : 4); break;
                case "monitor": Debug.Log("[GWTS] texture monitor: active=" + texMonActive + " lastStatus=" + (texMonBindings != null ? texMonBindings.TextureStatus : "(none)")); break;
                case "ground": TextureGroundProbe(parts.Length > 2 && parts[2].ToLowerInvariant() == "restore"); break;
                case "cancel": TextureCancelBake(); break;
                default:
                    Debug.LogWarning("[GWTS] world_texture: unknown sub-command '" + sub + "' (status|masks|layers|setlayers [probe|all]|all|build|validate|apply [res]|alphaprobe [label] [count]|monitor|ground|cancel)");
                    break;
            }
        }

        // Stops any running automatic/explicit texture bake (TextureGraphBake.CancelAll is internal to UC).
        private static void TextureCancelBake()
        {
            Type t = null;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = asm.GetType("UniverseCreator.Editor.Utilities.TextureGraphBake", false);
                if (t != null) { break; }
            }
            if (t == null) { Debug.LogWarning("[GWTS] texture cancel: TextureGraphBake type not found."); return; }
            MethodInfo m = t.GetMethod("CancelAll", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (m == null) { Debug.LogWarning("[GWTS] texture cancel: CancelAll method not found."); return; }
            m.Invoke(null, null);
            Debug.Log("[GWTS] texture cancel: CancelAll invoked.");
        }

        private static string TexPath(UnityEngine.Object o)
        {
            if (o == null) { return "(none)"; }
            string p = AssetDatabase.GetAssetPath(o);
            return string.IsNullOrEmpty(p) ? o.name : p;
        }

        private static Texture2D LoadMaskAsset(string name)
        {
            Texture2D t = AssetDatabase.LoadAssetAtPath<Texture2D>(MasksFolder + "/" + name + ".asset");
            if (t == null) { Debug.LogWarning("[GWTS] mask asset missing: " + MasksFolder + "/" + name + ".asset (run world_texture masks)"); }
            return t;
        }

        private static void TextureStatusReport()
        {
            var sb = new StringBuilder("[GWTS] texture status:\n");
            for (int i = 0; i < TerrainLayerNames.Length; i++)
            {
                TerrainLayer l = AssetDatabase.LoadAssetAtPath<TerrainLayer>(TerrainLayersRoot + "/" + TerrainLayerNames[i] + ".terrainlayer");
                if (l == null) { sb.AppendLine("  [" + i + "] " + TerrainLayerNames[i] + ": MISSING"); continue; }
                sb.AppendLine("  [" + i + "] " + TerrainLayerNames[i] + " diffuse=" + TexPath(l.diffuseTexture) + " normal=" + TexPath(l.normalMapTexture) + " mask=" + TexPath(l.maskMapTexture) + " tile=" + l.tileSize.x + " smooth=" + l.smoothness);
            }
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator != null)
            {
                TerrainLayer[] pal = creator.terrainLayers;
                sb.AppendLine("  creator.terrainLayers=" + (pal != null ? pal.Length : 0) + " [" + (pal != null ? string.Join(", ", LayerNamesOf(pal)) : "") + "]");
                UCWorldGraphBindings b = root.GetComponent<UCWorldGraphBindings>();
                if (b != null) { sb.AppendLine("  textureStatus=" + b.TextureStatus + " texRev=" + b.TextureRevision + " textureGraph=" + (b.TextureGraph != null ? b.TextureGraph.name : "null")); }
            }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  masks
        // ------------------------------------------------------------------

        private static void TextureBuildMasks()
        {
            EnsureAssetFolder(MasksFolder);
            int res = 1024;
            string[][] specs =
            {
                new[] { "UC_Mask_Rock051", "Rock051", "Rock051_2K-PNG_Metalness.png", "Rock051_2K-PNG_AmbientOcclusion.png", "Rock051_2K-PNG_Displacement.png", "Rock051_2K-PNG_Roughness.png" },
                new[] { "UC_Mask_Rock063", "Rock063", null, "Rock063_2K-PNG_AmbientOcclusion.png", "Rock063_2K-PNG_Displacement.png", "Rock063_2K-PNG_Roughness.png" },
                new[] { "UC_Mask_Ground094B", "Ground094B", null, "Ground094B_1K-PNG_AmbientOcclusion.png", "Ground094B_1K-PNG_Displacement.png", "Ground094B_1K-PNG_Roughness.png" },
                new[] { "UC_Mask_DampBeachSand", "DampBeachSand", null, null, "damp_beach_sand_1K_Displacement.png", null },
                new[] { "UC_Mask_Snow015", "Snow015", null, "Snow015_2K-PNG_AmbientOcclusion.png", "Snow015_2K-PNG_Displacement.png", "Snow015_2K-PNG_Roughness.png" },
                new[] { "UC_Mask_Grass001", "Grass001", null, "Grass001_2K-PNG_AmbientOcclusion.png", "Grass001_2K-PNG_Displacement.png", "Grass001_2K-PNG_Roughness.png" },
                new[] { "UC_Mask_Ground108", "Ground108", null, "Ground108_2K-PNG_AmbientOcclusion.png", "Ground108_2K-PNG_Displacement.png", "Ground108_2K-PNG_Roughness.png" }
            };
            var sb = new StringBuilder("[GWTS] texture masks (res " + res + ", linear RGBA32: R metallic, G AO, B height, A smoothness):\n");
            foreach (string[] spec in specs)
            {
                if (!BuildMaskAsset(spec[0], spec[1], spec[2], spec[3], spec[4], spec[5], res, sb)) { sb.AppendLine("  " + spec[0] + ": FAILED"); }
            }
            AssetDatabase.SaveAssets();
            Debug.Log(sb.ToString());
        }

        private static bool DecodeImage(string assetPath, out int w, out int h, out Color32[] px)
        {
            w = 0; h = 0; px = null;
            string full = Path.Combine(Directory.GetCurrentDirectory(), assetPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) { Debug.LogError("[GWTS] texture: source image missing: " + assetPath); return false; }
            Texture2D tmp = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                if (!tmp.LoadImage(File.ReadAllBytes(full), false)) { Debug.LogError("[GWTS] texture: could not decode " + assetPath); return false; }
                w = tmp.width; h = tmp.height; px = tmp.GetPixels32();
                return px != null && w > 0 && h > 0;
            }
            catch (Exception e) { Debug.LogError("[GWTS] texture: decode failed for " + assetPath + ": " + e.Message); return false; }
            finally { UnityEngine.Object.DestroyImmediate(tmp); }
        }

        private static float SampleRed(Color32[] px, int w, int h, float u, float v)
        {
            float fx = u * w - 0.5f, fy = v * h - 0.5f;
            int x0 = Mathf.FloorToInt(fx), y0 = Mathf.FloorToInt(fy);
            float tx = fx - x0, ty = fy - y0;
            int x1 = x0 + 1, y1 = y0 + 1;
            x0 = ((x0 % w) + w) % w; x1 = ((x1 % w) + w) % w;
            y0 = ((y0 % h) + h) % h; y1 = ((y1 % h) + h) % h;
            float a = px[y0 * w + x0].r / 255f, b = px[y0 * w + x1].r / 255f;
            float c = px[y1 * w + x0].r / 255f, d = px[y1 * w + x1].r / 255f;
            return Mathf.Lerp(Mathf.Lerp(a, b, tx), Mathf.Lerp(c, d, tx), ty);
        }

        private static byte ToByte(float v) { return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255); }

        private static bool BuildMaskAsset(string name, string set, string metalFile, string aoFile, string heightFile, string roughFile, int res, StringBuilder sb)
        {
            int mw = 0, mh = 0, aw = 0, ah = 0, hw = 0, hh = 0, rw = 0, rh = 0;
            Color32[] mpx = null, apx = null, hpx = null, rpx = null;
            if (metalFile != null && !DecodeImage(SurfacesRoot + "/" + set + "/" + metalFile, out mw, out mh, out mpx)) { return false; }
            if (aoFile != null && !DecodeImage(SurfacesRoot + "/" + set + "/" + aoFile, out aw, out ah, out apx)) { return false; }
            if (heightFile != null && !DecodeImage(SurfacesRoot + "/" + set + "/" + heightFile, out hw, out hh, out hpx)) { return false; }
            if (roughFile != null && !DecodeImage(SurfacesRoot + "/" + set + "/" + roughFile, out rw, out rh, out rpx)) { return false; }
            Color32[] outPx = new Color32[res * res];
            for (int y = 0; y < res; y++)
            {
                float v = (y + 0.5f) / res;
                for (int x = 0; x < res; x++)
                {
                    float u = (x + 0.5f) / res;
                    byte metal = mpx != null ? ToByte(SampleRed(mpx, mw, mh, u, v)) : (byte)0;
                    byte ao = apx != null ? ToByte(SampleRed(apx, aw, ah, u, v)) : (byte)255;
                    byte height = hpx != null ? ToByte(SampleRed(hpx, hw, hh, u, v)) : (byte)128;
                    float rough = rpx != null ? SampleRed(rpx, rw, rh, u, v) : 0.5f;
                    byte smooth = ToByte(1f - rough);
                    outPx[y * res + x] = new Color32(metal, ao, height, smooth);
                }
            }
            string path = MasksFolder + "/" + name + ".asset";
            Texture2D existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null && (existing.width != res || existing.height != res)) { AssetDatabase.DeleteAsset(path); existing = null; }
            bool created = existing == null;
            Texture2D tex = created ? new Texture2D(res, res, TextureFormat.RGBA32, true, true) : existing;
            tex.name = name;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            tex.SetPixels32(outPx);
            tex.Apply(true, false);
            if (created) { AssetDatabase.CreateAsset(tex, path); } else { EditorUtility.SetDirty(tex); }
            sb.AppendLine("  " + name + " <- " + set + " (metal=" + (metalFile ?? "default 0") + ", ao=" + (aoFile ?? "default 1") + ", height=" + (heightFile ?? "default 0.5") + ", rough=" + (roughFile ?? "default 0.5") + ") " + (created ? "created" : "updated"));
            return true;
        }

        // ------------------------------------------------------------------
        //  layers: author the 8 TerrainLayer assets + creator.terrainLayers
        // ------------------------------------------------------------------

        private static void TextureFixLayers()
        {
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] texture layers: no UniverseCreatorObject in the active scene."); return; }
            TerrainLayer[] palette = new TerrainLayer[8];
            var sb = new StringBuilder("[GWTS] texture layers (D38 channel order: 0 Rock, 1 Cliff Rock, 2 Mud/Silt [wet shore/bed], 3 Sand, 4 Snow, 5 Reserved Road, 6 Grass, 7 Forest Floor):\n");
            // D38: slot 4 goes back to the guide's Snow. The D29 asset 'Shore Bed.terrainlayer' (sand textures) is renamed.
            string shorePath = TerrainLayersRoot + "/Shore Bed.terrainlayer";
            string snowPath = TerrainLayersRoot + "/Snow.terrainlayer";
            if (AssetDatabase.LoadAssetAtPath<TerrainLayer>(snowPath) == null && AssetDatabase.LoadAssetAtPath<TerrainLayer>(shorePath) != null)
            {
                string err = AssetDatabase.RenameAsset(shorePath, "Snow");
                sb.AppendLine("  slot 4 asset renamed Shore Bed.terrainlayer -> Snow.terrainlayer (" + (string.IsNullOrEmpty(err) ? "ok" : err) + ")");
            }
            for (int i = 0; i < 8; i++)
            {
                string path = TerrainLayersRoot + "/" + TerrainLayerNames[i] + ".terrainlayer";
                TerrainLayer layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(path);
                if (layer == null) { sb.AppendLine("  [" + i + "] " + TerrainLayerNames[i] + ": MISSING " + path); Debug.LogError("[GWTS] texture layers: missing " + path); continue; }
                Texture2D diff = LoadSurfaceTex(TerrainLayerSets[i], TerrainLayerColorFiles[i]);
                Texture2D nrm = LoadSurfaceTex(TerrainLayerSets[i], TerrainLayerNormalFiles[i]);
                Texture2D mask = LoadMaskAsset(TerrainLayerMaskNames[i]);
                sb.AppendLine("  [" + i + "] '" + TerrainLayerNames[i] + "' before: diffuse=" + TexPath(layer.diffuseTexture) + " normal=" + TexPath(layer.normalMapTexture) + " mask=" + TexPath(layer.maskMapTexture));
                if (diff != null) { layer.diffuseTexture = diff; }
                if (nrm != null) { layer.normalMapTexture = nrm; }
                if (mask != null) { layer.maskMapTexture = mask; }
                layer.normalScale = 0.8f;
                layer.metallic = 0f;
                if (TerrainLayerSmoothness[i] >= 0f) { layer.smoothness = TerrainLayerSmoothness[i]; }
                layer.tileSize = new Vector2(TerrainLayerTiles[i], TerrainLayerTiles[i]);
                EditorUtility.SetDirty(layer);
                palette[i] = layer;
                sb.AppendLine("           after : diffuse=" + TexPath(layer.diffuseTexture) + " normal=" + TexPath(layer.normalMapTexture) + " mask=" + TexPath(layer.maskMapTexture) + " tile=" + N(layer.tileSize.x) + " smooth=" + N(layer.smoothness));
            }
            creator.terrainLayers = palette;
            EditorUtility.SetDirty(creator);
            AssetDatabase.SaveAssets();
            sb.AppendLine("  creator.terrainLayers assigned (" + palette.Length + " slots).");
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  setlayers [probe|all]
        // ------------------------------------------------------------------

        private static string[] LayerNamesOf(TerrainLayer[] ls)
        {
            string[] names = new string[ls.Length];
            for (int i = 0; i < ls.Length; i++) { names[i] = ls[i] != null ? ls[i].name : "null"; }
            return names;
        }

        private static string[] LayerNames(TerrainData d)
        {
            TerrainLayer[] ls = d.terrainLayers;
            if (ls == null) { return new string[0]; }
            string[] names = new string[ls.Length];
            for (int i = 0; i < ls.Length; i++) { names[i] = ls[i] != null ? ls[i].name : "null"; }
            return names;
        }

        private static bool AssignPaletteToTerrain(Terrain t, TerrainLayer[] palette, out string report, out bool restored)
        {
            restored = false;
            TerrainData d = t.terrainData;
            if (d == null) { report = "no terrainData"; return false; }
            TerrainLayer[] current = d.terrainLayers;
            bool same = current != null && current.Length == palette.Length;
            for (int i = 0; same && i < palette.Length; i++) { if (current[i] != palette[i]) { same = false; } }
            if (same) { report = "already has the 8-layer palette"; return false; }
            int aw = d.alphamapWidth, ah = d.alphamapHeight, layers = d.alphamapLayers;
            float[,,] snapshot = layers > 0 ? d.GetAlphamaps(0, 0, aw, ah) : null;
            double before = 0;
            if (snapshot != null)
            {
                int stride = Mathf.Max(1, Mathf.Max(aw, ah) / 64);
                int n = 0;
                for (int z = 0; z < ah; z += stride) for (int x = 0; x < aw; x += stride) { for (int l = 0; l < layers; l++) { before += snapshot[z, x, l]; } n++; }
                before /= Mathf.Max(1, n);
            }
            d.terrainLayers = (TerrainLayer[])palette.Clone();
            TerrainLayer[] after = d.terrainLayers;
            float[,,] a2 = d.alphamapLayers > 0 ? d.GetAlphamaps(0, 0, d.alphamapWidth, d.alphamapHeight) : null;
            double afterMean = 0;
            if (a2 != null)
            {
                int stride = Mathf.Max(1, Mathf.Max(d.alphamapWidth, d.alphamapHeight) / 64);
                int n = 0;
                for (int z = 0; z < d.alphamapHeight; z += stride) for (int x = 0; x < d.alphamapWidth; x += stride) { for (int l = 0; l < d.alphamapLayers; l++) { afterMean += a2[z, x, l]; } n++; }
                afterMean /= Mathf.Max(1, n);
            }
            bool lost = snapshot != null && (a2 == null || d.alphamapLayers != layers || Mathf.Abs((float)(afterMean - before)) > 0.02f);
            if (lost)
            {
                // Unity reallocated the alphamaps: put the snapshot back so the terrain is unchanged.
                d.terrainLayers = current;
                restored = true;
                report = "alphamaps reallocated (before layers=" + layers + " mean=" + N((float)before) + " after layers=" + d.alphamapLayers + " mean=" + N((float)afterMean) + "); snapshot restored";
                return false;
            }
            report = "assigned layers " + (after != null ? after.Length : 0) + " [" + string.Join(", ", LayerNames(d)) + "] meanBefore=" + N((float)before) + " meanAfter=" + N((float)afterMean);
            return true;
        }

        private static void TextureAssignPalette(string mode)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] setlayers: refused in Play mode."); return; }
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] setlayers: no UniverseCreatorObject in the active scene."); return; }
            TerrainLayer[] palette = creator.terrainLayers;
            if (palette == null || palette.Length != 8) { Debug.LogError("[GWTS] setlayers: creator.terrainLayers is not the 8-slot palette - run 'world_texture layers' first."); return; }
            for (int i = 0; i < palette.Length; i++) { if (palette[i] == null) { Debug.LogError("[GWTS] setlayers: palette slot " + i + " is null - run 'world_texture layers' first."); return; } }
            Terrain[] terrains = root.GetComponentsInChildren<Terrain>(true);
            var withData = new List<Terrain>();
            foreach (Terrain t in terrains) { if (t != null && t.terrainData != null) { withData.Add(t); } }
            var sb = new StringBuilder();
            sb.AppendLine("[GWTS] setlayers " + mode + ": terrains=" + withData.Count + " palette=[" + string.Join(", ", LayerNamesOf(palette)) + "]");
            if (mode == "probe")
            {
                Terrain target = withData.Count > 0 ? withData[withData.Count / 2] : null;
                if (target == null) { sb.AppendLine("  no terrain with data."); Debug.Log(sb.ToString()); return; }
                string report; bool restored;
                bool ok = AssignPaletteToTerrain(target, palette, out report, out restored);
                sb.AppendLine("  probe terrain '" + target.name + "': " + report);
                sb.AppendLine("  result: " + (ok ? "SAFE to run 'setlayers all'" : (restored ? "NOT SAFE - snapshot restored, scene unchanged" : "no change")));
                Debug.Log(sb.ToString());
                return;
            }
            if (mode != "all") { Debug.LogWarning("[GWTS] setlayers: unknown mode '" + mode + "' (probe|all)"); return; }
            int assigned = 0, already = 0, failed = 0;
            var failures = new List<string>();
            foreach (Terrain t in withData)
            {
                string report; bool restored;
                bool ok = AssignPaletteToTerrain(t, palette, out report, out restored);
                if (ok) { assigned++; }
                else if (report.StartsWith("already")) { already++; }
                else { failed++; if (failures.Count < 6) { failures.Add(t.name + ": " + report); } }
            }
            sb.AppendLine("  assigned=" + assigned + " already=" + already + " failed=" + failed);
            foreach (string f in failures) { sb.AppendLine("  FAIL " + f); }
            if (assigned > 0) { EditorSceneManager.MarkSceneDirty(root.scene); sb.AppendLine("  scene marked dirty (run 'world_save')."); }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  ground: how much accepted ground the world can offer the texture bake
        // ------------------------------------------------------------------

        private static object TexReflect(object target, string member, BindingFlags flags)
        {
            if (target == null) { return null; }
            Type t = target.GetType();
            while (t != null)
            {
                FieldInfo f = t.GetField(member, flags | BindingFlags.Instance);
                if (f != null) { return f.GetValue(target); }
                PropertyInfo p = t.GetProperty(member, flags | BindingFlags.Instance);
                if (p != null) { return p.GetValue(target, null); }
                MethodInfo m = t.GetMethod(member, flags | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null) { return m.Invoke(target, null); }
                t = t.BaseType;
            }
            return null;
        }

        private static int CountOf(object list)
        {
            System.Collections.ICollection c = list as System.Collections.ICollection;
            if (c != null) { return c.Count; }
            System.Collections.IEnumerable e = list as System.Collections.IEnumerable;
            if (e == null) { return -1; }
            int n = 0;
            foreach (object o in e) { n++; }
            return n;
        }

        private static void TextureGroundProbe(bool restore)
        {
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] texture ground: no UniverseCreatorObject in the active scene."); return; }
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic;
            ChunkManager cm = creator.Chunks;
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            StringBuilder sb = new StringBuilder();
            if (restore && cm != null && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                try
                {
                    int queued = cm.RestoreSurfaces();
                    sb.AppendLine("[GWTS] texture ground: RestoreSurfaces() queued=" + queued);
                }
                catch (Exception e) { sb.AppendLine("[GWTS] texture ground: RestoreSurfaces() threw: " + e); }
            }
            sb.AppendLine("[GWTS] texture ground: chunks=" + (cm != null) + " isGenerating=" + (cm != null && cm.IsGenerating) + " hasWork=" + (cm != null && cm.HasWork));
            if (cm != null)
            {
                sb.AppendLine("  busy: activeWorkers=" + TexReflect(cm, "activeWorkers", Any) + " setupDepth=" + TexReflect(cm, "setupDepth", Any) + " settlePhase=" + TexReflect(cm, "settlePhase", Any) + " rebuilding=" + TexReflect(cm, "IsRebuildingAll", Any)
                    + " pending=" + CountOf(TexReflect(cm, "pending", Any)) + " rescatterQueue=" + CountOf(TexReflect(cm, "rescatterQueue", Any)) + " appearancePending=" + TexReflect(cm, "appearanceWorkPending", Any) + " readinessPending=" + TexReflect(cm, "readinessRefreshPending", Any) + " archiveRestorePending=" + TexReflect(cm, "sceneArchiveRestorePending", Any));
                sb.AppendLine("  hasArchive=" + TexReflect(cm, "HasAcceptedTerrainArchive", Any) + " archiveRevision=" + TexReflect(cm, "acceptedTerrainArchive", Any) + " hasSavedCompanion=" + TexReflect(cm, "HasSavedCompanionGround", Any) + " savedCompanionMain=" + TexReflect(cm, "savedCompanionMain", Any));
                sb.AppendLine("  restoreCompanionBlockedLimit=" + TexReflect(cm, "restoreCompanionBlockedLimit", Any) + " payloadLimit=" + creator.ProductMemory.LimitBytes);
                System.Collections.IEnumerable pool = TexReflect(cm, "pool", Any) as System.Collections.IEnumerable;
                int total = 0, resident = 0, restoredAccepted = 0, withHeights = 0, withOwner = 0, terrainOk = 0;
                if (pool != null)
                {
                    foreach (object chunk in pool)
                    {
                        total++;
                        if (chunk == null) { continue; }
                        bool res = (bool)(TexReflect(chunk, "resident", Any) ?? false);
                        object data = TexReflect(chunk, "data", Any);
                        object restored = TexReflect(chunk, "restoredAcceptedData", Any);
                        object heights = TexReflect(chunk, "appliedHeights", Any);
                        object ownerKey = TexReflect(chunk, "publicationOwner", Any);
                        object terrain = TexReflect(chunk, "terrain", Any);
                        if (res) { resident++; }
                        if (data != null && ReferenceEquals(restored, data)) { restoredAccepted++; }
                        if (heights != null) { withHeights++; }
                        if (ownerKey != null) { withOwner++; }
                        if (terrain != null && data != null && ReferenceEquals(TexReflect(terrain, "terrainData", Any), data)) { terrainOk++; }
                    }
                }
                sb.AppendLine("  pool total=" + total + " resident=" + resident + " restoredAcceptedData==data=" + restoredAccepted + " appliedHeights=" + withHeights + " publicationOwner=" + withOwner + " terrainData==data=" + terrainOk);
            }
            if (bindings != null)
            {
                sb.AppendLine("  bindings: textureGraph=" + TexPath(bindings.TextureGraph) + " status=" + bindings.TextureStatus + " refreshPending=" + TexReflect(bindings, "TextureRefreshPending", Any));
            }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  alphaprobe [label] [count]
        // ------------------------------------------------------------------

        private static void AlphaProbe(string label, int count)
        {
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] alphaprobe: no UniverseCreatorObject in the active scene."); return; }
            Terrain[] terrains = root.GetComponentsInChildren<Terrain>(true);
            List<Terrain> withData = new List<Terrain>();
            foreach (Terrain t in terrains) { if (t != null && t.terrainData != null) { withData.Add(t); } }
            if (withData.Count == 0) { Debug.LogWarning("[GWTS] alphaprobe " + label + ": no terrain data"); return; }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[GWTS] alphaprobe " + label + ": terrains=" + withData.Count);
            int step = Mathf.Max(1, withData.Count / Mathf.Max(1, count));
            int done = 0;
            for (int i = 0; i < withData.Count && done < count; i += step, done++)
            {
                Terrain t = withData[i];
                TerrainData d = t.terrainData;
                int w = d.alphamapWidth, h = d.alphamapHeight, L = d.alphamapLayers;
                float[,,] a = d.GetAlphamaps(0, 0, w, h);
                double[] sum = new double[L];
                long zeroBase = 0;
                long total = (long)w * h;
                float minBase = 1f, maxBase = 0f;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        float b = 0f;
                        for (int k = 0; k < L; k++)
                        {
                            float v = a[y, x, k];
                            sum[k] += v;
                            if (k < 4) { b += v; }
                        }
                        if (b < 0.01f) { zeroBase++; }
                        if (b < minBase) { minBase = b; }
                        if (b > maxBase) { maxBase = b; }
                    }
                }
                StringBuilder ch = new StringBuilder();
                for (int k = 0; k < L; k++) { ch.Append(" c").Append(k).Append('=').Append((sum[k] / total).ToString("0.###", CultureInfo.InvariantCulture)); }
                TerrainLayer[] layers = d.terrainLayers;
                StringBuilder ln = new StringBuilder();
                if (layers != null) { for (int k = 0; k < layers.Length; k++) { ln.Append(k).Append(':').Append(layers[k] != null ? layers[k].name : "null").Append(' '); } }
                sb.AppendLine("  t[" + i + "] '" + t.name + "' res=" + w + " layers=" + L
                    + " baseCovMean=" + ((sum[0] + sum[1] + sum[2] + sum[3]) / total).ToString("0.###", CultureInfo.InvariantCulture)
                    + " zeroBase=" + ((double)zeroBase / total).ToString("0.###", CultureInfo.InvariantCulture)
                    + " minBase=" + minBase.ToString("0.###", CultureInfo.InvariantCulture)
                    + " maxBase=" + maxBase.ToString("0.###", CultureInfo.InvariantCulture)
                    + " mean:" + ch + " | layers: " + ln);
            }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  build: the V6.5 23-node texture graph
        // ------------------------------------------------------------------

        private static void TextureBuildGraph()
        {
            Graph g = BuildTextureGraphAsset();
            if (g == null) { Debug.LogError("[GWTS] texture build: graph was not created."); return; }
            Debug.Log("[GWTS] texture build: " + GraphsFolder + "/" + TextureGraphName + ".asset nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " domain=" + g.Domain + " material=" + TextureMaterialName + " output=" + GeneratedFolder);
        }

        private static Graph BuildTextureGraphAsset()
        {
            Graph g = CreateOrReplaceGraph(UCGraphDomain.TextureMaterialShader, GraphsFolder, TextureGraphName);
            if (g == null) { return null; }

            Texture2D rockColor = LoadSurfaceTex("Rock051", "Rock051_2K-PNG_Color.png");
            Texture2D rockNormal = LoadSurfaceTex("Rock051", "Rock051_2K-PNG_NormalGL.png");
            Texture2D cliffColor = LoadSurfaceTex("Rock063", "Rock063_2K-PNG_Color.png");
            Texture2D cliffNormal = LoadSurfaceTex("Rock063", "Rock063_2K-PNG_NormalGL.png");
            Texture2D mudColorTex = LoadSurfaceTex("Ground094B", "Ground094B_1K-PNG_Color.png");
            Texture2D mudNormal = LoadSurfaceTex("Ground094B", "Ground094B_1K-PNG_NormalGL.png");
            Texture2D sandColor = LoadSurfaceTex("DampBeachSand", "damp_beach_sand_1K_Color.jpg");
            Texture2D sandNormal = LoadSurfaceTex("DampBeachSand", "damp_beach_sand_1K_NormalGL.exr");
            Texture2D snowColor = LoadSurfaceTex("Snow015", "Snow015_2K-PNG_Color.png");
            Texture2D snowNormal = LoadSurfaceTex("Snow015", "Snow015_2K-PNG_NormalGL.png");
            Texture2D maskRock = LoadMaskAsset("UC_Mask_Rock051");
            Texture2D maskCliff = LoadMaskAsset("UC_Mask_Rock063");
            Texture2D maskMud = LoadMaskAsset("UC_Mask_Ground094B");
            Texture2D maskSand = LoadMaskAsset("UC_Mask_DampBeachSand");

            // X01-X04: albedo layers (channels 0-3: Rock, Cliff Rock, Mud/Silt, Sand)
            AlbedoLayerNode x01 = Add<AlbedoLayerNode>(g, new Vector2(0f, 0f));
            x01.layerName = "Rock"; x01.tileSizeMetres = new Vector2(6f, 6f); x01.metallic = 0f; x01.smoothness = 0.2f; x01.albedoTexture = rockColor;
            AlbedoLayerNode x02 = Add<AlbedoLayerNode>(g, new Vector2(0f, 220f));
            x02.layerName = "Cliff Rock"; x02.tileSizeMetres = new Vector2(9f, 9f); x02.metallic = 0f; x02.smoothness = 0.18f; x02.albedoTexture = cliffColor;
            AlbedoLayerNode x03 = Add<AlbedoLayerNode>(g, new Vector2(0f, 440f));
            x03.layerName = "Mud/Silt"; x03.tileSizeMetres = new Vector2(4f, 4f); x03.metallic = 0f; x03.smoothness = 0.25f; x03.albedoTexture = mudColorTex;
            AlbedoLayerNode x04 = Add<AlbedoLayerNode>(g, new Vector2(0f, 660f));
            x04.layerName = "Sand"; x04.tileSizeMetres = new Vector2(7f, 7f); x04.metallic = 0f; x04.smoothness = 0.15f; x04.albedoTexture = sandColor;

            // X05: mud and dirt (surface feature chain start)
            MudDirtNode x05 = Add<MudDirtNode>(g, new Vector2(0f, 1100f));
            x05.mudColor = new Color(0.24f, 0.19f, 0.14f, 1f); x05.scaleMetres = 3f; x05.threshold = 0.45f; x05.blend = 0.3f; x05.smoothness = 0.6f; x05.slopeLimitDegrees = 18f;

            // X06: water surface (water chain start)
            WaterSurfaceNode x06 = Add<WaterSurfaceNode>(g, new Vector2(300f, 1600f));
            x06.depthFadeMetres = 8f; x06.flowMetresPerSecond = new Vector2(0.08f, 0.04f);

            // X07-X10: normal map layers (pre-packed shared masks; roughnessIsSmoothness false)
            NormalMapLayerNode x07 = Add<NormalMapLayerNode>(g, new Vector2(320f, 0f));
            x07.strength = 0.8f; x07.roughnessIsSmoothness = false; x07.normalTexture = rockNormal; x07.maskTexture = maskRock;
            NormalMapLayerNode x08 = Add<NormalMapLayerNode>(g, new Vector2(320f, 220f));
            x08.strength = 0.8f; x08.roughnessIsSmoothness = false; x08.normalTexture = cliffNormal; x08.maskTexture = maskCliff;
            NormalMapLayerNode x09 = Add<NormalMapLayerNode>(g, new Vector2(320f, 440f));
            x09.strength = 0.8f; x09.roughnessIsSmoothness = false; x09.normalTexture = mudNormal; x09.maskTexture = maskMud;
            NormalMapLayerNode x10 = Add<NormalMapLayerNode>(g, new Vector2(320f, 660f));
            x10.strength = 0.8f; x10.roughnessIsSmoothness = false; x10.normalTexture = sandNormal; x10.maskTexture = maskSand;

            // X11: cliff surface
            CliffSurfaceNode x11 = Add<CliffSurfaceNode>(g, new Vector2(320f, 1100f));
            x11.angleStartDegrees = 35f; x11.angleEndDegrees = 60f; x11.triplanarScaleMetres = 6f; x11.rockSmoothness = 0.25f; x11.normalStrength = 1f; x11.rockTexture = rockColor; x11.rockNormal = rockNormal;

            // X12: water foam
            WaterFoamNode x12 = Add<WaterFoamNode>(g, new Vector2(620f, 1600f));
            x12.intensity = 0.6f; x12.edgeWidthMetres = 1.2f;

            // X13: texture splat (membership inputs stay empty - accepted control maps carry coverage)
            TextureSplatNode x13 = Add<TextureSplatNode>(g, new Vector2(660f, 300f));
            x13.heightBlend = true; x13.heightTransition = 0.2f;

            // X14-X21: surface feature chain
            MacroVariationNode x14 = Add<MacroVariationNode>(g, new Vector2(660f, 1100f));
            x14.scaleMetres = 300f; x14.amount = 0.12f;

            CausticsNode x15 = Add<CausticsNode>(g, new Vector2(960f, 1600f));
            x15.intensity = 0.35f; x15.depthFadeMetres = 8f;

            SnowCoverNode x16 = Add<SnowCoverNode>(g, new Vector2(980f, 1100f));
            x16.snowTexture = snowColor; x16.snowNormal = snowNormal; x16.snowLineAltitude = WorldMaxHeightMetres * 0.72f; x16.falloffMetres = 180f;
            x16.coverage = 1f; x16.slopeLimitDegrees = 52f; x16.normalStrength = 0.6f; x16.smoothness = 0.55f; x16.triplanarScaleMetres = 6f;

            WetnessNode x17 = Add<WetnessNode>(g, new Vector2(1300f, 1100f));
            x17.wetnessAmount = 0.15f;

            DistanceFadeNode x18 = Add<DistanceFadeNode>(g, new Vector2(1620f, 1100f));
            x18.fadeStartMetres = 180f; x18.fadeEndMetres = 600f;

            ColorGradeNode x19 = Add<ColorGradeNode>(g, new Vector2(1940f, 1100f));
            x19.brightness = 1f; x19.contrast = 1f; x19.saturation = 0.95f;

            ColorGradientNode x20 = Add<ColorGradientNode>(g, new Vector2(2260f, 1100f));
            x20.mode = GradientDriver.Altitude; x20.blendMode = GradientBlend.Multiply; x20.rangeMin = 0f; x20.rangeMax = WorldMaxHeightMetres; x20.strength = 0.18f;

            DetailTextureNode x21 = Add<DetailTextureNode>(g, new Vector2(2580f, 1100f));
            x21.detailScaleMetres = 2f; x21.strength = 0.3f; x21.blendMode = DetailBlendMode.Overlay; x21.fadeStartMetres = 40f; x21.fadeEndMetres = 160f;

            // X22: terrain blend final (4 authored layers; native 4-7 preserved and drawn by URP AddPass)
            TerrainBlendFinalNode x22 = Add<TerrainBlendFinalNode>(g, new Vector2(2980f, 900f));
            x22.maxLayers = 4; x22.qualityLevel = TerrainQualityLevel.High;

            // X23: shader output
            ShaderOutputNode x23 = Add<ShaderOutputNode>(g, new Vector2(3320f, 900f));
            x23.target = ShaderTarget.UniverseCreatorTerrainLit; x23.stage = ShaderExpressionStage.SurfaceFragment;
            x23.materialName = TextureMaterialName; x23.writeTerrainLayers = true; x23.outputFolder = GeneratedFolder;

            // 22 wires (guide pp. 41-42)
            Connect(g, x01, 0, x07, 0);
            Connect(g, x07, 0, x13, 0);
            Connect(g, x02, 0, x08, 0);
            Connect(g, x08, 0, x13, 1);
            Connect(g, x03, 0, x09, 0);
            Connect(g, x09, 0, x13, 2);
            Connect(g, x04, 0, x10, 0);
            Connect(g, x10, 0, x13, 3);
            Connect(g, x05, 0, x11, 0);
            Connect(g, x11, 0, x14, 0);
            Connect(g, x14, 0, x16, 0);
            Connect(g, x16, 0, x17, 0);
            Connect(g, x17, 0, x18, 0);
            Connect(g, x18, 0, x19, 0);
            Connect(g, x19, 0, x20, 0);
            Connect(g, x20, 0, x21, 0);
            Connect(g, x21, 0, x22, 0);
            Connect(g, x13, 0, x22, 1);
            Connect(g, x06, 0, x12, 0);
            Connect(g, x12, 0, x15, 0);
            Connect(g, x15, 0, x22, 2);
            Connect(g, x22, 0, x23, 0);

            SaveGraph(g);
            return g;
        }

        // ------------------------------------------------------------------
        //  validate
        // ------------------------------------------------------------------

        private static void TextureValidate()
        {
            string path = GraphsFolder + "/" + TextureGraphName + ".asset";
            Graph g = AssetDatabase.LoadAssetAtPath<Graph>(path);
            if (g == null) { Debug.LogError("[GWTS] texture validate: graph asset missing: " + path); return; }
            GraphValidationReport report = GraphValidationReport.Analyze(g, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[GWTS] texture validate: valid=" + report.IsValid + " nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " domain=" + g.Domain + " supportedMetadata=" + g.HasSupportedDomainMetadata + " diagnostics=" + report.Diagnostics.Count);
            if (g.DomainDiagnostic.Length > 0) { sb.AppendLine("  domainDiagnostic=" + g.DomainDiagnostic); }
            foreach (GraphDiagnostic d in report.Diagnostics)
            {
                sb.AppendLine("  " + d.Severity + " " + d.Code + " node=" + (d.Node != null ? d.Node.NodeName : "(none)") + " slot=" + d.NodeSlot + " port=" + d.PortIndex + ": " + d.Message);
            }
            Debug.Log(sb.ToString());
        }

        // ------------------------------------------------------------------
        //  apply [129|257|513] - explicit Texture Graph window run on accepted ground
        // ------------------------------------------------------------------

        private static void TextureApply(string[] parts)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] texture apply: refused, Editor is in Play mode."); return; }
            int res = parts.Length > 2 ? Mathf.RoundToInt(F(parts, 2, 257f)) : 257;
            if (res != 129 && res != 257 && res != 513) { Debug.LogWarning("[GWTS] texture apply: resolution " + res + " not in {129,257,513}; using 257."); res = 257; }
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator == null) { Debug.LogError("[GWTS] texture apply: no UniverseCreatorObject in the active scene."); return; }
            string path = GraphsFolder + "/" + TextureGraphName + ".asset";
            Graph graph = AssetDatabase.LoadAssetAtPath<Graph>(path);
            if (graph == null) { Debug.LogError("[GWTS] texture apply: graph asset missing: " + path + " (run world_texture build)"); return; }
            GraphValidationReport report = GraphValidationReport.Analyze(graph, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu);
            if (!report.IsValid)
            {
                StringBuilder bad = new StringBuilder("[GWTS] texture apply: graph invalid:\n");
                foreach (GraphDiagnostic d in report.Diagnostics) { bad.AppendLine("  " + d.Severity + " " + d.Code + " node=" + (d.Node != null ? d.Node.NodeName : "(none)") + ": " + d.Message); }
                Debug.LogError(bad.ToString());
                return;
            }
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            if (bindings == null) { Debug.LogError("[GWTS] texture apply: root has no UCWorldGraphBindings."); return; }

            AlphaProbe("pre-apply", 3);

            // Bind + persist before the explicit run starts, so the automatic refresh never races it.
            if (bindings.TextureGraph != graph) { bindings.TextureGraph = graph; EditorUtility.SetDirty(bindings); }
            Scene scene = SceneManager.GetActiveScene();
            if (scene.isDirty)
            {
                bool saved = EditorSceneManager.SaveScene(scene);
                Debug.Log("[GWTS] texture apply: scene saved with bound texture graph = " + saved);
            }

            TextureGraphWindow window = EditorWindow.GetWindow<TextureGraphWindow>("Universe Creator - Texture Graph");
            SetPrivateField(window, "bakeResolution", res);
            window.SetGraph(graph);
            window.SetWorld(creator);
            window.Show();
            MethodInfo apply = typeof(TextureGraphWindow).GetMethod("ApplyToTerrain", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (apply == null) { Debug.LogError("[GWTS] texture apply: TextureGraphWindow.ApplyToTerrain not found."); return; }
            try { apply.Invoke(window, null); }
            catch (TargetInvocationException tie) { Debug.LogError("[GWTS] texture apply threw: " + (tie.InnerException != null ? tie.InnerException.ToString() : tie.ToString())); return; }

            texMonActive = true; texMonRoot = root; texMonBindings = bindings; texMonStart = DateTime.Now; texMonLastLog = DateTime.MinValue; texMonLastFile = DateTime.MinValue; texMonLastStatus = string.Empty;
            EditorApplication.update -= TextureMonitorTick;
            EditorApplication.update += TextureMonitorTick;
            Debug.Log("[GWTS] texture apply: requested res=" + res + " status=" + bindings.TextureStatus);
        }

        private static void TextureMonitorTick()
        {
            if (!texMonActive) { EditorApplication.update -= TextureMonitorTick; return; }
            DateTime now = DateTime.Now;
            if ((now - texMonLastLog).TotalSeconds < 2.0) { return; }
            texMonLastLog = now;
            string status = texMonBindings != null ? texMonBindings.TextureStatus : "(no binding)";
            long rev = texMonBindings != null ? texMonBindings.TextureRevision : 0;
            int ws = 0;
            try { ws = (int)(System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024)); } catch (Exception) { }
            double elapsed = (now - texMonStart).TotalSeconds;
            bool changed = status != texMonLastStatus;
            if (changed || (now - texMonLastFile).TotalSeconds >= 5.0)
            {
                texMonLastStatus = status;
                texMonLastFile = now;
                string line = "[GWTS] texture monitor t=" + elapsed.ToString("0", CultureInfo.InvariantCulture) + "s rev=" + rev + " ws=" + ws + "MB status=" + status;
                try { File.AppendAllText("Temp/gwts_texture_monitor.txt", now.ToString("HH:mm:ss") + " " + line + "\n"); } catch (Exception) { }
                WriteStatus(line);
                if (changed) { Debug.Log(line); }
            }
            bool done = status.StartsWith("Applied", StringComparison.Ordinal)
                || status.StartsWith("Texture Graph is current", StringComparison.Ordinal)
                || status.StartsWith("Texture bake cancelled", StringComparison.Ordinal)
                || status.StartsWith("Pending:", StringComparison.Ordinal)
                || status.StartsWith("Universe Creator:", StringComparison.Ordinal)
                || status.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0;
            if (done)
            {
                string line = "[GWTS] texture monitor finished t=" + elapsed.ToString("0", CultureInfo.InvariantCulture) + "s rev=" + rev + " ws=" + ws + "MB status=" + status;
                try { File.AppendAllText("Temp/gwts_texture_monitor.txt", now.ToString("HH:mm:ss") + " " + line + "\n"); } catch (Exception) { }
                WriteStatus(line);
                Debug.Log(line);
                texMonActive = false;
                EditorApplication.update -= TextureMonitorTick;
            }
        }
    }
}
