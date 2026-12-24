# Universe Creator (UC) — Terrain World Engine (source only)

Universe Creator is a procedural world-building toolkit for Unity (Unity 6 / URP) by Phoenix22-4:
a node-graph terrain engine covering tectonics, noise, glacial carving, droplet & thermal
erosion, hydrology, rivers/lakes, climate, biomes and terrain splatting, plus lighting,
weather and astronomy nodes.

This public repository contains the **scripts and code only** (C# runtime/editor sources,
shaders, HLSL, graph templates, the native thermal-erosion source). The 600 MB of sample
content (photogrammetry surfaces, trees, shrubs, rocks, grass) is **not** included.

## Layout
- `Assets/UniverseCreator/Core/Runtime` — runtime nodes, terrain ChunkManager, hydrology, erosion, biome/climate, lighting, weather
- `Assets/UniverseCreator/Core/Editor` — inspectors, windows, diagnostics/self-tests
- `Assets/UniverseCreator/Core/Editor/Native~` — native thermal erosion (C++ source + built DLLs)
- `Assets/UniverseCreator/Shaders` — terrain, water, sky, vegetation shaders (URP)
- `Assets/UniverseCreator/Graphs` — node-graph templates (terrain, lighting, texture, vegetation)
- `Assets/UniverseCreator/Resources` — star catalogue data used by the astronomy nodes
- `Assets/UniverseCreator/Documentation.md`, `Manual.html` — documentation

## Performance focus
The terrain build is evaluated per chunk (`ChunkManager`) through the node graph. Open work in this
repository: profiling and improving the core/pipeline so a 20 x 20 km world (400 chunks x 513 samples)
builds in minutes instead of hours (see `PERFORMANCE_NOTES.md`).

## License
© Phoenix22-4. All rights reserved. Published for review and development collaboration.
