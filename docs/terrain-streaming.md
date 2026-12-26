# Terrain streaming and world coordinates

One Terrain3D node provides a movable window onto the procedural world. Its local region coordinates stay within `-16..15`. Before the requested grid reaches that boundary, or the player moves eight regions from the local origin, the generator rebases the world by whole regions.

`WorldOriginRegionX` and `WorldOriginRegionZ` record the absolute region represented by local `(0,0)`. An absolute region is the origin plus its local region coordinate. Each region occupies 2048 metres; the existing 256×256 maps use 8-metre vertex spacing. Height generation uses absolute coordinates, with eight worker jobs per batch. A rebase waits until the current batch request completes.

On rebasing, overlapping height, control, and color maps are retained at their new local coordinates. Regions that fall outside the local map are deactivated. The player, enemy, camera, and other scene spatial branches move by the same displacement, while Terrain3D remains at the origin. Navigation from the old coordinates is discarded and a new asynchronous bake is requested.

The saved starting regions are kept as immutable snapshots and restored when revisited. Runtime generation never saves rebased local coordinates into `terrain_data`. Procedural regions outside the starting area are regenerated deterministically after eviction. Runtime terrain edits outside the saved starting area are not persisted by this prototype. Keep the seed and amplitude unchanged during a play session. Numeric coordinates remain finite even though there is no designed world edge.

## Verification

Build the project, then run:

```sh
dotnet build flat_earth_simulator.csproj --no-restore
godot-mono --headless --path . --script res://tests/terrain_streaming.gd
```

Add `-- --wide` to exercise a full 32×32 window moving by one region. The check uses the saved starting terrain and changes only runtime memory. It crosses positive, negative, and diagonal boundaries; compares retained and restored maps; checks actor offsets, collision rays, and repeatable regeneration; and checks that all active local regions remain in bounds. These are headless checks, not a visual or frame-time benchmark.
