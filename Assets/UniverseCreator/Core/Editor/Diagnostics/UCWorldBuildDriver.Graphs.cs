// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Graphs.cs - lighting graph (8 nodes, 17 wires) and the
//  D38 main terrain graph: V6.5 chain (T01..T18) + WorldEdgeFalloff + snow splat
//  + D38 river families. 20 km reference; every length scales with km / 20.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;
using UniverseCreator;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Biome;
using UniverseCreator.Nodes.Combiners;
using UniverseCreator.Nodes.Creators;
using UniverseCreator.Nodes.Modifiers;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.Nodes.Selectors;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        // ------------------------------------------------------------------
        //  Lighting Graph (8 nodes, 17 wires)
        // ------------------------------------------------------------------

        private static void BuildLightingGraph(Graph g, float km)
        {
            float h = km * 500f;
            Rect west = new Rect(-h, -h, h, 2f * h);
            Rect east = new Rect(0f, -h, h, 2f * h);

            // D31: baseline climate is world-wide (no half-world region override); the two
            // Weather Regions only shape LIVE weather, blended over 3.5 km.
            // D38: moisture01 raised 0.4 -> 0.85 so the terrain moisture blend (T25 = baseline x T22)
            // spans 0.2..0.85 and every Whittaker biome (desert .. rainforest) can occur.
            var l01 = Add<ClimateBaselineNode>(g, new Vector2(40f, 120f));
            l01.temperatureC = 32f; l01.moisture01 = 0.85f; l01.windBearingDeg = 270f; l01.windSpeedMetresPerSecond = 3f;

            var l02 = Add<WeatherRegionNode>(g, new Vector2(40f, 320f));
            // D39: weather region blend scales with the world (3.5 km at the 20 km reference) so a
            // big world does not read as two hard halves; the baseline climate stays world-wide.
            float blendM = 3500f * Mathf.Clamp(km / 20f, 0.5f, 2f);
            l02.boundsMetres = west; l02.blendDistanceMetres = blendM; l02.priority = 1; l02.temperatureC = 30f;
            l02.humidity01 = 0.8f; l02.cloudCover01 = 0.7f; l02.precipitationMmPerHour = 4f; l02.windSpeedMetresPerSecond = 5f;
            l02.wetness01 = 0.45f; l02.visibilityMetres = 7000f;

            var l03 = Add<LightingBiasNode>(g, new Vector2(40f, 560f));
            l03.skyTint = 0.08f; l03.ambientScale = 0.05f; l03.turbidityBias = 0f; l03.cloudCoverBias = -0.08f; l03.exposureBiasEv = 0f;

            var l04 = Add<WeatherBiasNode>(g, new Vector2(40f, 760f));
            l04.precipitationBiasMmPerHour = 0f; l04.temperatureBiasC = 0f; l04.windBiasMetresPerSecond = 0f; l04.fogBias01 = 0f;
            l04.cloudBias01 = -0.05f; l04.snowDepthBiasMetres = 0f; l04.stormBias01 = 0f; l04.turbidityBias = 0f;

            var l06 = Add<WeatherRegionNode>(g, new Vector2(360f, 320f));
            l06.boundsMetres = east; l06.blendDistanceMetres = blendM; l06.priority = 1; l06.temperatureC = 32f;
            l06.humidity01 = 0.5f; l06.cloudCover01 = 0.3f; l06.precipitationMmPerHour = 0f; l06.windSpeedMetresPerSecond = 3f;
            l06.wetness01 = 0.1f; l06.visibilityMetres = 15000f;

            // D40 (guide V6.5 L05): a regional climate modifier across the western 65% of the
            // world - cooler and moister maritime air blowing in from the west (wind bearing 270).
            // The boundary is a 3.5 km * scale soft gradient (no straight half-world line) and both
            // sides stay in the Hot band so the biome belts change organically, not at a ruled edge.
            var l05 = Add<ClimateRegionNode>(g, new Vector2(360f, 120f));
            l05.boundsMetres = new Rect(-h, -h, 1.3f * h, 2f * h); l05.blendDistanceMetres = blendM; l05.priority = 1;
            l05.temperatureC = 28f; l05.moisture01 = 0.78f; l05.windBearingDeg = 270f; l05.windSpeedMetresPerSecond = 4f;

            var l07 = Add<LightingOutputNode>(g, new Vector2(720f, 560f));
            var l08 = Add<WeatherOutputNode>(g, new Vector2(720f, 760f));

            Connect(g, l01, 0, l05, 0);
            Connect(g, l05, 0, l08, 8);
            Connect(g, l02, 0, l06, 0);
            Connect(g, l06, 0, l08, 9);
            for (int i = 0; i < 5; i++) { Connect(g, l03, i, l07, i); }
            for (int i = 0; i < 8; i++) { Connect(g, l04, i, l08, i); }

            Debug.Log("[GWTS] world: lighting graph nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " west=" + west + " east=" + east + " climateRegion=west65 blend=" + l05.blendDistanceMetres + " weatherBlendM=" + l02.blendDistanceMetres);
        }

        // ------------------------------------------------------------------
        //  Main terrain graph - D38 (V6.5 chain + edge falloff + native snow + river families)
        // ------------------------------------------------------------------

        private static void BuildMainGraph(Graph g, float km)
        {
            g.Clear();
            float s = Mathf.Clamp(km / RefKm, 0.5f, 2f);   // length scale relative to the 20 km reference

            // --- V6.5 relief creators ---
            // D38: landRadius 0.68 -> 0.64 so a clear ocean ring surrounds the island; coastNoise 0.42.
            var t01 = Add<ContinentalShapeMaskNode>(g, new Vector2(40f, 120f));
            t01.seed = 64139; t01.size = 3600f * s; t01.landRadius = 0.80f; t01.falloff = 1.8f; t01.coastNoise = 0.20f; t01.seaLevel = SeaLevel; // D41: 0.58 coast noise cut fractal bays through the whole island (1332 river mouths); 0.20 + landRadius 0.80 gives one big coherent landmass (radius ~8 km) with real bays so 8-12 km rivers can run to the sea

            // D38 cliff fix: ridged sharpness 2 -> 1.45, amplitude 0.55 -> 0.48 (softer crests, no needle ridges).
            // D41: size 1100 -> 1400 m, amplitude 0.48 -> 0.38: broad mountain ranges with fewer closed hollows
            // between crests (every closed hollow deeper than 54 m became a solver lake and cut a river in two).
            var t02 = Add<RidgedMultifractalNode>(g, new Vector2(40f, 300f));
            t02.seed = 64229; t02.size = 1400f * s; t02.octaves = 6; t02.roughness = 0.45f; t02.amplitude = 0.38f;
            t02.sharpness = 1.15f; t02.weightFalloff = 0.80f;

            var t40 = Add<TectonicPlateSeedNode>(g, new Vector2(40f, 440f));
            t40.seed = 64117; t40.plateSize = 5200f * s; t40.oceanFraction = 0.25f; t40.plateRelief = 0.16f;
            t40.convergentUplift = 0.20f; t40.divergentRift = 0.07f; t40.marginWidth = 0.34f;
            t40.trenchDepth = 0.06f; t40.borderWarp = 0.85f; t40.interiorRelief = 0.10f;

            var t45 = Add<LevelsNode>(g, new Vector2(180f, 440f));
            t45.inputBlack = 0f; t45.inputWhite = 1f; t45.gamma = 1f; t45.outputBlack = 0f; t45.outputWhite = 0.53f;

            var t43 = Add<SimplexNoiseNode>(g, new Vector2(40f, 580f));
            t43.seed = 64343; t43.size = 3200f * s; t43.octaves = 4; t43.detail = 0.5f; t43.turbulence = 0f; t43.intensity = 1f; t43.offset = 0f;

            var t44 = Add<SimplexNoiseNode>(g, new Vector2(40f, 720f));
            t44.seed = 64344; t44.size = 850f * s; t44.octaves = 4; t44.detail = 0.55f; t44.turbulence = 0f; t44.intensity = 1f; t44.offset = 0f;

            var t03 = Add<ClimateBaselineInputNode>(g, new Vector2(40f, 980f));
            t03.yearFraction = 0.25f; t03.allowMissingBaseline = false;

            var t04 = Add<BlendNode>(g, new Vector2(320f, 180f));
            t04.mode = BlendMode.Add; t04.opacity = 0.45f;
            var t46 = Add<BlendNode>(g, new Vector2(380f, 420f));
            t46.mode = BlendMode.Add; t46.opacity = 0.26f; // D41: 0.30 -> 0.26 (large 3.2 km undulation, less mid-band pitting)
            var t47 = Add<BlendNode>(g, new Vector2(440f, 560f));
            t47.mode = BlendMode.Add; t47.opacity = 0.06f; // D41: 0.12 -> 0.06 (850 m detail only roughens valleys into pits)

            // D43 (owner request): Voronoi mountain massifs. The cellular d2-d1 field peaks at
            // each cell centre and falls to 0 on the cell borders, so with a 4.2 km cell it lays
            // ~25 separate massifs over the 20 km island. ClampNode is the counter node: it caps
            // the field at 0.62 BEFORE blending so the mountains can never overshoot the height
            // range or push the erosion/river solves out of range; the Blend Add at 0.22 adds at
            // most ~0.14 normalized (~250 m at 1800 m), and t41 Multiply by the t01 land mask
            // afterwards keeps every ocean cell untouched.
            var t48 = Add<VoronoiNode>(g, new Vector2(40f, 860f));
            t48.seed = 64481; t48.cellSize = 4200f * s; t48.uniformity = 0.25f; t48.blend = VoronoiBlend.Cellular;
            t48.octaves = 3; t48.detail = 0.5f; t48.intensity = 1f; t48.offset = 0f;
            var t49 = Add<ClampNode>(g, new Vector2(200f, 860f));
            t49.min = 0f; t49.max = 0.62f;
            var t50 = Add<BlendNode>(g, new Vector2(360f, 860f));
            t50.mode = BlendMode.Add; t50.opacity = 0.22f;
            var t41 = Add<BlendNode>(g, new Vector2(500f, 180f));
            t41.mode = BlendMode.Multiply; t41.opacity = 1f;

            var t42 = Add<GlacialCarveNode>(g, new Vector2(600f, 180f));
            t42.snowline = 0.68f; t42.snowlineFalloff = 0.1f; t42.carveDepth = 0.025f; t42.valleyWidth = 10; t42.iterations = 3;

            var t05 = Add<DropletErosionNode>(g, new Vector2(740f, 180f));
            t05.seed = 64331; t05.raindrops = 96000; t05.erosionRadius = 2; t05.maxLifetime = 160; t05.capacity = 6f; t05.erodeRate = 0.35f; t05.depositRate = 0.35f; // D41: 48000/96 -> 96000/160 and more capacity: long runs cut continuous ridge-to-coast valleys and fill the shallow pits between them

            // D38 cliff fix: thermal relaxation stronger (12 iterations, talus 34 deg, amount 0.38).
            // D41: 16 -> 26 iterations, amount 0.50: slumping fills closed hollows (each > 54 m hollow was a solver lake).
            var t06 = Add<ThermalErosionNode>(g, new Vector2(860f, 180f));
            t06.iterations = 36; t06.talusAngle = 30f; t06.amount = 0.55f;

            var t07 = Add<SlopeSelectorNode>(g, new Vector2(1040f, 60f));
            t07.minAngle = 0f; t07.maxAngle = 14f; t07.falloff = 3f;

            var t08 = Add<CoastalErosionNode>(g, new Vector2(1040f, 260f));
            t08.seaLevel = SeaLevel; t08.waveHeight = 0.002f; t08.strength = 0.22f;

            var t09 = Add<BlendNode>(g, new Vector2(1300f, 160f));
            t09.mode = BlendMode.CopyOther; t09.opacity = 1f;

            var t10 = Add<CoastalShelfShaperNode>(g, new Vector2(1540f, 160f));
            t10.seaLevel = SeaLevel; t10.shelfDepth = 0.03f; t10.shelfExtent = 0.45f; t10.slopeSharpness = 3f;
            t10.abyssalDepth = 0.06f; t10.reliefRetention = 0.35f;

            // D41 (owner equation): 5 x 5 km = 9 river families and 1 big river in 9, so one lake per
            // 40 km2 (10 on 20 km; 3 minimum on 5 km). D41 lakes were 32 on 20 km and covered 122k solve
            // cells (46.8 km2): every valley floor became water and no drainage tree could run more than
            // 1.7 km to the coast. Fewer, smaller lakes leave the valleys to the rivers.
            int targetLakes = Mathf.Max(3, Mathf.RoundToInt(km * km * 0.035f));
            var t11 = Add<HydrologyNode>(g, new Vector2(1540f, 420f));
            t11.targetLakeCount = targetLakes; t11.generateOcean = true; t11.drainageResolution = 1024; t11.seaLevel = SeaLevel; t11.minLakeDepth = 0.01f; // D45 (owner: "NO LAKE WAS PLACED"): 256 res smoothed the basins below the depth floor so LakeSurface selected 0; 1024 matches the river solve (t14). D45b: depth floor 0.05 (90 m) gave only 9 eligible basins on this terrain ("eligible 9, selected 9") for the 10-lake equation, so 0.04 (72 m) on t11/t12/t14 lets the top 10 qualify. D43: 0.02 -> 0.05 to match Lake Fill (t12.minDepth) and the river solve (t14.lakeBasinDepth). At 0.02 the 18 m floor merged every valley pool into bodies over the 900k m2 cap, so LakeSurface selected 0 basins and Hydrology placed 0 lakes ("asked 0, built 0, from 0 graph-selected basin(s)") while the river solve still saw 10 lakes at 0.05.
            // D41 (2026-12-22): real lakes are a required SIZE, not every valley hollow. The report
            // showed 64k solver lake cells (24.5 km2) cutting every river tree to 4.5 km. Minimum
            // 0.15 km2 and maximum 0.90 km2 per lake keeps the placed lakes real and lets rivers run.
            t11.minimumAreaSquareMetres = 150000f;
            t11.lakeDistribution = new UniverseCreator.TerrainSystem.LakeDistributionSettings();
            t11.lakeDistribution.maximumAreaSquareMetres = 2500000f;

            var t12 = Add<LakeFillNode>(g, new Vector2(1800f, 420f));
            t12.drainageResolution = 1024; t12.seaLevel = SeaLevel; t12.minDepth = 0.01f; t12.minAreaSquareMetres = 150000f; // D45b: 0.04 (72 m) matches t11/t14 so Lake Fill floods the same top 10 basins Hydrology places
            // D41 fix (2026-12-22): Lake Fill used to keep EVERY eligible pool (maximumCount -1) while Hydrology picks
            // the top targetLakes, so t12 flooded thousands of valley puddles that became lake water for the lake
            // basin, bank seat and water mask (and Lake Basin dug them deeper). Scale the count to this world so
            // Lake Fill keeps exactly the same top targetLakes basins Hydrology places.
            t12.lakeDistribution = new UniverseCreator.TerrainSystem.LakeDistributionSettings();
            t12.lakeDistribution.scaleToWorld = true;
            t12.lakeDistribution.referenceWorldAreaM2 = km * km * 1e6f;
            t12.lakeDistribution.referenceLakeCount = targetLakes;
            t12.lakeDistribution.maximumAreaSquareMetres = 2500000f;

            var t13 = Add<LakeBasinNode>(g, new Vector2(2060f, 420f));
            t13.seed = 64443; t13.maxDepth = 0.06f; t13.shoreRunMetres = 40f * s; t13.ruggedness = 0.0015f; // D41: 54 m deep basins with a 40 m shore run so each placed lake has a real deep core above the solver's 54 m basin test while staying a small footprint

            // D38: River Network node with river families (trunks / side rivers / streams), auto-scaled to the world.
            // D40: 7 river families per 25 km2 (3.5714 km2 each) = 112 families at 20 km (trunk + side
            // rivers + streams + delta distributaries). Initiation 0.0002 (the solver floor, 0.08 km2
            // at 20 km) so the raw network actually has heads to select families from; the old 0.0012
            // left 8 reaches for 6 trunks and 0 side rivers / 0 streams. Trenches: depthScale 1.35,
            // floodplain bench 0.30, and trenchBankMultiple 1.0 cuts the full bankfull width (a 100 m
            // trunk carves a ~100 m U-valley, not a 20 m slot) - the Image #16 fix.
            var t14 = Add<RiverNetworkNode>(g, new Vector2(2320f, 420f));
            t14.solveResolution = 1024; t14.seaLevel = SeaLevel; t14.channelInitiationFraction = 0.00005f; t14.generateLakeOutlets = true;
            t14.slopeExponent = 0f; t14.trunkAreaMultiple = 1.5f;
            t14.minReachCells = 3; t14.minOrderToCarve = 1; t14.autoTrunkWidth = true; t14.minTrenchDepthMetres = 2.5f;
            t14.depthScale = 1.15f; t14.trenchBankMultiple = 1.0f; t14.floodplainDepthFraction = 0.30f; t14.floodplainWidthMultiple = 16f;
            t14.lakeBasinDepth = 0.01f; // D45b: 0.04 (72 m) matches t11.minLakeDepth / t12.minDepth so the river solve treats the same 10 placed basins as lakes. D41: a solver lake is only a deep closed pool; with lakeBodyLimit the river solve only treats the targetLakes largest basins as water
            t14.lakeBodyLimit = targetLakes; // D41 (2026-12-22): only the placed lakes (largest N basins) are water; every other valley hollow stays dry land so the 8-12 km main rivers run through it instead of ending at a 4.5 km "lake"
            // D42 (owner 2026-12-22): the river solve's lakes are the SAME basins the terrain places (Lake Fill: depth 0.02,
            // area 0.15-0.90 km2, top N), so designed lake-mouth and lake-source rivers end at real placed lakes.
            t14.lakeMinimumAreaSquareMetres = 150000f; t14.lakeMaximumAreaSquareMetres = 2500000f;
            t14.naturalRuggedness = 1f; t14.naturalSeed = 64559;
            t14.scaleToWorld = true; t14.selectRiverFamilies = true; t14.trunkReferenceAreaKm2 = 25f / 9f; t14.maxTrunkRivers = 512; // D41 owner equation: 9 river families per 25 km2 (5x5 km = 9) -> 144 at 20 km
            t14.sideRiversPerTrunk = 4; t14.streamsPerRiver = 3;
            t14.quotaByMouthType = true; t14.lakeFamilyFraction = 3f / 9f; t14.strayFamilyFraction = 1f / 9f; // D42 owner quota per 9 rivers: 3 drain to lakes, 5 to ocean, 1 stray (4 big = 1 lake-source + 3 sea)
            t14.strayMaxLengthMetres = 2200f; t14.distributariesPerTrunk = 3; t14.deltaFraction = 0.14f;
            // D42 owner correction (2026-12-22): 1 BIG main river per 5 x 5 km -> 5 km world: 1, 20 km: 4, 40 km: 8.
            // The node derives the count from the world SPAN (longRiverReferenceSpanKm = 5) and the length bounds
            // from the span fractions: min 8 km (0.667 x 12 km) and max 12 km (0.6 x 20 km); the head is cut at the
            // cap. longTrunkRivers here is only the ON switch (non-zero), not the count.
            t14.longTrunkRivers = 1; t14.longRiverReferenceSpanKm = 5f;
            t14.longRiverMaxLengthFraction = 0.6f; t14.longRiverMinLengthFraction = 0.667f;
            t14.longRiverSideRivers = 6; t14.longRiverStreamsPerSide = 4; t14.maxEnforcedCutMetres = 90f; // D45 (owner): the valley may be dug up to 90 m deep so the river never climbs
            t14.hierarchyTargets.enabled = false;

            // D40: banks ease down across a real valley shoulder (bank 12 m, floodplain 48 m scaled;
            // bankEase 0.005 = 4.5 m drop at the water's edge) instead of the old 0.9 m hairline.
            var t15 = Add<RiverBanksNode>(g, new Vector2(2580f, 420f));
            t15.bankBandMetres = 12f * s; t15.floodplainMetres = 48f * s; t15.bankEase = 0.005f; t15.channelHalfWidthMetres = 4f;

            var t16 = Add<RiverFillNode>(g, new Vector2(2840f, 420f));
            t16.drainageResolution = 512; t16.bankFreeboard = 0.15f; t16.minDepth = 0.006f; // D40: 18 m at 900 m world height left river water only in the deepest 2 cells; 5.4 m lets every carved trunk/stream fill

            var t17 = Add<WaterBankSeatNode>(g, new Vector2(2840f, 160f));
            t17.benchWidth = 2f; t17.maxRaiseMetres = 0.5f; t17.skirtWidth = 60f * s; t17.strength = 0.6f;

            var t18 = Add<WaterBankSeatNode>(g, new Vector2(3100f, 300f));
            t18.benchWidth = 2f; t18.maxRaiseMetres = 0.5f; t18.skirtWidth = 50f * s; t18.strength = 0.6f;

            // D38/D40: world edge falloff. The whole border band (2500 m on a 20 km world) eases to
            // 0.10 (144 m below sea level) so every world edge ends in open ocean - no land, no
            // cut chunks at the border. D40: placed right after the coastal shelf shaper (BEFORE
            // the hydrology / lake / river solve) so the solvers see the final ocean ring and every
            // river mouth / delta reaches the sea instead of stopping at the old post-river wall;
            // since every later carve is lower-only the border stays ocean to the outputs.
            var t28 = Add<WorldEdgeFalloffNode>(g, new Vector2(1700f, 160f));
            t28.falloffMeters = 1400f * s; t28.edgeHeight = 0.10f; t28.curvePower = 1.5f; t28.falloffX = true; t28.falloffZ = true; // D41: 2500 -> 1400 m keeps an ocean ring on every edge with a larger island

            var t19 = Add<HeightOutputNode>(g, new Vector2(3400f, 60f));
            t19.heightScale = WorldMaxHeightMetres; t19.seaLevel = SeaLevel; t19.seaFreeboardMetres = 30f; t19.continentalRiseMetres = 45f;
            t19.continentalRiseDistanceMetres = 3000f; t19.continentalRiseStrength = 0.25f; t19.shoreGuardDeadzoneMetres = 80f;

            var t20 = Add<OceanLevelNode>(g, new Vector2(3400f, 240f));
            t20.seaLevel = SeaLevel;

            // D38 climate variety: elevation lapse (0.75) gives alpine cold on every mountain; noise
            // adds organic warm/cool patches. No straight-line split anywhere.
            var t21 = Add<TemperatureMapNode>(g, new Vector2(3100f, 560f));
            t21.equatorTemperature = 1f; t21.poleTemperature = 0.62f; t21.poleDistance = 200000f; t21.lapseRate = 0.75f;
            t21.noiseStrength = 0.07f; t21.noiseSize = 3000f * s;

            var t22 = Add<MoistureMapNode>(g, new Vector2(3100f, 740f));
            t22.baseMoisture = 0.55f; t22.drainageInfluence = 0.35f; t22.rainShadowStrength = 0.22f; t22.windDirection = 270f;
            t22.noiseStrength = 0.12f; t22.noiseSize = 1800f * s; t22.seed = 55661;

            var t23 = Add<WaterMaskNode>(g, new Vector2(3400f, 420f));

            var t24 = Add<BlendNode>(g, new Vector2(3400f, 620f));
            t24.mode = BlendMode.Multiply; t24.opacity = 1f;
            t21.editorPosition = new Vector2(2840f, 620f);
            t22.editorPosition = new Vector2(2840f, 760f);
            t24.editorPosition = new Vector2(3400f, 620f);

            var t25 = Add<BlendNode>(g, new Vector2(3400f, 780f));
            t25.mode = BlendMode.Multiply; t25.opacity = 1f;

            var t26 = Add<BiomeClassifierNode>(g, new Vector2(3660f, 700f));

            // D38: native snow in channel 4 (guide slot 4) from Snow015, above normalized height 0.72 (~648 m).
            // Water-bare beds/shore bands then resolve to layer 2 (Mud/Silt, the wet shore material).
            var t27 = Add<BiomeSplatOutputNode>(g, new Vector2(3920f, 520f));
            t27.layerCount = 8; t27.seaLevel = SeaLevel;
            t27.snowEnabled = true; t27.snowLayer = 4; t27.snowLine = 0.72f; t27.snowBlend = 0.09f;
            t27.snowMaxSlope = 42f; t27.snowSlopeBlend = 9f;
            t27.snowAlbedo = LoadSurfaceTex("Snow015", "Snow015_2K-PNG_Color.png");
            t27.snowNormal = LoadSurfaceTex("Snow015", "Snow015_2K-PNG_NormalGL.png");
            t27.snowAO = LoadSurfaceTex("Snow015", "Snow015_2K-PNG_AmbientOcclusion.png");
            t27.snowTint = new Color(0.92f, 0.94f, 0.97f, 1f);
            t27.snowTileSize = new Vector2(10f, 10f); t27.snowSmoothness = 0.1f;
            t27.beachHeight = 0.004f; t27.beachMaxSlope = 12f; t27.bareLayer = 2;
            t27.biomeSoftening = 4f; t27.biomeBlendNoise = 60f; t27.biomeBlendNoiseScaleM = 80f; t27.contrast = 1.25f;
            t27.rules = new List<BiomeSplatRule>
            {
                Rule(BiomeType.TropicalRainforest, 7), Rule(BiomeType.TropicalSeasonalForest, 7), Rule(BiomeType.Savanna, 6),
                Rule(BiomeType.Desert, 3), Rule(BiomeType.TemperateRainforest, 7), Rule(BiomeType.TemperateForest, 7),
                Rule(BiomeType.TemperateGrassland, 6), Rule(BiomeType.BorealForest, 7), Rule(BiomeType.Tundra, 6), Rule(BiomeType.Ice, 4)
            };

            // --- terrain chain ---
            Connect(g, t40, 0, t45, 0);
            Connect(g, t45, 0, t04, 0);
            Connect(g, t02, 0, t04, 1);
            Connect(g, t04, 0, t46, 0);
            Connect(g, t43, 0, t46, 1);
            Connect(g, t46, 0, t47, 0);
            Connect(g, t44, 0, t47, 1);
            Connect(g, t48, 0, t49, 0);
            Connect(g, t47, 0, t50, 0);
            Connect(g, t49, 0, t50, 1);
            Connect(g, t50, 0, t41, 0);
            Connect(g, t01, 0, t41, 1);
            Connect(g, t41, 0, t42, 0);
            Connect(g, t42, 0, t05, 0);
            Connect(g, t05, 0, t06, 0);
            Connect(g, t06, 0, t07, 0);
            Connect(g, t06, 0, t08, 0);
            Connect(g, t06, 0, t09, 0);
            Connect(g, t08, 0, t09, 1);
            Connect(g, t07, 0, t09, 2);
            Connect(g, t09, 0, t10, 0);
            // --- edge falloff first, then hydrology on the final ocean-ringed ground ---
            Connect(g, t10, 0, t28, 0);
            Connect(g, t28, 0, t11, 0);
            Connect(g, t28, 0, t12, 0);
            Connect(g, t11, 0, t12, 1);
            Connect(g, t28, 0, t13, 0);
            Connect(g, t12, 0, t13, 1);
            Connect(g, t12, 2, t13, 2);
            Connect(g, t13, 0, t14, 0);
            // --- rivers + bank seats ---
            Connect(g, t14, 0, t15, 0);
            Connect(g, t14, 1, t15, 1);
            Connect(g, t15, 0, t16, 0);
            Connect(g, t14, 1, t16, 1);
            Connect(g, t15, 0, t17, 0);
            Connect(g, t12, 2, t17, 1);
            Connect(g, t12, 0, t17, 2);
            Connect(g, t17, 0, t18, 0);
            Connect(g, t16, 2, t18, 1);
            Connect(g, t16, 0, t18, 2);
            // --- rivers + bank seats -> outputs / water mask ---
            Connect(g, t18, 0, t19, 0);
            Connect(g, t18, 0, t20, 0);
            Connect(g, t20, 0, t23, 2);
            Connect(g, t16, 0, t23, 0);
            Connect(g, t12, 0, t23, 1);
            // --- climate / moisture / biome ---
            Connect(g, t18, 0, t21, 0);
            Connect(g, t03, 0, t24, 0);
            Connect(g, t21, 0, t24, 1);
            Connect(g, t18, 0, t22, 0);
            Connect(g, t03, 1, t25, 0);
            Connect(g, t22, 0, t25, 1);
            Connect(g, t24, 0, t26, 0);
            Connect(g, t25, 0, t26, 1);
            Connect(g, t23, 0, t26, 2);
            Connect(g, t18, 0, t27, 0);
            Connect(g, t26, 0, t27, 1);
            Connect(g, t26, 1, t27, 4);
            Connect(g, t23, 0, t27, 2);

            Debug.Log("[GWTS] world: main graph nodes=" + g.nodes.Count + " wires=" + g.connections.Count + " rules=" + t27.rules.Count +
                      " scale=" + N(s) + " snowLine=" + N(t27.snowLine) + " edgeFalloffM=" + N(t28.falloffMeters) + " edgeHeight=" + N(t28.edgeHeight) +
                      " lakes=" + targetLakes + " riverInit=" + N(t14.channelInitiationFraction) + " familiesPerKm2=" + N(1f / t14.trunkReferenceAreaKm2) +
                      " trenchBankMul=" + N(t14.trenchBankMultiple) + " depthScale=" + N(t14.depthScale) +
                      " longRiversPerKm=" + N(t14.longRiverReferenceSpanKm) + " longOn=" + t14.longTrunkRivers + " longMaxFrac=" + N(t14.longRiverMaxLengthFraction) + " longMinFrac=" + N(t14.longRiverMinLengthFraction) +
                      " lakeBasinDepth=" + N(t14.lakeBasinDepth) + " maxEnforcedCut=" + N(t14.maxEnforcedCutMetres) + " landRadius=" + N(t01.landRadius) +
                      " worldHeightM=" + N(WorldMaxHeightMetres) + " voronoiCellM=" + N(t48.cellSize) + " voronoiClampMax=" + N(t49.max) + " voronoiBlendOpacity=" + N(t50.opacity));
        }

        private static BiomeSplatRule Rule(BiomeType biome, int ground)
        {
            BiomeSplatRule r = new BiomeSplatRule();
            r.biome = biome; r.groundLayer = ground; r.slopeLayer = 1; r.slopeStart = 35f; r.slopeEnd = 60f;
            r.highLayer = 0; r.highStart = 0.90f; r.highEnd = 0.98f; r.weight = 1f;
            return r;
        }
    }
}
