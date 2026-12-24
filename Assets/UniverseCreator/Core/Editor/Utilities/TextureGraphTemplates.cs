// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 2: PCG Extended Capability Port
//
//  File:    TextureGraphTemplates.cs
//  Purpose: Starter presets for the Texture Graph window.
//
//  WHY THIS IS NOT AN ADDITION TO GraphTemplates
//  ---------------------------------------------
//  GraphTemplates.Template is read by the Project Settings "Default Template"
//  dropdown that drives GameObject > Create New World. A texture-surface preset
//  in that list would offer the user a world whose graph contains no height
//  output - a world that generates nothing. The two template sets answer two
//  different questions, so they are two types.
//
//  Both write through GraphAssetUtility.SaveAsset, so a texture graph and a
//  height graph are the same asset type on disk, land in the same folder, and are
//  both double-clickable. Only the nodes inside differ.
//
//  A NOTE ON WHY THE PRESETS ARE WIRED AND NOT JUST PLACED
//  ------------------------------------------------------
//  An unwired preset teaches nothing. The value of Full PBR Surface is that a
//  user can open it, see six feature nodes already feeding one chain in the order
//  that matters, and learn the topology by deleting from it rather than by
//  guessing at it from an empty canvas.
// -----------------------------------------------------------------------------

using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Combiners;
using UniverseCreator.Nodes.Modifiers;
using UniverseCreator.Nodes.Texturing;

namespace UniverseCreator.Editor.Utilities
{
    /// <summary>
    /// Factory for the texture graph presets offered in the Texture Graph window's
    /// no-graph panel and under Assets > Create > Universe Creator.
    /// </summary>
    public static class TextureGraphTemplates
    {
        public enum Template
        {
            /// <summary>Shader Output alone. Wire anything into it and a material appears.</summary>
            Empty = 0,

            /// <summary>Four albedo layers, splatted, budgeted, written. The minimum useful graph.</summary>
            BasicSurface = 1,

            /// <summary>Basic Surface plus the six feature nodes most terrains want.</summary>
            FullPbrSurface = 2,

            /// <summary>Grass, forest floor, rock and sand from accepted terrain, biome and ocean coverage.</summary>
            AcceptedCoastalSurface = 3
        }

        /// <summary>Display names, index-aligned with Template.</summary>
        public static readonly string[] DisplayNames =
        { "Empty Texture Graph", "Basic Surface", "Full PBR Surface", "Accepted Coastal Surface" };

        /// <summary>Suggested asset file names, index-aligned with Template.</summary>
        public static readonly string[] FileNames =
        { "New Texture Graph", "Basic Surface", "Full PBR Surface", "Accepted Coastal Surface" };

        /// <summary>Builds the requested preset as an unsaved in-memory asset.</summary>
        public static Graph Create(Template template)
        {
            switch (template)
            {
                case Template.BasicSurface:   return CreateBasicSurface();
                case Template.FullPbrSurface: return CreateFullPbrSurface();
                case Template.AcceptedCoastalSurface: return CreateAcceptedCoastalSurface();
                default:                      return CreateEmpty();
            }
        }

        /// <summary>Builds a preset and writes it to disk under the graphs folder.</summary>
        public static Graph CreateAsset(Template template, string fileName = null)
        {
            Graph graph = Create(template);
            if (graph == null) return null;

            if (string.IsNullOrEmpty(fileName))
            {
                int index = (int)template;
                fileName = (index >= 0 && index < FileNames.Length)
                    ? FileNames[index]
                    : "New Texture Graph";
            }

            return GraphAssetUtility.SaveAsset(graph, GraphAssetUtility.DefaultFolder, fileName);
        }

        // =====================================================================
        //  PRESETS
        // =====================================================================

        /// <summary>
        /// A single Shader Output node.
        ///
        /// The same reasoning as the height graph's empty preset: the terminal node
        /// is the one node a graph cannot work without and the one whose identity a
        /// user cannot infer, so it is pre-placed and left unconnected.
        /// </summary>
        public static Graph CreateEmpty()
        {
            Graph graph = ScriptableObject.CreateInstance<Graph>();
            graph.name = "New Texture Graph";
            graph.SetDomain(UCGraphDomain.TextureMaterialShader); // UC-T05-01: creation, including an unfinished preset, owns its domain.

            ShaderOutputNode output = new ShaderOutputNode();
            output.editorPosition = new Vector2(560f, 220f);
            graph.nodes.Add(output);

            return graph;
        }

        /// <summary>
        /// Four terrain layers, each an Albedo Layer -> Normal Map Layer -> Texture
        /// Splat -> Terrain Blend Final -> Shader Output.
        ///
        /// The Normal Map Layer sits in the chain on purpose, with its slots EMPTY:
        /// it is where the user drops a normal map (and AO / height / roughness, which
        /// it packs into the mask URP wants) to turn a flat-lit layer into one with
        /// real relief under the physical sun/sky. No texture is referenced from code
        /// - the tool ships no assumption that any particular texture file exists, so
        /// a graph opens the same whether the sample content is present or stripped.
        /// Until a texture is dropped in, each layer paints as its flat tint (the
        /// applier's stand-in guarantees a colour, never Unity's checkerboard).
        ///
        /// The layer names and tiling are the defaults a temperate world wants, and
        /// they are in the order the control map indexes: R is what shows where the
        /// height graph painted nothing, so it is the ground cover, not the rock.
        ///
        /// Tiling deliberately differs per layer (8 / 6 / 4 / 12 m). Four layers on
        /// the same period line up into one visible lattice, and staggering the
        /// periods so they are not integer multiples of each other pushes the point
        /// where they realign out past anything the camera will frame.
        /// </summary>
        public static Graph CreateBasicSurface()
        {
            Graph graph = ScriptableObject.CreateInstance<Graph>();
            graph.name = "Basic Surface";
            graph.SetDomain(UCGraphDomain.TextureMaterialShader); // UC-T05-01: Full PBR also derives from this stamped preset.

            TextureSplatNode splat = new TextureSplatNode();
            splat.editorPosition = new Vector2(560f, 200f);

            TerrainBlendFinalNode blend = new TerrainBlendFinalNode();
            blend.editorPosition = new Vector2(800f, 200f);

            ShaderOutputNode output = new ShaderOutputNode();
            output.editorPosition = new Vector2(1040f, 200f);

            graph.nodes.Add(splat);
            graph.nodes.Add(blend);
            graph.nodes.Add(output);

            // channel = control-map index. 2026-12-05 owner request: grass leads, then
            // forest floor, then rock on the steeps, then beach sand - the order the
            // ground actually reads in on land. Each call adds an Albedo + (empty)
            // Normal Map Layer pair and wires it into its splat channel. Tints are the
            // flat colour each layer reads as before the user assigns a texture.
            AddLayer(graph, splat, 0, "Grass",        new Color(0.32f, 0.44f, 0.20f), 8f,  0.30f, 40f);
            AddLayer(graph, splat, 1, "Forest Floor", new Color(0.22f, 0.28f, 0.16f), 6f,  0.25f, 170f);
            AddLayer(graph, splat, 2, "Rock",         new Color(0.46f, 0.45f, 0.43f), 4f,  0.38f, 300f);
            AddLayer(graph, splat, 3, "Sand",         new Color(0.72f, 0.65f, 0.48f), 12f, 0.26f, 430f);

            // Splat feeds Terrain Blend Final's port 1; port 0 is the Surface chain,
            // which Basic Surface leaves empty on purpose - the layers alone are a
            // complete, correct material.
            graph.AddConnection(new Connection(splat.id, 0, blend.id, 1));
            graph.AddConnection(new Connection(blend.id, 0, output.id, 0));

            return graph;
        }

        /// <summary>
        /// Creates an unsaved coastal preset for a bound world with accepted ground, water and biome
        /// coverage. Surface Suitability reports missing accepted inputs when the graph runs.
        /// </summary>
        public static Graph CreateAcceptedCoastalSurface()
        {
            Graph graph = CreateEmpty();
            graph.name = "Accepted Coastal Surface";
            var output = (ShaderOutputNode)graph.nodes[0];
            output.editorPosition = new Vector2(1500f, 260f);
            var splat = new TextureSplatNode { editorPosition = new Vector2(980f, 260f) };
            var blend = new TerrainBlendFinalNode { editorPosition = new Vector2(1240f, 260f) };
            var input = new WorldGraphInputNode
            {
                selectedBiome = UniverseCreator.Nodes.Biome.BiomeType.TemperateForest,
                selectedWaterKind = WaterBodyKind.Ocean,
                editorPosition = new Vector2(80f, 1040f)
            };
            var forest = new SurfaceSuitabilityNode
            {
                requireBiome = true, slopeDegrees = new Vector2(0, 38),
                editorPosition = new Vector2(350f, 870f)
            };
            var rock = new SurfaceSuitabilityNode
            {
                slopeDegrees = new Vector2(38, 90),
                editorPosition = new Vector2(350f, 1100f)
            };
            var sand = new SurfaceSuitabilityNode
            {
                // UC-T39.6a: keep a full sand strip around the waterline before inland blending.
                habitat = SurfaceHabitat.Shore, shoreDistanceMetres = new Vector2(-2, 3.5f),
                shoreBandMetres = 1.5f, slopeDegrees = new Vector2(0, 20),
                editorPosition = new Vector2(350f, 1330f)
            };
            // UC-T39.6a: leave continuous grass coverage where the explicit local layers recede.
            var localCoverage = new CombineNode { op = MergeOp.Max, editorPosition = new Vector2(610f, 840f) };
            var grass = new InvertNode { editorPosition = new Vector2(845f, 810f) };
            graph.nodes.AddRange(new Generator[] { splat, blend, input, forest, rock, sand, localCoverage, grass });

            AddLayer(graph, splat, 0, "Grass", new Color(0.32f, 0.44f, 0.20f), 8f, 0.30f, 40f);
            AddLayer(graph, splat, 1, "Forest Floor", new Color(0.32f, 0.26f, 0.17f), 6f, 0.22f, 230f);
            AddLayer(graph, splat, 2, "Rock", new Color(0.46f, 0.45f, 0.43f), 4f, 0.38f, 420f);
            AddLayer(graph, splat, 3, "Sand", new Color(0.72f, 0.65f, 0.48f), 12f, 0.26f, 610f);
            graph.AddConnection(new Connection(input.id, 10, forest.id, 0));
            graph.AddConnection(new Connection(input.id, 17, sand.id, 4));
            graph.AddConnection(new Connection(localCoverage.id, 0, grass.id, 0));
            graph.AddConnection(new Connection(grass.id, 0, splat.id, 4));
            var localProfiles = new[] { forest, rock, sand };
            for (int i = 0; i < localProfiles.Length; i++)
            {
                graph.AddConnection(new Connection(localProfiles[i].id, 0, localCoverage.id, 0));
                graph.AddConnection(new Connection(localProfiles[i].id, 0, splat.id, 5 + i));
            }
            graph.AddConnection(new Connection(splat.id, 0, blend.id, 1));
            graph.AddConnection(new Connection(blend.id, 0, output.id, 0));
            return graph;
        }

        /// <summary>
        /// Basic Surface with the surface chain populated.
        ///
        /// THE GROUND LAYERS ARE THE SPLAT, NOT THIS CHAIN
        /// -----------------------------------------------
        /// Grass (R), forest floor (G), rock (B) and beach sand (A) come from the
        /// splat/blend spine this preset inherits. The chain below is a stack of
        /// surface FEATURES drawn over those layers; it is not a second set of ground
        /// layers, and its first node being Cliff Surface does not make rock the base
        /// ground. 2026-12-05 owner clarification: the old ordering read as "rock
        /// first", so this comment states the split explicitly.
        ///
        /// THE ORDER OF THE FEATURE CHAIN IS THE POINT
        /// -------------------------------------------
        ///   Cliff Surface    - first, because it decides how steep ground is dressed
        ///   Macro Variation  - large-scale colour drift over that
        ///   Snow Cover       - lies on top of whatever is underneath, including cliff
        ///   Wetness          - darkens and smooths what is exposed, snow included
        ///   Distance Fade    - a budget decision, so it sits after the look is fixed
        ///   Colour Grade     - last, so it grades the finished result
        ///
        /// Every node here copies-then-mutates, so the order is not cosmetic: a grade
        /// placed before snow would grade the ground and leave the snow ungraded.
        /// </summary>
        public static Graph CreateFullPbrSurface()
        {
            Graph graph = CreateBasicSurface();
            graph.name = "Full PBR Surface";

            // The splat/blend/output spine already exists; find the two nodes the
            // chain must attach to rather than rebuilding them.
            TerrainBlendFinalNode blend = FindFirst<TerrainBlendFinalNode>(graph);
            if (blend == null) return graph;

            // Push the spine right to make room for the chain above it.
            blend.editorPosition = new Vector2(1040f, 320f);
            ShaderOutputNode output = FindFirst<ShaderOutputNode>(graph);
            if (output != null) output.editorPosition = new Vector2(1280f, 320f);

            CliffSurfaceNode cliff = new CliffSurfaceNode();
            cliff.editorPosition = new Vector2(80f, -60f);

            MacroVariationNode macro = new MacroVariationNode();
            macro.editorPosition = new Vector2(240f, -60f);

            SnowCoverNode snow = new SnowCoverNode();
            snow.editorPosition = new Vector2(400f, -60f);

            WetnessNode wetness = new WetnessNode();
            wetness.editorPosition = new Vector2(560f, -60f);

            DistanceFadeNode fade = new DistanceFadeNode();
            fade.editorPosition = new Vector2(720f, -60f);

            ColorGradeNode grade = new ColorGradeNode();
            grade.editorPosition = new Vector2(880f, -60f);

            graph.nodes.Add(cliff);
            graph.nodes.Add(macro);
            graph.nodes.Add(snow);
            graph.nodes.Add(wetness);
            graph.nodes.Add(fade);
            graph.nodes.Add(grade);

            // Every one of these is Surface in port 0 -> Surface out port 0. Snow
            // Cover's port 1 outputs are left unwired; the traction mask is for
            // physics, not for the material.
            graph.AddConnection(new Connection(cliff.id,   0, macro.id,   0));
            graph.AddConnection(new Connection(macro.id,   0, snow.id,    0));
            graph.AddConnection(new Connection(snow.id,    0, wetness.id, 0));
            graph.AddConnection(new Connection(wetness.id, 0, fade.id,    0));
            graph.AddConnection(new Connection(fade.id,    0, grade.id,   0));
            graph.AddConnection(new Connection(grade.id,   0, blend.id,   0));

            return graph;
        }

        // =====================================================================
        //  HELPERS
        // =====================================================================

        // One terrain layer: an Albedo Layer feeding a Normal Map Layer, wired into
        // the given splat channel. Both texture slots are left EMPTY - the template
        // references no asset, so it never assumes a texture file ships with the tool.
        // The Normal Map Layer is present in the chain so the user has an obvious place
        // to drop a normal map (and AO / height / roughness, which it packs into the
        // mask) to add relief; until then the layer paints as its flat tint.
        private static void AddLayer(
            Graph graph, TextureSplatNode splat, int channel,
            string name, Color tint, float tileMetres, float smoothness, float y)
        {
            AlbedoLayerNode albedo = new AlbedoLayerNode();
            albedo.layerName = name;
            albedo.tint = tint;
            albedo.tileSizeMetres = new Vector2(tileMetres, tileMetres);
            albedo.smoothness = smoothness;
            albedo.editorPosition = new Vector2(80f, y);

            NormalMapLayerNode nrm = new NormalMapLayerNode();
            nrm.editorPosition = new Vector2(320f, y);

            graph.nodes.Add(albedo);
            graph.nodes.Add(nrm);
            graph.AddConnection(new Connection(albedo.id, 0, nrm.id, 0)); // Albedo -> Normal layer
            graph.AddConnection(new Connection(nrm.id, 0, splat.id, channel));
        }

        private static T FindFirst<T>(Graph graph) where T : Generator
        {
            for (int i = 0; i < graph.nodes.Count; i++)
            {
                T typed = graph.nodes[i] as T;
                if (typed != null) return typed;
            }
            return null;
        }
    }
}
