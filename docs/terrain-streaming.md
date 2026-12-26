# Terrain streaming and world coordinates

One Terrain3D node provides a movable window onto the procedural world. Its local region coordinates stay within `-16..15`. Before the requested grid reaches that boundary, or the player moves eight regions from the local origin, the generator rebases the world by whole regions.

`WorldOriginRegionX` and `WorldOriginRegionZ` record the absolute region represented by local `(0,0)`. An absolute region is the origin plus its local region coordinate. Each region occupies 2048 metres; the existing 256×256 maps use 8-metre vertex spacing. Height generation uses absolute coordinates, with eight worker jobs per batch. A rebase waits until the current batch request completes.

On rebasing, overlapping height, control, and color maps are retained at their new local coordinates. Regions that fall outside the local map are deactivated. The player, enemy, camera, and other scene spatial branches move by the same displacement, while Terrain3D remains at the origin. Navigation from the old coordinates is discarded and a new asynchronous bake is requested.

The saved starting regions are kept as immutable snapshots and restored when revisited. Runtime generation never saves rebased local coordinates into `terrain_data`. Procedural regions outside the starting area are regenerated deterministically after eviction. Runtime terrain edits outside the saved starting area are not persisted by this prototype. Keep the seed and amplitude unchanged during a play session. Numeric coordinates remain finite even though there is no designed world edge.

Runtime always keeps the configured `RegionGridSize` window around the player loaded. Beyond that safety window, one `RegionDistance` setting extends a forward cone up to the slider distance, capped by Terrain3D's local map boundary. No distance based regions are added behind the camera. Regions outside the desired set are marked for unload and removed only after `UnloadGraceSeconds` passes without becoming desired again. The plan is checked as the camera moves or turns.

## Verification

Build the project, then run:

```sh
dotnet build flat_earth_simulator.csproj --no-restore
godot-mono --headless --path . --script res://tests/terrain_streaming.gd
```

The traversal check moves 64 regions in one direction, checks the circular load radius of 6 and unload radius of 7, and verifies that cached height, control, and color edits survive a revisit. It changes runtime memory only. Headless checks cannot verify GPU texture-array contents or predict rendering frame times.

## Updating edited maps

Adding, removing, restoring, or rebasing regions requires a full `UpdateMaps()` rebuild: the region-to-texture-layer mapping can change. Marking only newly added regions `Edited` cannot repair the other layers' indices.

For edits to already loaded regions, modify their maps, set `region.Edited = true`, then call `WorldGenerator.FlushTerrainEdits()`. The call is accepted immediately; it uploads Height, Control, and Color in separate frames and clears the flags after all three passes finish. `Modified` is a separate persistence flag; it is not the selective upload flag. Keep generation settings unchanged during a world session.

Full rebuilds after generation, restore, removal, or rebase use the same three map passes across separate frames. The terrain can therefore show map types from adjacent update frames during a rebuild, and collision/navigation updates wait until the full sequence is complete.
