# Run after build: xvfb-run -a godot-mono --path . --rendering-method gl_compatibility --script res://tests/terrain_selective_updates.gd
extends SceneTree

var failures = 0
var world
var terrain
var player
var gpu_checks = 0

func require(ok, message):
	if not ok:
		failures += 1
		push_error(message)

func _initialize():
	check.call_deferred()

func origin():
	return Vector2i(world.get("WorldOriginRegionX"), world.get("WorldOriginRegionZ"))

func maps(region):
	return [region.height_map.get_data(), region.control_map.get_data(), region.color_map.get_data()]

func settle(target):
	for iteration in range(3000):
		await create_timer(0.01).timeout
		var center = terrain.data.get_region_location(player.global_position)
		if not world.get("IsGeneratingRegions") and origin() + center == target and terrain.data.has_region(center):
			await physics_frame
			return
	require(false, "Streaming timeout at " + str(target))

func move_to(target):
	var local = target - origin()
	player.global_position = Vector3(local.x * 2048.0 + 1024, 500, local.y * 2048.0 + 1024)
	await settle(target)

func check_gpu():
	if DisplayServer.get_name() == "headless":
		return
	await RenderingServer.frame_post_draw
	var rids = [terrain.data.get_height_maps_rid(), terrain.data.get_control_maps_rid(), terrain.data.get_color_maps_rid()]
	for location in terrain.data.region_locations:
		var region = terrain.data.get_region(location)
		var cpu = [region.height_map, region.control_map, region.color_map]
		var layer = terrain.data.get_region_id(location)
		for map_type in range(3):
			var image = RenderingServer.texture_2d_layer_get(rids[map_type], layer)
			require(image != null, "Missing GPU layer " + str(location))
			if image == null:
				continue
			for pixel in [Vector2i(16, 16), Vector2i(64, 64), Vector2i(128, 128)]:
				var actual = image.get_pixelv(pixel)
				var expected = cpu[map_type].get_pixelv(pixel)
				if map_type == 2:
					require(abs(actual.r - expected.r) < 0.02 and abs(actual.g - expected.g) < 0.02 and abs(actual.b - expected.b) < 0.02, "GPU color mismatch " + str(location))
				else:
					require(is_equal_approx(actual.r, expected.r), "GPU map mismatch type=" + str(map_type) + " region=" + str(location))
				gpu_checks += 1

func check():
	world = load("res://scenes/WorldGeneratorCS.tscn").instantiate()
	world.set("LoadDistance", 2)
	world.set("UnloadDistance", 3)
	world.set("LogGenerationTimings", false)
	root.add_child(world)
	current_scene = world
	terrain = world.get_node("Terrain3D")
	player = world.get_node("Player")
	await create_timer(2).timeout
	await settle(Vector2i.ZERO)
	player.set_physics_process(false)
	world.get_node("Enemy").set_physics_process(false)
	await check_gpu()
	var region = terrain.data.get_region(Vector2i.ZERO)
	var untouched = maps(terrain.data.get_region(Vector2i(1, 0)))
	region.height_map.set_pixel(16, 16, Color(321.25, 0, 0))
	region.control_map.set_pixel(16, 16, Color(0, 0, 0))
	region.color_map.set_pixel(16, 16, Color(0.9, 0.2, 0.1, 0.8))
	region.edited = true
	require(world.call("FlushTerrainEdits"), "Edit flush was not accepted")
	while world.get("IsGeneratingRegions"):
		await process_frame
	require(not region.edited, "Edited flag remained set")
	require(region.modified, "Edit not marked modified")
	require(region.height_range.y >= 321.25, "Height range not recalculated")
	require(maps(terrain.data.get_region(Vector2i(1, 0))) == untouched, "Untouched region changed")
	var edited_maps = maps(region)
	await check_gpu()
	for target in [Vector2i(8, 0), Vector2i(24, 0), Vector2i(0, 0)]:
		await move_to(target)
		await check_gpu()
	region = terrain.data.get_region(-origin())
	require(maps(region) == edited_maps, "Edited maps lost after streaming and rebase")
	print("SELECTIVE RESULT failures=", failures, " GPU samples=", gpu_checks)
	quit(failures)
