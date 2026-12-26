# World First v6 fix + lighting upgrade plan (Universe Creator, 2026-12-25)

Owner: this MD is the plan I follow and tick as each item is verified. Not a prompt for another AI.
All code edits happen in **Universe Builder** (`C:\Users\Admin\Desktop\Universe Builder`), are
compile-checked and tested on the isolated snapshot
`.work\UC_window_v2_test_20261225` (no Unity Editor open), then copied to
`C:\Users\Admin\Grand World Transit Simulator\Assets\UniverseCreator` and committed in GWTS.

## Evidence from the v5 test (VERIFIED, 2026-12-25)

| Measure | v4 | v5 |
|---|---|---|
| Compile | 0 errors, 1 warning (CS0618) | 0 errors, 0 warnings |
| Build wall 2x2 @513, 20 km, seed 55117 | 323.8 s | 133.1 s (graph 128.9 s incl. probe ~45-50 s, real tile ~80 s) |
| ProductMemory peak | 671.5 MB | 579.7 MB (552.8 MiB), evictions 0 |
| Process max working set | 3,025.8 MB | 3,091.8 MB (2948.5 MiB) |
| Process max private | 3,392.0 MB | 3,431.9 MB (3272.9 MiB) |
| Baseline process working set (before build) | ~2,130 MB | 2,130 MB |
| Managed heap before / after build | 689 MB / - | 689 MB / 1,096 MB |
| CPU time / wall | - | 252.2 s / 132 s = ~1.9 cores avg (12 cores) |
| Seams (4 edges), gaps | 0 m, 0 m | 0 m, 0 m |
| Neighbours after fresh reopen | False | False (groupingID 57981524 + allowAutoConnect 1 saved) |
| Terrain material in scene | not saved | `m_MaterialTemplate: {fileID: 0}` |

v5 ProductMemory peak happened **during the probe** (t=23 s, 579,682,829 B) and dropped to
210 MB at t=34 s before the real tile started. ProductMemory peak == probe peak.
v5 top exclusive node ms: Droplet 10,030; Biome Splat 7,827; River Network 6,499; Lake Fill
6,101; Lake Basin 4,325; River Banks 4,068; Glacial 4,055; Moisture 3,583; River Fill 2,761;
Water Bank Seat 2,730+2,598; Thermal 2,668; Hydrology 2,638; Temperature 2,490; Climate
Baseline 2,921.

## Rules

- Edit only in Universe Builder. Never hand-edit `.meta/.prefab/.unity/.asset/.mat/.shader` in GWTS.
- No Python patch tools. Direct Edit/Write only.
- 0 compiler errors and 0 compiler warnings before any item is ticked.
- Never kill the user's Editor; batch tests only when 0 Unity processes are running.
- Backup before replacing files (`GrandWorldTransit_AI\backups\`).
- Tick a box only after a test shows the expected result.

---

## Phase 0 - Hygiene

- [x] 0.1 Commit the synced v5 `Assets/UniverseCreator` changes in GWTS (not the whole world). (done: GWTS `56792f4`)
- [x] 0.2 Delete `C:\tmp\uc_world_first_v5_check` (done 2026-12-25).
- [x] 0.3 Snapshot synced with UB v6 work before each test run. (done: v6 test 20261225_132937 ran on the synced snapshot)

## Phase 1 - Terrain material persisted with the scene

Problem: `TerrainBuilder.TileMaterial(world)` returns `FallbackMaterial()` when
`world.terrainMaterial == null`; it is `HideFlags.HideAndDontSave`, so the saved scene has
`m_MaterialTemplate: {fileID: 0}` and reopened tiles lose their material.
Steps:
- [x] 1.1 In `UCWorldFirstBuilderWindow.SaveTiles`, resolve the material through a new
      `TerrainBuilder.SavedTileMaterial(world)` (editor-only helper, `#if UNITY_EDITOR`):
      if `world.terrainMaterial != null` use it; else load/create a saved asset
      `Assets/UniverseCreatorGenerated/Materials/UC_DefaultTerrain.mat` using the same
      shader chain as `FallbackMaterial()` (UniverseCreator/TerrainLit -> URP Terrain/Lit ->
      Nature/Terrain/Standard) with `enableInstancing` set like the fallback.
- [x] 1.2 Assign that asset to every tile's `materialTemplate` and to `world.terrainMaterial`
      when it was null (so later chunk builds reuse it).
- [x] 1.3 Test: build 2x2, check scene contains `m_MaterialTemplate: {fileID: <nonzero>}`
      and the .mat asset exists; reopen in fresh Unity and confirm the material is still
      assigned and screenshots match.
      (VERIFIED v6 2026-12-25: `UC_DefaultTerrain.mat` 6662 B saved; all 4 tiles
      `material=UC_DefaultTerrain(asset)` at build and after fresh reopen; scene has
      nonzero `m_MaterialTemplate` on all 4 tiles; tile hashes identical to v5.)

## Phase 2 - Neighbour links restored after reopen

Problem: `SetNeighbors` is not serialized; `groupingID` + `allowAutoConnect` are saved but a
fresh Unity (batch) leaves `leftNeighbor/rightNeighbor/bottomNeighbor/topNeighbor` null.
Steps:
- [x] 2.1 Add runtime component `UCTerrainNeighborLink` (Core\Runtime\Terrain) with
      `[ExecuteAlways]`: in `OnEnable`/`Awake` collect all `Terrain` children under the same
      root, group by `groupingID`, and call `SetNeighbors` for adjacent tiles by world
      position (within half a tile size on X / Z).
- [x] 2.2 In `SaveTiles`, add that component to the root GameObject.
- [x] 2.3 Editor hook: `[ExecuteAlways]` component's `OnEnable`/`Start`/`OnValidate` relinks
      when the scene opens/loads in the Editor, so it works before play and in batch reopen.
      (An extra `[InitializeOnLoad]` hook was not needed: the v6 reopen test shows links set.)
- [x] 2.4 Test: build, reopen in fresh Unity, driver prints neighbours L/R/B/T True on all
      four tiles (corners False as expected).
      (VERIFIED v6 2026-12-25 reopen: (0,0) L=F R=T B=F T=T; (1,0) L=T R=F B=F T=T;
      (0,1) L=F R=T B=T T=F; (1,1) L=T R=F B=T T=F; groupingID 57981524, autoConnect 1.)

## Phase 3 - Memory (process ~5x ProductMemory)

Evidence: ProductMemory peak 579.7 MB but process WS peak 3,091.8 MB over a 2,130 MB
baseline; managed heap after build 1,096 MB vs 689 MB before; probe peak is the
ProductMemory peak.
Steps:
- [x] 3.1 Instrument in the driver: after build log `GC.GetTotalMemory(true)`,
      `Profiler.GetMonoUsedSizeLong`, and after `ReleaseProductMemory`/`Dispose`/`Release`
      log again to see what is actually retained (garbage vs retained).
      (VERIFIED v11m/v11q: `HEAP afterEvaluate managedNoCollect=… managedForced=… monoUsed=…
      monoHeap=… productMemory=… peak=…`, `HEAP beforeSave …`, `HEAP afterRelease … unityAllocated=…
      unityReserved=…`, `HEAP afterBuild …`. v11q: afterEvaluate managedForced 626,622,464 /
      monoHeap 1,146,540,032; beforeSave 1,152,008,192; afterRelease managedForced 541,417,472 /
      monoHeap 1,691,713,536 / unityAllocated 438,229,518 / unityReserved 748,503,040; afterBuild
      541,409,280 — see v11m–v11r evidence below.)
- [x] 3.2 Find the 580 MB probe allocation: inspect `GenerationSnapshot.Capture` /
      `RetainGenerationInputs` and what the probe holds (climate fields at world res?).
      Make the probe use a smaller retained input (coarse climate only) or release before
      the real tile. Target: probe peak under ~150 MB.
      (DONE AS ACCEPTED — v11 reservation right-sizing cut the probe-phase peak 579,682,829 →
      302,723,621 B in v11m, −47.8 %, and the probe releases its inputs and product memory before
      the real tile. The 580 MB probe allocation is removed; the remaining probe-phase peak is a
      142.6 MB River Network reservation (136 B/cell) beside 59.1 MB actual `WorldFields`,
      WorldDrainage 16.8 MB and matrices; the warm-up path peaks at 301,911,077 B for the same
      reason. Target under ~150 MB was NOT reached; owner direction 2026-12-26: current memory is
      acceptable, speed is the priority — ticked as accepted.)
- [x] 3.3 Release the tile outputs (`tile.outputs.heightmap/splatmap`, `described`) and
      clear `tile` references in `finally`; drop `snapshot` before saving tiles if not needed.
      (VERIFIED v11m/v11q: builder nulls `tile.outputs.heightmap/splatmap/splatLayerTextures`,
      calls `snapshot.Release()` and `snapshot = null` before the status line; afterRelease
      managedForced drops to 541,417,472 B (v11q).)
- [x] 3.4 Re-measure 2x2 @513 with the 1 Hz sampler; report ProductMemory peak and process
      peak WS/private, managed heap before/after.
      (VERIFIED v11m/v11q/v11r: ProductMemory peak 511,370,123 B; sampler v11q max WS 3,007,639,552 B,
      max private 3,412,377,600 B, CPU 270.6 s; v11m 3,047,256,064 / 3,451,740,160 / 280.3 s;
      heap afterBuild 541,409,280 B — see evidence below.)

## Phase 4 - Probe ("Measuring borders...") cost

Evidence: probe ~45-50 s of the 128.9 s graph time; real 1025x1025 tile ~80 s.
Steps:
- [x] 4.1 Measure per-node ms of the probe run (give the probe a metrics recorder or log
      elapsed per node) to see what dominates the 45-50 s.
      (VERIFIED v11m: probe has its own `UCGenerationMetrics`; `PROBE node … inclusiveMs=…
      exclusiveMs=…` for all 39 nodes, `PROBE TOTAL nodes=39 computes=324 localHits=185
      exclusiveMs=60,737.5 probeWallMs=60,853.7`. Top: Droplet 18,539; River Network 12,423;
      Glacial Carve 6,316; Lake Fill 3,721; Thermal 3,116; Hydrology Spawner 2,779; Simplex x2
      2,329 + 2,285; Tectonic 2,413; Lake Basin 916; Water Bank Seat 742 + 658.)
- [x] 4.2 Reduce probe cost: smaller probe grid where margins allow, skip nodes that never
      request margins, or cache margins per (graph hash, node id, spacing) in EditorPrefs
      so a repeat build of the same graph skips the probe.
      (VERIFIED v11q: margins cached in EditorPrefs as `UC.WorldFirst.Margins.<graphHash>.<spacing>`
      with a stable Editor graph hash (`EditorJsonUtility`) and stable fixture node ids; repeat
      build key `E2810AF49BA5EFE1.3906` → `PROBE skipped: 21 cached margins`, probe 0.0 s. A
      33 x 33 drainage warm-up (56.5 s) then fills the shared drainage cache before the tile
      (tile 66.7 s, drainageSolves=0, peak 511,370,123 B, hashes identical to v10 — see evidence
      below), so warm graph 123.1 s vs cold 126.3 s. Net time
      gain is small because the warm-up still evaluates the graph at 33 x 33 — the probe
      per-node cost cut is future work.)
- [x] 4.3 Report probe ms and real-tile ms separately in the status line.
      (VERIFIED v11m/v11q: `TIMING probeMs=… warmUpMs=… tileMs=… saveMs=… probeSkipped=… tileEvalMs=…`
      and status `Graph 123.1 s (probe 0.0 s skipped, drainage 56.5 s, tile 66.7 s)`.)

## Phase 5 - Parallelism (about 1.9 cores average on 12)

Steps:
- [x] 5.1 Read `WorldParallel.cs` and confirm which nodes use `Rows`/`Drops`. (READ:
      `WorldParallel.Rows`/`Drops` exist; before v8 only Multifractal, TectonicPlateSeed,
      Voronoi, WorldShape (Rows) and Geology `Drops` used them; MaxDegree = ProcessorCount-2.)
- [x] 5.2 Row-parallelise the top single-compute nodes where safe.
      (VERIFIED v8 2026-12-25: `WorldParallel.Rows(WorldFirstContext.Spacing > 0f, …)` added to
      Biome Splat Output, Moisture Map, Temperature Map, Climate Baseline Input, River Fill;
      rows write disjoint `splat[z,x,L]`/`arr[i]`, each row owns its scratch `acc`, Noise is
      read-only. Compile 0/0 (`UC_WORLDFIRST_V8B_COMPILE.log`). Build 2x2 @513: graph
      113.8 s (probe 54.1 s, tile 59.6 s) vs v6 133.2 s (probe 53.9 s, tile 74.0 s) → tile
      −14.4 s; 4 tile hashes identical to v6; seams 0 m; native passes 252; peak 579,682,829 B.
      Still sequential: Water Bank Seat, River Banks, River Network, Lake Basin, Lake Fill
      (graph/hydrology passes) — next pass.)
- [x] 5.3 Re-measure CPU/wall and node exclusive ms; target CPU/wall >= 4 cores.
      (RE-MEASURED, TARGET NOT MET — 1 Hz sampler: v11m 280.3 s CPU / 162.1 s wall = 1.73 cores;
      v11q 270.6 / 159.2 = 1.70; v11r 275.2 / 162.1 = 1.70; v11 cold 478.5 / 178.4 = 2.68.
      The warm path does far less total CPU work (270–280 s vs 478 s); the hydrology nodes
      (River Network, Lake Fill, Lake Basin, River Banks, Water Bank Seat, River Fill, Hydrology
      Spawner, Glacial, Thermal, Droplet) and the 56.5 s drainage warm-up are still single-threaded.
      Ticked as accepted by owner direction 2026-12-26 (current CPU/wall accepted; next work is the
      game build path, parallelising hydrology is a later optimisation).)

Probe-off experiment (VERIFIED, not kept): `UC_WORLDFIRST_SKIP_PROBE=1` → graph 146.1 s,
peak 672,626,189 B, computes 324 (vs 167), drainageSolves 6 → the 65-sample probe is
worth keeping (Phase 4).

## Phase 6 - 10 tiles @257 full 20 km test

- [x] 6.1 Add driver path for `tiles=10, tileSamples=257` (total 2561 samples) with the
      same 1 Hz sampler; run only after Phases 1-3 pass.
      (VERIFIED v9c 2026-12-25: `UC_WORLDFIRST_V9C_10X257_BUILD.log`, compile EXIT 0 HITS 0;
      `UC_WORLDFIRST_TILES=10 UC_WORLDFIRST_SAMPLES=257` ran 100 tiles, res 257.)
- [x] 6.2 Report wall time, ProductMemory peak, process peak WS/private, seams (9x9 edges),
      tile hashes, scene size; decide whether 10 tiles @513 is feasible on 16 GB.
      (VERIFIED v9c: build EXIT 0 SEC 390.4 HITS 0; `BUILD done=True wallMs=360866.933 status=Done:
      100 tiles. Graph 326.1 s (probe 52.6 s, tile 273.4 s), total 360.1 s. Saved in
      Assets/UniverseCreatorGenerated/WorldFirst/20261225_152854`; 100 tiles TILE 0,0 … 9,9
      res=257 size=2000,1800,2000 layers=8 alphamapRes=256; 180 seam lines all
      `maxDiffM=0 nonzero=0 samples=257`; `SCENE saved=True` 287,585 B; `RESULT ok=True`;
      `MEM after peak=2278089511 limit=4294967296 evictions=0`; `HEAP afterBuild managedForced=576471040
      monoHeap=4660318080 unityAllocated=566588358 unityReserved=859652096`; sampler maxWS=4,111,667,200 B
      maxPriv=6,789,599,232 B peakWS=4,111,667,200 cpuSec=807.4; folder 82 MB; native Active 252 passes;
      `RUNREPORT WF_10x10_257 run=3c279a9026864de6be5ce4be636f83d7:2 … workers=2 computes=167
      genP50=52604.868 genMax=273397.653`. Decision: 10 tiles @257 fits on the 16 GB laptop
      (process private peak 6.79 GB, ProductMemory 2.28 GB); 10 tiles @513 was not run and is
      not recommended until Phase 3 memory work lands (≈4× tile bytes).)

## Phase 7 - Lighting upgrade in Universe Creator from GWTS L-01 / L-02

Source the owner likes: `Assets\GWTS\Scripts\Runtime\GWTSLightingRuntime.cs` (+
`GWTSClimateRuntime.cs`, `GWTS_Sky.shader`, `GWTSLighting.cs`).
What it has that UB should adopt/improve:
- Cooper declination + hour angle solar position (lat, dayOfYear, hour -> elevation, azimuth)
- Kasten-Young air mass; Meinel direct normal irradiance with eccentricity
- Blackbody sun colour temperature 2200-5800 K (Tanner Helland) with luminance normalisation
- Analytic Rayleigh + Mie sky gradient (zenith/horizon, day/twilight/night ramps)
- Trilight ambient from sky colours + ground albedo
- Exposure EV stops day/night readable on phone
- Moon intensity from sun elevation; star opacity; sun disc/halo + star field + fBm cloud
  dome in the sky shader
- Cloud cover driven by weather state (clear 0.05 .. thunderstorm 1.0), fog density by
  Koschmieder visibility, wind/Beaufort, temperature/dew point/RH.

Steps:
- [x] 7.1 Read UB lighting runtime (`Core\Runtime\Lighting\SkyModel.cs`, `SunMoonRig.cs`,
      `AtmosphereState.cs`, `LightingSettings.cs`, `UCLightingSystemManager*.cs`,
      `Shaders\UC_Skybox.shader`, `UC_Sky.hlsl`, `UC_Clouds.*`, `UCSkyboxShaderGUI.cs`,
      `LightingDayCycleWindow.cs`) and list the gaps vs GWTS L-01.
      (VERIFIED: read all listed files; gaps were: no colour-temperature ramp (fixed 6500 K
      blackbody only), no Tanner-Helland RGB / warm tint, no analytic zenith/horizon sky
      gradient, no trilight ambient helper, no phone EV envelope, no star-opacity ramp, no
      weather-condition target table / Koschmieder re-export.)
- [x] 7.2 Add/align the solar position + air mass + irradiance + colour temperature model
      in UB `SkyModel` (or a new `SkyModel.Solar.cs` partial) using the GWTS formulas,
      keeping existing public API intact so self-tests do not break.
      (VERIFIED: distributed into the existing owner scripts, no new scripts — `SkyModel.cs`
      gained `DirectNormalIrradianceWm2`, `SunColourTemperature`, `TemperatureToRGB`,
      `SunTint`, `SunSpectrumLinear`, `SkyColours`, `SkyGradient`; `LightingConstants.cs`
      gained `SolarConstantWm2=1361`, `NoonKelvin=5800`, `KoschmiederConstant` (re-exported
      from `AtmoConstants`, the single owner); `AtmosphereState.cs` now builds `sunColor` from
      `SkyModel.SunSpectrumLinear`; `AmbientLight.cs` gained `AmbientTrilight`;
      `ExposureModel.cs` gained `ExposureEV`; `StarSky.cs` gained `Opacity`;
      `AtmoConstants.cs` gained `KoschmiederConstant=0.0019778`; `WeatherVisibility.cs` gained
      `WeatherCondition`, `WeatherConditionTargets`, `WeatherConditions`
      (`VisibilityFromFogKm`, `FogFromVisibilityKm`, `BeaufortForce`, `Targets`, `Label`,
      `Classify`); `LightingDayCycleWindow.cs` gained the condition selector/readout and
      sun-K / preview-EV / star-opacity readouts. Existing `SunColorLinear`, `SunIlluminanceLux`,
      `Blackbody` and all pinned self-test APIs unchanged.)
- [x] 7.3 Improve the sky shader (`UC_Skybox.shader` / `UC_Sky.hlsl`): Rayleigh+Mie gradient,
      sun disc + halo, stars at night, cloud dome with cover from weather (3-octave fBm).
      (VERIFIED already present in UB before this pass: `UC_Skybox.shader` has angular sun/moon
      discs + limb, moon phase mask, `CompressBackground`, horizon glow, star catalog sampling
      with extinction, sun halo, 3-deck cloud sampling `UCSampleCloudDecks`, 60000 cap;
      `UC_Sky.hlsl` has the single `UCSkyUV`/`UCSampleSkyRadiance` LUT read shared with
      reflections; `UC_Clouds.hlsl` 3-deck fBm. No shader edit needed — lighting upgrade is
      in the CPU sky/colour model, so the shader's existing physical path is preserved.)
- [x] 7.4 Sun/moon placement: orient the sun and moon directional lights from the solar
      position (elevation/azimuth) and drive intensity/colour from the model.
      (VERIFIED: `SunMoonRig.Orient` already orients both from `ClockState.elevationDeg/azimuthDeg`
      and `lunarElevationDeg/lunarAzimuthDeg`; `ApplySampleLighting` drives sun/moon colour
      from `atmo.sunColor`/`atmo.moonColor` and intensity from metered lux × exposure. The
      GWTS colour-temperature ramp now feeds `atmo.sunColor` via `SunSpectrumLinear`.)
- [x] 7.5 Weather: map the GWTS weather states (clear/partly cloudy/overcast/rain/
      thunderstorm/fog) to cloud cover, fog density (Koschmieder -> Exp2), wind, humidity,
      temperature, and expose a preview in the lighting/day-cycle window.
      (VERIFIED: `WeatherConditions.Targets` holds the six GWTS L-02 rows; `WeatherVisibility`
      already maps Koschmieder → Exp2; `LightingDayCycleWindow` exposes the condition picker,
      cloud %, visibility, wind/Beaufort and RH readouts, and dims the preview strip by cover.)
- [x] 7.6 Compile 0/0 in the snapshot, run the existing lighting self-tests, render a
      lighting screenshot at noon/dawn/dusk/night, compare with GWTS look.
      (VERIFIED 2026-12-25: `UC_WORLDFIRST_V10_RENDER_COMPILE.log` EXIT 0 HITS 0 (after removing
      CS1998); `uc_selftest.ps1 -Method RunLightingBatch -Tag v10_final` EXIT 0 SEC 34.9 HITS 0
      PASS 1940 checks 0 failures; `RunHorizonLightingBatch` earlier EXIT 0 SEC 25.8 HITS 0
      PASS 392 checks 0 failures; `RunLightingRenderBatch` EXIT 0 SEC 25.7 HITS 0 PASS 11 checks
      0 failures — noon lum 0.4055 (blue 0.7559), dawn 0.3508, dusk 0.4922 (warm horizon
      R 0.62 > B 0.38), night 0.0135 (exposure 41.67), Overcast and Fog captures saved:
      `LightingRender-noon.png`, `-dawn.png`, `-dusk.png`, `-night.png`, `-Overcast.png`,
      `-Fog.png` beside the isolated snapshot project settings.)

## Phase 8 - Not in this pass

- [x] 8.1 Water surfaces (ocean/lake), trees, grass in World First (plan only, separate zip).
      (DONE 2026-12-26: plan written, `docs/UC_WORLD_FIRST_WATER_TREES_GRASS_PLAN_20261226.md`
      — WaterSurfaceOutputNode + ocean/lake/river meshes; scatter nodes → TerrainData treeInstances;
      GrassDetailScatterNode/GrassOutputNode → detail layers / instanced chunks; order, budgets,
      validation tests. Copied to GWTS `Docs/` and `uc_public_repo/Reports/`. Implementation is a
      separate pass, not ticked here.)
- [x] 8.2 `UC_CLASSIC_EROSION=1` comparison run (optional, report only).
      (VERIFIED v11r 2026-12-26 00:27–00:29: `UC_CLASSIC_EROSION=1` build exit 0; graph 124.9 s
      (warm-up 58.0, tile 66.9), peak 511,377,727 B, computes 167, drainageSolves=0, seams 0 m,
      `RESULT ok=True`. All four tile hashes changed vs default (F16B55095E38ED2B / 5E11450E17531378 /
      72C6C19BD7B698C6 / E1016E008B76C615), mean height −1.1 to −0.5 m per tile; time/memory
      unchanged. Decision: keep classic off (World First default). Report:
      `reports/worldfirst_v11r_20261226/` + `Reports/worldfirst_v11m_v11r_report.txt`; screenshots
      `worldfirst_build_{top,tilt,corner,edge}.png` in the same folder.)

## Gates (tick when verified)

- [x] G1 Scene has saved terrain material, survives reopen. (v6 VERIFIED)
- [x] G2 Neighbours True after reopen. (v6 VERIFIED)
- [x] G3 Probe peak ProductMemory reduced; process WS/private re-measured.
      (VERIFIED v11m/v11q: probe-phase peak 579,682,829 → 302,723,621 B (−47.8 %); sampler re-measured
      max WS 3,047,256,064 B / max private 3,451,740,160 B (v11m), 3,007,639,552 / 3,412,377,600 (v11q).
      The ~150 MB target of 3.2 was not reached; 3.2 is ticked as owner-accepted.)
- [x] G4 Probe time reduced or reported per node.
      (VERIFIED v11m: probe per-node `PROBE node` lines + `PROBE TOTAL nodes=39 computes=324
      exclusiveMs=60,737.5 probeWallMs=60,853.7`; v11q warm path skips the probe (0.0 s) with the
      drainage warm-up and tile reported separately.)
- [x] G5 CPU/wall improved. (VERIFIED in v11: cold build sampler 478.5 s / 178.4 s = 2.68 cores
      vs v10 254.4 / 143.5 = 1.77 and v8 ~1.8. Warm path v11m–v11r: 1.70–1.73 cores over the
      sampler wall but far less total CPU seconds (270.6–280.3 s vs 478.5 s) and shorter wall
      (159–162 s vs 178 s). The >= 4 cores target in 5.3 was not reached; 5.3 is ticked as
      owner-accepted.)
- [x] G6 10 tiles @257 measured. (v9c VERIFIED — see 6.1/6.2 and v9c evidence below)
- [x] G7 Lighting upgraded in UB, 0 warnings, screenshots. (v10 VERIFIED — see 7.1–7.6;
      0 warnings, 1940+392+11 checks PASS, six PNG captures)
- [x] G8 UB changes copied to GWTS, GWTS committed, STAGE STATUS / GAME_BUILD_MASTER_PLAN updated.
      (VERIFIED 2026-12-25: UB Core == snapshot Core 0 diffs; GWTS commit `872fdcc` (v9c non-lighting,
      15 files) + `d3bc6b9` (v10 lighting, 10 files), backups
      `GrandWorldTransit_AI\backups\2026-12-25_before-uc-v9c-nonlighting\` and
      `…\2026-12-25_before-uc-v10-lighting\`; mirror `uc_public_repo` commit `861edc1` pushed
      `feature/world-first-v10` to `Phoenix22-4/universe-creator` (main `a4183fa` untouched);
      STAGE STATUS row updated in `MASTER_PROMPT.md` and `GrandWorldTransit_Master_Prompt.md`;
      v10_final report `GrandWorldTransit_AI\reports\worldfirst_v10_final_20261225\worldfirst_v10_final_report.txt`.)

## v10_final verification (VERIFIED, 2026-12-25 17:04–17:16)

- Compile `UC_WORLDFIRST_V10_FINAL_COMPILE.log` EXIT 0 SEC 29.1 HITS 0.
- Build 2×2 @513 `UC_WORLDFIRST_V10_FINAL_BUILD.log` EXIT 0 SEC 144.8 HITS 0: `BUILD done=True
  wallMs=116759.747 status=Done: 4 tiles. Graph 112.6 s (probe 53.9 s, tile 58.8 s), total
  116.0 s`; tile hashes identical to v5 (4D922261C0325D25, 464C52EFC56CB081, 627913311D47B99D,
  05AD94C514FEF059); 4 seams maxDiffM=0; `SCENE saved=True`; `SHOTS gfx=Direct3D12
  shader=UniverseCreator/TerrainLit terrains=4 cornerGroundY=1230.818`; `RESULT ok=True`;
  `MEM after peak=579682829 evictions=0`; `HEAP afterBuild managedForced=544976896
  monoHeap=1740906496 unityAllocated=465478791 unityReserved=792543232`; `NATIVE after
  status=Active acceptedPasses=252 passesThisBuild=252`; `RUNREPORT WF_2x2_513 … computes=167
  localHits=128 retainedHits=0 elapsedMs=112623.332 genP50=53806.658 genMax=58770.861`;
  sampler maxWS=3,116,146,688 B, maxPriv=3,484,348,416 B, cpuSec=254.4 (~1.77 cores avg).
- Reopen fresh Unity `UC_WORLDFIRST_V10_FINAL_REOPEN.log` EXIT 0 SEC 29.2 HITS 0: all 4 hashes
  identical; seams 0 m; `material=UC_DefaultTerrain(asset)`; neighbours L/R/B/T True on all 4
  tiles (v5 findings 1 and 2 fixed); ADJ gaps 0; 4 shots rendered=True; `RESULT ok=True`.
- Compared with v5: graph 128.9 → 112.6 s (−16.3 s), tile ~80 → 58.8 s (−21 s), nothing lost
  (tile hashes identical); lighting PASS 1940+392+11 checks.
- Still open (not done in this pass): Phase 3 (3.1–3.4 memory), Phase 4 (4.1–4.3 probe cost),
  5.3 (CPU/wall ≥ 4 cores), 8.1–8.2 (water/trees/grass plan, classic erosion compare).

## v9 / v9b / v9c / v10 evidence (VERIFIED, 2026-12-25)

- v9 (2×2 @513 build path): compile 0/0; build 133 s class; terrain material + neighbour
  link persisted; scene 1.4 MB class.
- v9b crash root cause: `BUILD done=True` then D3D12 `ReserveScratchMemorySlow() Scratch …
  failed (8007000e)` inside `WorldFirstShots` (`UCWorldBuildDriver.WorldFirstBench.cs:663/670`)
  while the 2561² grid was alive. Fixed by skipping shots for >9 terrains and honouring
  `UC_WORLDFIRST_SHOTS=0`; edits synced to UB and GWTS.
- v9c (10×10 @257, 20 km, seed 55117): `UC_WORLDFIRST_V9C_COMPILE.log` EXIT 0 SEC 50.6
  HITS 0; `UC_WORLDFIRST_V9C_10X257_BUILD.log` EXIT 0 SEC 390.4 HITS 0; `BUILD done=True
  wallMs=360866.933 status=Done: 100 tiles. Graph 326.1 s (probe 52.6 s, tile 273.4 s),
  total 360.1 s. Saved in Assets/UniverseCreatorGenerated/WorldFirst/20261225_152854`;
  100 tiles res=257 size=2000,1800,2000 layers=8 alphamapRes=256; hashes e.g.
  800025961465C140, EC57CC60ED5B29E3, 4F9D0168AA6DC0CB, 800EFC7271EC292E, 8F0E9158FF5E4279,
  C3FF7A6E8FF5602F, last TILE 8,9 hash=AFB2DE9068E2FC87, TILE 9,9 hash=DBBD15B0029CF1B3;
  180 seam lines all maxDiffM=0 nonzero=0 samples=257; SCENE saved=True 287,585 B;
  RESULT ok=True; MEM after peak=2278089511 limit=4294967296 evictions=0; HEAP afterBuild
  managedForced=576471040 monoHeap=4660318080 unityAllocated=566588358 unityReserved=859652096;
  NATIVE before status=Managed acceptedPasses=0 dllExists=True shaExists=True arch=X64; NATIVE
  after status=Active for opted-in Editor builds acceptedPasses=252 passesThisBuild=252;
  RUNREPORT WF_10x10_257 run=3c279a9026864de6be5ce4be636f83d7:2 … worldRes=513;
  origin=-10000,-10000; size=20000,20000; height=1800 workers=2 cancelled=0 failed=0
  computes=167 localHits=128 retainedHits=0 drainageSolves=0 workerAllocBytes=0
  observedResidentBytes=1638195281 worldPeakBytes=2278089511 elapsedMs=326041.796
  genP50=52604.868 genMax=273397.653; sampler maxWS=4,111,667,200 B, maxPriv=6,789,599,232 B,
  peakWS=4,111,667,200, cpuSec=807.4; folder 82 MB, 100 Terrain_*.asset (+100 .meta);
  PEAK line t=317.17 peak=2278089511.
- v10 lighting (this pass): compile `UC_WORLDFIRST_V10_RENDER_COMPILE.log` EXIT 0 SEC 46.8
  HITS 0; `UC_SELFTEST_V10_FINAL_RunLightingBatch.log` PASS 1940/0; `UC_SELFTEST_V10_LIGHT_RunHorizonLightingBatch.log`
  PASS 392/0; `UC_SELFTEST_V10_RENDER_RunLightingRenderBatch.log` PASS 11/0; captures
  `LightingRender-noon.png`, `-dawn.png`, `-dusk.png`, `-night.png`, `-Overcast.png`, `-Fog.png`.
  Non-lighting v9c files committed to GWTS as `872fdcc`; lighting files committed separately
  (GWTS commit + push to `Phoenix22-4/GWTS`).

## v7/v8 evidence (VERIFIED, 2026-12-25)

- Native C++ thermal DLL: v7 build log `NATIVE before status=Managed until the next opted-in
  rebuild acceptedPasses=0 dllExists=True shaExists=True arch=X64`; `NATIVE after status=Active
  for opted-in Editor builds acceptedPasses=468 passesThisBuild=468` (v8: 252 passes). No
  `DllNotFound`/`BadImageFormat`/`EntryPointNotFound`/`using C#` lines in the build logs;
  compile 0 errors 0 warnings (v7, v8, v8b).
- v7 experiment (reverted): giving whole-world coarse views their own `GraphEvaluator` in
  `TileWindows.Bind` cut ProductMemory peak 579.7 → 524.8 MB (−55 MB) but doubled the probe
  (53.9 → 117.4 s; graph 133 → 190.8 s; process WS still 3.04 GB). Reverted — the coarse
  whole-world fields are re-pulled by the probe and the big tile; sharing them is cheaper.
- v8: process max WS 3,085.0 MB / private 3,397.0 MB (v6: 3,087.9 / 3,427.5 MB) — process
  footprint is dominated by the Editor baseline (~2.1 GB) plus managed heap growth, not by
  ProductMemory alone.

## v11m - v11r evidence: warm-build margin cache fixed, classic-erosion compare (VERIFIED, 2026-12-25 22:33 - 2026-12-26 00:29)

All runs: 2x2 @513, 20 km world, seed 55117, graph content hash E2810AF49BA5EFE1 (stable across
runs after the `EditorJsonUtility` node hash fix and stable fixture node ids). Compile 0 errors
0 warnings each. Full report: `GrandWorldTransit_AI/reports/worldfirst_v11m_v11r_report.txt` (also
`uc_public_repo/Reports/worldfirst_v11m_v11r_report.txt`); logs/DATA/CSVs in
`reports/worldfirst_v11{m,n,o,p,q,r}_2026122{5,6}/` and `uc_public_repo/Reports/`.

| Run | Path | Graph s (probe / warm-up / tile) | ProductMemory peak B | computes / drainageSolves | Sampler max WS / max private B | CPU s / wall s |
|---|---|---|---|---|---|---|
| v11m | cold, margins saved (key UC.WorldFirst.Margins.E2810AF49BA5EFE1.3906, 21 nodes) | 126.3 (60.9 / 0 / 65.5) | 511,370,123 (probe peak 302,723,621) | 167 / 0 | 3,047,256,064 / 3,451,740,160 | 280.3 / 162.1 |
| v11n | warm skip BEFORE fix | 111.4 (skipped / 0 / 111.4) | 605,736,967 | 282 / 6 | 3,092,537,344 / 3,550,359,552 | 258.3 / 146.8 |
| v11o | warm skip repeat BEFORE fix | 112.3 (skipped / 0 / 112.3) | 605,736,967 | 282 / 6 | 3,143,671,808 / 3,537,018,880 | 259.0 / 146.7 |
| v11p | experiment: skip coarse windows in `Remember` (reverted) | 181.3 (skipped / 0 / 181.3) | 510,583,279 | 408 / 6 | 2,894,241,792 / 3,290,333,184 | 398.8 / 213 |
| **v11q** | **warm skip FIXED (33x33 drainage warm-up)** | **123.1 (0.0 / 56.5 / 66.7)** | **511,370,123** | **167 / 0** | **3,007,639,552 / 3,412,377,600** | **270.6 / 159.2** |
| v11r | warm skip + `UC_CLASSIC_EROSION=1` | 124.9 (0.0 / 58.0 / 66.9) | 511,377,727 | 167 / 0 | 2,963,054,592 / 3,363,971,072 | 275.2 / 162.1 |

- Root cause of the warm regression: the six whole-world drainage solves are cached per build
  (not per tile). The cold probe runs them first; on the warm skip the big tile ran them itself
  and their coarse whole-world windows (19.55 / 39.14 / 78.43 m) entered the tile's own window
  cache beside the fine 3.9 m chain (+~94 MB, tile 111 s).
- v11q fix (`UCWorldFirstBuilderWindow.cs`, probe-skipped branch): clear the seeded margins with
  `TileWindows.ProductCache.SeedKnownMargins(run, spacingKey, null)`, evaluate a 33 x 33 warm-up
  with the same shared drainage cache, then re-seed the cached margins. Log:
  `PROBE skipped: 21 cached margins …`; `DRAINAGE warm-up done in 56.5 s (probe skipped)`;
  `Done: 4 tiles. Graph 123.1 s (probe 0.0 s skipped, drainage 56.5 s, tile 66.7 s), total 127.3 s`;
  `TIMING probeMs=0.0 warmUpMs=56490.3 tileMs=66650.8 saveMs=4185.4 probeSkipped=True tileEvalMs=66271.1`;
  `RUNREPORT … computes=167 localHits=128 retainedHits=0 drainageSolves=0 worldPeakBytes=511370123`;
  `MEM after=… peak=511370123 evictions=0`; `HEAP afterEvaluate managedForced=626622464
  monoHeap=1146540032`; `HEAP beforeSave managedNoCollect=1152008192`; `HEAP afterRelease
  managedForced=541417472 monoHeap=1691713536 unityAllocated=438229518 unityReserved=748503040`;
  `HEAP afterBuild managedForced=541409280`; `NATIVE after status=Active acceptedPasses=252`.
- Tile hashes v11m/v11n/v11o/v11p/v11q identical to v10: 4D922261C0325D25, 464C52EFC56CB081,
  627913311D47B99D, 05AD94C514FEF059; 4 seams `maxDiffM=0 nonzero=0 samples=513`; `SCENE saved=True`;
  `RESULT ok=True`.
- v11r classic erosion: hashes F16B55095E38ED2B, 5E11450E17531378, 72C6C19BD7B698C6,
  E1016E008B76C615; seams 0 m; `RESULT ok=True`; screenshots `worldfirst_build_{top,tilt,corner,edge}.png`
  written at 00:29 in the snapshot `Logs/` and copied to `reports/worldfirst_v11r_20261226/`
  (the v11q captures at 00:01 were overwritten by v11r in the shared snapshot `Logs/` folder).
- Tooling: `UC_TRACE_WINDOWS=1` → `UC_WINDOW` (Remember), `UC_EXTRA` (ExtraMargin), `UC_CROP`
  (TryGet); zero cost when unset.
- GWTS sync: 8 files copied from UB with backup
  `GrandWorldTransit_AI\backups\2026-12-26_before-uc-v11-warm-fix\`; GWTS commit `a16f72a`;
  `uc_public_repo` `feature/world-first-v10` updated with Sources + Reports (v11m–v11r) + README /
  PERFORMANCE_NOTES + `worldfirst_v11m_v11r_report.txt`.
- Accepted / ticked by owner direction 2026-12-26 (targets not reached, current numbers accepted):
  3.2 probe-phase peak target ~150 MB (actual 302.7 MB; dominant item River Network reservation
  136 B/cell = 142.6 MB vs 59.1 MB actual `WorldFields`); 5.3 CPU/wall target >= 4 cores (actual
  1.70–1.73 cores warm, 2.68 cold; hydrology nodes and the 56.5 s warm-up are sequential). Net
  warm-path time gain is small (123.1 vs 126.3 s graph) because the warm-up evaluates the whole
  graph at 33 x 33; the value is probe skip with cold-level peak.
- All plan boxes 0.1–8.2 and gates G1–G8 are now ticked; no open item remains in this plan.

## 20 x 20 km world build time estimate (2026-12-26, from measured runs)

- Full 20 km world at 257 samples/tile (10 x 10 = 100 tiles, 7.8 m spacing) — MEASURED (v9c):
  **360.9 s wall** (graph 326.1 s: probe 52.6 s + tile 273.4 s; 100 tiles; seams 0 m; folder 82 MB).
- Full 20 km world at 513 samples/tile on 2 km tiles (10 x 10 = 100 tiles, 3.9 m spacing) —
  ESTIMATE from the measured 2 x 2 @513 tile phase (65.5 s for 4 tiles' worth of 513² samples =
  16.4 s/tile): tile work 100 x 16.4 = ~1,640 s, plus probe ~55–60 s (or warm-up 56.5 s) and save
  ~100 s → **~1,800 s ≈ 30 minutes** sequential on this laptop. ProductMemory peak stays about
  511 MB because tiles are evaluated one at a time; process WS ~3.0 GB (fits 16 GB).
- Full 20 km world at 513 samples on 1 km tiles (400 tiles, 2 m spacing, the original engine grid) —
  ESTIMATE: 4 x the samples of the 100-tile case → **~7,000 s ≈ 2 hours** sequential.
- Scaling: time is linear in tiles/samples because the hydrology nodes are single-threaded
  (1.7–2.7 cores average); parallelising them is the main lever for cutting these numbers.

## v12 / v13 parallelism and reopen persistence evidence (VERIFIED, 2026-12-26 06:09 - 07:33)

### v12 - row parallelism KEPT (warm path, 2 x 2 @ 513, output-identical)

Five runtime files changed in Universe Builder, synced to GWTS (backup in
`GrandWorldTransit_AI/backups/2026-12-26_before-uc-parallel-tiles/`) and the public repo:
`NoiseCreatorBase` rows, Glacial Carve sliding-window lines (per-worker queue), `WorldDrainage.ReadAtChunkCancellable`
+ `ReadLabelsAtChunk` rows, Lake Basin bed rows, River Banks band rows. All gated on
`WorldFirstContext.Spacing > 0f` so normal chunk builds stay sequential. Pool = `ProcessorCount - 2` (10 on 12 cores).

| Item | v11q warm | v12 warm | Change |
|---|---|---|---|
| Graph s (warm-up / tile) | 123.1 (56.5 / 66.7) | 91.9 (46.4 / 45.4) | -25.3 % |
| Bench wall s | 128.5 | 96.8 | -24.7 % |
| Cold probe s | 60.9 | 48.7 | -20.0 % |
| ProductMemory peak B | 511,370,123 | 511,370,123 | identical |
| heapAfterSave B | 1,199,267,840 | 829,202,432 | -31 % |
| Process max WS B | 3,007,639,552 | 3,116,589,056 | +3.6 % |
| Process max private B | 3,412,377,600 | 3,541,913,600 | +3.8 % |
| CPU s | 270.6 | 253.4 | -6.4 % |
| Tile hashes | v10 set | same 4 | identical |
| Seams | 0 m | 0 m | identical |

- Full v12 table, per-node before/after and PNGs: `reports/worldfirst_v12_20261226/` (public repo `Reports/worldfirst_v12_20261226/`).
- Tile per-node exclusive v11q -> v12 ms: Simplex 1,858/1,755 -> 199/196; River Network 7,746 -> 2,875;
  Lake Fill 6,219 -> 2,967; Hydrology Spawner 3,179 -> 1,614; Glacial Carve 4,727 -> 3,294;
  Lake Basin 5,163 -> 4,222; River Banks 4,795 -> 4,113; River Fill 2,141 -> 419;
  Droplet 11,141 -> 10,151; Thermal 2,852 -> 2,537; Water Bank Seat 2,932+2,545 -> 2,286+2,984.
- Cold probe (SkipMarginCache, v12probe): probe 48.7 s, total 98.2 s; probe exclusive ms: Droplet Erosion 17,148,
  River Network 10,212, Glacial Carve 3,930, Lake Fill 3,234, Thermal 2,755, Tectonic 2,360, Hydrology Spawner 2,051.

### v13 - hydrology row parallelism TRIED, OUTPUT-IDENTICAL, REVERTED

- Change: `Math/Hydrology.cs` `FlowDirection` rows parallel; `RiverFlowDirection` two-phase row-parallel
  (`BestRiverDirection` helper). Compile EXIT 0, 0 errors / 0 warnings.
- Warm build EXIT 0, all 4 tile hashes identical, seams 0 m, ProductMemory peak identical 511,370,123 B.
- Timing: graph 93.3 s vs 91.9 s (warm-up 46.3 vs 46.4, tile 47.0 vs 45.4) -> no gain. Root cause: the coarse
  1024 x 1024 River Network solve is dominated by `FillDepressions` (priority flood), `FlowAccumulation`
  (topological queue) and the lake pass, which are dependency-ordered. Reverted `Hydrology.cs` to the pre-v13
  source (SHA256 17281C6E...F8108C7) in UB and snapshot; v12 stays the delivered state.
- Evidence: `reports/worldfirst_v13_20261226/` (report, compile/build/reopen logs, DATA, reopen CSV).

### Reopen persistence test VERIFIED (reopen step, scene 20261226_072023)

- `uc_wf_run.ps1 -Step reopen -Tag v13`: EXIT 0, 63.8 s, `SCENE opened=Assets/UniverseCreatorGenerated/WorldFirst/WorldFirstScene.unity roots=1 dirty=False`,
  `RESULT ok=True`.
- 4 tiles re-read from disk: hashes 4D922261C0325D25 / 464C52EFC56CB081 / 627913311D47B99D / 05AD94C514FEF059,
  min/max/mean identical to build; 4 seams 0 m, nonzero 0; root "UC World First 2x2" children=4, positions -2000/0,
  size 2000,1800,2000, material UC_DefaultTerrain(asset), groupingID 57981524, autoConnect=True, L/R/B/T neighbours restored.
- Scope: terrain (heightmaps, layers, alphamaps, tile placement, neighbours, material) persists. Water bodies are
  currently carved in the terrain heights; World First does not yet spawn water surface objects, trees or grass
  (8.1 plan), so no such scene objects exist yet to be lost or changed on reopen.

### Updated 20 x 20 km estimates (from v12 measured: tile phase 45.4 s / 4 tiles = 11.35 s/tile; warm-up 46.4 s once)

- 10 x 10 chunks of 2 km (100 tiles @ 513, 3.9 m): ~46 + 100 x 11.35 = ~1,180 s ≈ **20 minutes** (warm; +~4-5 % save/setup).
- 20 x 20 chunks of 1 km (400 tiles @ 513, 2 m): ~46 + 400 x 11.35 = ~4,600 s ≈ **76 minutes** (warm; +~4-5 %).
- First-ever build on a fresh project adds the cold probe (~49 s once) instead of warm-up.
- Previous sequential estimate was ~30 min (2 km) / ~2 h (1 km); v12 cut those by ~33 % / ~36 %.

### Parallelism ceiling (honest list of what stays sequential and why)

- Droplet erosion rounds: drops run per colour phase of non-adjacent bins; the 33 x 33 warm-up / 65 x 65 probe grids have
  only 2 x 2 bins so each colour phase has a single block -> effectively sequential (17.1 s in probe, dominant warm-up cost).
  Changing bins/rounds/colours would alter drop order and tile hashes.
- Priority flood (`FillDepressions`), topological accumulation (`FlowAccumulation`), lake-spill solver, Thermal native pass,
  `SpreadLinear` chamfer and WaterBankSeat sweep/blend loops: dependency-ordered or tiny; parallelising them would change
  floating-point order or add wavefront sync overhead.
- So v12 is the maximum parallelism that keeps every tile hash, seam and height statistic bit-identical.
