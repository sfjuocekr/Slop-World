# Flat Earth Terrain Prototype

## Goal

Start a clean Godot project that tests large, continuous terrain generation with the Terrain3D addon. The world is an intentionally flat plane that the player can traverse in any direction. Terrain is generated from deterministic noise sampled in world coordinates, so moving or regenerating the view does not change the landscape.

This is a small terrain experiment. Biomes, water simulation, vegetation, and detailed landform systems can come later.

## First milestone

Generate and display a 3 × 3 grid of Terrain3D regions. Each region is 2048 × 2048 metres, for a visible 6144 × 6144 metre window. Use region coordinates `(-1..1, -1..1)`; Terrain3D region boundaries lie on multiples of the region size, so region `(0, 0)` occupies world X/Z from 0 to 2048 rather than being centered on the world origin. Use floor division when converting negative world positions to region coordinates.

Terrain3D regions can be configured from 64 m to 2048 m. Region coordinates are integer grid coordinates derived by flooring world position divided by region size. Terrain3D only allocates data for regions that are created; empty space between allocated regions has configurable background behavior. Its clipmap mesh provides camera-centered level of detail. The addon documents a limit of 1024 regions, so this first grid is comfortably within it.

## Noise and continuity

Use one fixed world seed and sample noise using absolute X/Z world coordinates, not coordinates local to each region. Adjacent regions must use the same coordinate convention and noise settings so heights line up at their borders. Support negative coordinates. Keep the first height range modest so the world reads as broadly flat, with gentle variation that is easy to inspect.

The initial target is a fixed 3 × 3 window. It demonstrates the terrain field, not infinite traversal by itself. Treat it as a stepping stone to a moving window: when the player approaches an outer edge, generate the next region row or column and release distant regions. Preserve deterministic overlap when that streaming step is added.

## Existing prototype reference

`source/WorldGenerator.cs` demonstrates the basic approach: create a Terrain3D node, configure its material and assets, generate a 2048 × 2048 single-channel floating-point height image using `FastNoiseLite`, then import it into Terrain3D with a chosen height range. It currently sets a 1024 m region size and imports one image at an offset, sampling image-local coordinates. That does not establish a correct one-image-per-2048 m-region mapping. Set the intended region size explicitly and verify the installed addon's `Terrain3DData.ImportImages` dimensions and placement behavior before implementing the nine-region import. Sample every region from absolute world X/Z coordinates with one seed; do not restart noise at each region edge.

Keep generation responsibilities simple: choose region coordinates, sample heights, import region data, and make the result visible. Avoid coupling the first prototype to the older reference project's soil, hydrology, voxel, or simulation systems.

## Initial acceptance checks

- Nine regions appear as a centered 3 × 3 grid, each 2048 m square.
- The player can move across the full grid without visible gaps or height jumps at region borders.
- Rebuilding the same seed produces the same heights.
- Negative-coordinate regions generate consistently with positive-coordinate regions.
- Changing the seed changes the terrain while preserving continuity.

## Terrain3D references

- [Introduction](https://terrain3d.readthedocs.io/en/latest/docs/introduction.html)
- [API index](https://terrain3d.readthedocs.io/en/latest/api/index.html) — includes `Terrain3D`, `Terrain3DData`, and related classes. Match API details to the installed addon version; the documentation pages may show different versions.
