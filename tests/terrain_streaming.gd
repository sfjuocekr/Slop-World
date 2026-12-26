# Run after dotnet build: godot-mono --headless --path . --script res://tests/terrain_streaming.gd
# Traverses 64 regions and checks the circular 6/7 load/unload policy.
extends SceneTree

var failures = 0
var world
var terrain
var player

func require(ok, message):
	if not ok:
		failures += 1
		push_error(message)

func _initialize():
	check.call_deferred()

func origin():
	return Vector2i(world.get("WorldOriginRegionX"), world.get("WorldOriginRegionZ"))

func local_center():
	return terrain.data.get_region_location(player.global_position)

func absolute_center():
	return origin() + local_center()

func loaded_circle_is_complete(radius):
	var center = local_center()
	for x in range(-radius, radius + 1):
		for z in range(-radius, radius + 1):
			if x * x + z * z <= radius * radius:
				var loc = center + Vector2i(x, z)
				if loc.x >= -16 and loc.x <= 15 and loc.y >= -16 and loc.y <= 15:
					if not terrain.data.has_region(loc):
						return false
	return true

func safety_grid_is_complete():
	var center = local_center()
	for x in range(-1, 2):
		for z in range(-1, 2):
			if not terrain.data.has_region(center + Vector2i(x, z)):
				return false
	return true

func move_to(absolute_region):
	var local = absolute_region - origin()
	player.global_position = Vector3(local.x * 2048.0 + 1024, 500, local.y * 2048.0 + 1024)
	for frame in range(3000):
		await create_timer(0.01).timeout
		if not world.get("IsGeneratingRegions") and absolute_center() == absolute_region and safety_grid_is_complete():
			await physics_frame
			return true
	require(false, "Streaming timed out for " + str(absolute_region))
	return false

func check():
	world = load("res://scenes/WorldGeneratorCS.tscn").instantiate()
	world.set("RegionGridSize", 3)
	world.set("RegionDistance", 4.0)
	world.set("UnloadGraceSeconds", 0.0)
	root.add_child(world)
	current_scene = world
	terrain = world.get_node("Terrain3D")
	await create_timer(2).timeout
	player = world.get_node("Player")
	var enemy = world.get_node("Enemy")
	player.set_physics_process(false)
	enemy.set_physics_process(false)
	var start_maps = [
		terrain.data.get_region(Vector2i.ZERO).height_map.get_data(),
		terrain.data.get_region(Vector2i.ZERO).control_map.get_data(),
		terrain.data.get_region(Vector2i.ZERO).color_map.get_data()
	]

	for step in range(65):
		var target = Vector2i(step, 0)
		if await move_to(target):
			var local_center = local_center()
			for x in range(-1, 2):
				for z in range(-1, 2):
					require(terrain.data.has_region(local_center + Vector2i(x, z)), "Missing configured safety region at " + str(target))
			var center = local_center()
			for value in terrain.data.region_locations:
				var delta = value - center
				require(delta.length() <= 6.01, "Region remained beyond directional load range at " + str(target) + ": " + str(value))
			if step % 8 == 0:
				print("CHECK traversed=", step, " world=", target, " origin=", origin(), " active=", terrain.data.get_region_count())

	await move_to(Vector2i(56, 0))
	var cached_local = Vector2i(56, 0) - origin()
	var edited_region = terrain.data.get_region(cached_local)
	var edited_height = edited_region.height_map.duplicate()
	var edited_control = edited_region.control_map.duplicate()
	var edited_color = edited_region.color_map.duplicate()
	edited_height.set_pixel(128, 128, Color(321.25, 0, 0, 1))
	edited_control.set_pixel(128, 128, Color(0.25, 0.5, 0.75, 1))
	edited_color.set_pixel(128, 128, Color(0.9, 0.2, 0.1, 0.8))
	edited_region.set_map(0, edited_height)
	edited_region.set_map(1, edited_control)
	edited_region.set_map(2, edited_color)
	edited_region.calc_height_range()
	edited_region.modified = true
	await move_to(Vector2i(48, 0))
	await move_to(Vector2i(56, 0))
	cached_local = Vector2i(56, 0) - origin()
	var revisited = terrain.data.get_region(cached_local)
	require(revisited.height_map.get_data() == edited_height.get_data(), "Cached height edit was lost after unload and revisit")
	require(revisited.control_map.get_data() == edited_control.get_data(), "Cached control edit was lost after unload and revisit")
	require(revisited.color_map.get_data() == edited_color.get_data(), "Cached color edit was lost after unload and revisit")
	print("CHECK edited full region revisited at world (56, 0)")

	await move_to(Vector2i.ZERO)
	var restored = terrain.data.get_region(local_center())
	require(restored.height_map.get_data() == start_maps[0], "Return to start changed authored height map")
	require(restored.control_map.get_data() == start_maps[1], "Return to start changed authored control map")
	require(restored.color_map.get_data() == start_maps[2], "Return to start changed authored color map")
	print("CHECK RESULT failures=", failures)
	await create_timer(1).timeout
	quit(failures)
