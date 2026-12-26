# World First — water surfaces, trees and grass (plan only, 2026-12-26)

Status: plan only, not implemented. Separate zip/pass. Source of truth: `Universe Builder` (UB);
mirror to GWTS `Docs/` and `uc_public_repo/Reports/`.

## Current state (VERIFIED)

- Build World First (`Window > Universe Creator > Build World First`) evaluates the terrain graph
  once and writes 4 (2x2) / 400 (20x20) Unity terrains (`Terrain_x_z.asset`) plus
  `WorldFirstScene.unity`. The graph already produces the water data: Ocean Level, Water Mask,
  Hydrology Spawner, Lake Fill, Lake Basin, River Network, River Fill, Water Bank Seat (see
  `WorldDrainage` cache: flat/guard solve, lake solves, river solve, `WorldFields`,
  `ChannelGraphPublication`).
- The graph has scatter/vegetation nodes: `TreeScatterNode`, `ShrubScatterNode`,
  `RockScatterNode`, `GrassDetailScatterNode`, `UnderwaterScatterNode`, `DebrisScatterNode`,
  `ScatterNodeBase`, `VegetationHabitatNode`, `VegetationRegionMaskNode`, `SpeciesAssignment`,
  `GrassOutputNode`. They are not wired into `GrandWorld_Terrain` and not consumed by Build World
  First yet; no water mesh, tree instance or grass detail is saved by the build.

## 1. Water surfaces (ocean + lakes + rivers)

Goal: a sea-level ocean plane and per-lake water surfaces in the saved scene, fed by the graph's
water data, without touching terrain heights (hashes stay identical).

1. Graph outputs: add a `WaterSurfaceOutputNode` (new node under `Nodes/Outputs`) that reads the
   water mask / ocean level / lake solve results already in the shared drainage cache and publishes
   for the whole world: ocean level (world Y = sea level), `lakeBodies[]` (id, cell rect, surface
   metres, membership mask, area), river polylines with half-width/depth (from
   `ChannelGraphPublication`).
2. Builder: in `SaveTiles`/`SaveScene`, after terrain save, write `Assets/UniverseCreatorGenerated/
   WorldFirst/<stamp>/Water/`:
   - `OceanSurface.asset` — a quad/mesh grid at sea level covering the world (tileable, 1 km cells,
     same material as the fixture's water), parented to the world root.
   - `Lake_x_z.asset` — one mesh per lake body (ear-clipped or marching-squares polygon of the
     body's wet mask at the solve resolution, Y = surface metres), tagged with body id.
   - `RiverRibbons.asset` — per-channel ribbon meshes from the published polylines (UV along the
     channel, width = halfW*2), one mesh per reach group, for narrow streams the ribbon sits in the
     carved trench.
3. Scene: instantiate them under `WorldFirst/Water`, keep them as saved assets; `UCWaterSystemManager`
   stays on the fixture root with `WaterSource = Both`.
4. Validation: terrain tile hashes unchanged, seams still 0 m, scene size reported, lake count and
   area match the graph's Lake Basin/Hydrology counts, `waterMask` sample check (spot heights
   below surface are wet).

## 2. Trees

Goal: tree instances placed from the graph's scatter rules on the saved terrains.

1. Graph: wire `VegetationHabitatNode` + `TreeScatterNode` (and optionally `ShrubScatterNode`,
   `RockScatterNode`) in `GrandWorld_Terrain`, driven by slope/altitude/moisture/temperature/biome
   outputs that already exist in the graph. Keep the scatter node's per-cell seed = graph content
   hash + world position so cold/warm builds match.
2. Output: extend `TreeScatterNode` (or add `WorldFirstScatterOutputNode`) to publish a world
   `ScatterField`: per-cell instance list (position metres, yaw, scale, species id, prototype index).
3. Builder: write `Assets/UniverseCreatorGenerated/WorldFirst/<stamp>/Vegetation/` —
   `TreePrototypes.asset` (prototype list: prefab + biome tint), `TreeInstances_x_z.asset` (binary
   arrays), then `TerrainData.treeInstances` per tile via `SetTreeInstances(instances, true)` before
   saving. Instance count per tile reported in the build log.
4. Prototypes: reuse UB content (the public repo excludes the 600 MB content; the real build uses
   the UB project's own tree prefabs, no third-party ripped assets).
5. Validation: tree count per tile, no trees on water (waterMask), no trees above treeline,
   deterministic hashes, seams 0 m, reopen test shows trees.

## 3. Grass and ground cover

Goal: grass detail / ground cover on the saved terrains.

1. Graph: `GrassDetailScatterNode` (density, height, width, colour, health from biome/slope/
   moisture) + `GrassOutputNode` → world `GrassField` (per-cell detail density map + prototype
   index).
2. Builder: write `Details.asset` with grass/detail prototypes and fill each tile's
   `TerrainData.SetDetailLayer(0, 0, 0, densityMap)` (or `DetailPrototypes` + `SetDetailScatter`
   where the mesh is too big for heightmap details); for distant tiles use a `GrassOutputNode`
   instanced-mesh chunk instead of heightmap details.
3. Budget: 20 km world — grass only within a configurable radius band (e.g. 1 km around the
   observer or per-tile cap) and per-tile density capped so a 400-tile build stays within the
   memory budget; report instance count and bytes per tile.
4. Validation: detail count per tile, no grass on roads/water/steep rock, seams 0 m, reopen test.

## 4. Order and tests (after Phases 3-8 are closed)

1. Water representative nodes + `WaterSurfaceOutputNode`; build 2x2 @513; check hashes unchanged,
   ocean/lake/river counts, screenshot.
2. Trees: scatter nodes wired; build 2x2; reopen; screenshot; instance counts.
3. Grass: detail output; build 2x2; reopen; screenshot; memory.
4. Full 10x10 @257 (400 tiles) once 2x2 passes; measure wall, peak, scene size.
5. APK test from the character stage onward (per `GAME_BUILD_MASTER_PLAN.md`).

## Open questions

- Water mesh detail: marching-squares polygons vs. river ribbons only for rivers narrower than a cell.
- Whether tree prototypes are prefabs (TerrainData treeInstances) or GPU instanced meshes per tile
  (better for the 20 km world); start with TerrainData treeInstances for 2x2, revisit for 400 tiles.
- Grass: TerrainData detail layer vs. instanced mesh chunks (decide at 400-tile test).
