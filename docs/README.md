# Flat Earth Terrain Prototype

## Goal

Start a clean Godot project that tests large, continuous terrain generation with the Terrain3D addon. The world is an intentionally flat plane that the player can traverse in any direction. Terrain is generated from deterministic noise sampled in world coordinates, so moving or regenerating the view does not change the landscape.

This is a small terrain experiment. Biomes, water simulation, vegetation, and detailed landform systems can come later.

## Current prototype

Each Terrain3D region covers 2048 × 2048 metres and stores 256 × 256 samples, so vertex spacing is 8 metres. The initial safety grid is 3 × 3 by default. A forward cone can load more regions up to the configured distance, with a grace period before unloading regions that leave the desired set. Terrain3D's local map is 32 × 32 regions; the world generator rebases that window as the player travels.

Terrain3D region boundaries lie on multiples of the region size, so region `(0, 0)` occupies world X/Z from 0 to 2048 rather than being centered on the world origin. Region coordinates are derived by flooring world position divided by region size, including at negative positions.

## Noise and resolution

Heightmaps use deterministic FastNoiseLite noise sampled in absolute world X/Z coordinates. `WorldSeed`, `HeightNoiseFrequency`, and `NoiseAmplitudeMeters` control newly generated heights. Frequency is the noise input scale per metre; lower values make broader terrain features. The generator samples at 8-metre intervals to fill Terrain3D's 256 × 256 height map. Each worker job uses its own configured FastNoiseLite instance.

`SurfaceNoiseFrequency` controls a separate FastNoiseLite resource used to make the procedural albedo and normal material textures. Their `textureSize` value of 512 is the resolution of those repeating surface textures. It does not set the Terrain3D heightmap resolution or affect the height noise.

The Generate Regions inspector button clears the active regions and regenerates the configured square using the current seed and height settings. At runtime, saved starting regions are reused as authored snapshots; changing generation settings does not rewrite those saved maps. Regions generated outside that starting area use the current settings and are cached by world coordinate, seed, amplitude, and height frequency.

## Existing prototype reference

`source/WorldGenerator.cs` owns region generation, caching, streaming, rebasing, terrain material setup, and navigation notifications. Height generation runs on worker tasks using independent FastNoiseLite instances; Terrain3D region resources and `UpdateMaps` calls stay on the main thread. Full map updates are split into Height, Control, and Color passes across frames.

Keep generation responsibilities simple: choose region coordinates, sample heights, import region data, and make the result visible. Avoid coupling the first prototype to the older reference project's soil, hydrology, voxel, or simulation systems.

## Initial acceptance checks

- Generated regions use 256 × 256 maps with 8 m vertex spacing and cover 2048 m each.
- Neighboring regions use absolute coordinates and have no noise discontinuity at borders.
- The same seed and generation settings reproduce the same generated heights.
- Streaming keeps the configured safety grid and loads the forward region set as the camera moves.
- Changing the height frequency changes terrain feature scale; changing surface frequency changes material texture detail.

## Terrain3D references

- [Introduction](https://terrain3d.readthedocs.io/en/latest/docs/introduction.html)
- [API index](https://terrain3d.readthedocs.io/en/latest/api/index.html) — includes `Terrain3D`, `Terrain3DData`, and related classes. Match API details to the installed addon version; the documentation pages may show different versions.
