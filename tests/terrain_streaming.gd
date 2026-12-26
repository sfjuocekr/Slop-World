# Run after dotnet build: godot-mono --headless --path . --script res://tests/terrain_streaming.gd
# Uses the saved terrain at (0,0); all generation and rebase changes stay in memory.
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
func move_to(absolute_region):
	var local = absolute_region - origin()
	player.global_position = Vector3(local.x * 2048.0 + 1024, 500, local.y * 2048.0 + 1024)
	for frame in range(1000):
		await create_timer(0.01).timeout
		var loc = terrain.data.get_region_location(player.global_position)
		var ready = not world.get("IsGeneratingRegions")
		for x in range(-1,2):
			for z in range(-1,2):
				ready = ready and terrain.data.has_region(loc + Vector2i(x,z))
		if ready:
			await physics_frame
			return
	require(false, "Streaming timed out for " + str(absolute_region))
func maps_at(local):
	var r = terrain.data.get_region(local)
	return [r.height_map.get_data(), r.control_map.get_data(), r.color_map.get_data()]
func check():
	world = load("res://scenes/WorldGeneratorCS.tscn").instantiate()
	world.set("RegionGridSize", 3)
	root.add_child(world)
	current_scene = world
	terrain = world.get_node("Terrain3D")
	await create_timer(2).timeout
	player = world.get_node("Player")
	var enemy = world.get_node("Enemy")
	player.set_physics_process(false)
	enemy.set_physics_process(false)
	var saved = maps_at(Vector2i.ZERO)
	await move_to(Vector2i(7,0))
	var overlap = maps_at(Vector2i(8,0))
	var relative = enemy.global_position - player.global_position
	# Move to the next region manually to isolate the rebase translation.
	player.global_position.x += 2048
	relative = enemy.global_position - player.global_position
	await move_to(Vector2i(8,0))
	require(origin() == Vector2i(8,0), "Origin was not rebased")
	require(maps_at(Vector2i.ZERO) == overlap, "Rebase changed overlap height/color/control maps")
	require((enemy.global_position - player.global_position).is_equal_approx(relative), "Actor relative position changed")
	for target in [Vector2i(17,0),Vector2i(36,36),Vector2i(-35,-35),Vector2i(80,-80),Vector2i(0,0)]:
		await move_to(target)
		var local = terrain.data.get_region_location(player.global_position)
		require(origin()+local == target, "Wrong absolute world region")
		require(terrain.data.get_region_count() <= 1024, "Unbounded active region count")
		for value in terrain.data.region_locations:
			require(value.x >= -16 and value.x <= 15 and value.y >= -16 and value.y <= 15, "Invalid region coordinate")
		for step in range(5):
			await physics_frame
		var ground = terrain.data.get_height(player.global_position)
		var above = Vector3(player.global_position.x, ground + 20, player.global_position.z)
		var below = above - Vector3(0,40,0)
		var hit = player.get_world_3d().direct_space_state.intersect_ray(PhysicsRayQueryParameters3D.create(above, below, 1))
		require(not hit.is_empty(), "Missing terrain collision after rebase at " + str(target))
		if not hit.is_empty():
			require(abs(hit.position.y - ground) < 0.1, "Collision height changed at rebase")
		print("CHECK boundary destination=",target," origin=",origin()," active=",terrain.data.get_region_count())
	require(maps_at(Vector2i.ZERO) == saved, "Returning to start lost authored maps")
	await move_to(Vector2i(17,0))
	var first = maps_at(Vector2i.ZERO)
	await move_to(Vector2i(-40,0))
	await move_to(Vector2i(17,0))
	require(maps_at(Vector2i.ZERO) == first, "Regenerated world region changed after eviction")
	# Exercise the maximum window and its even-sized bounds (-16..15).
	if "--wide" in OS.get_cmdline_user_args():
		world.set("RegionGridSize", 32)
		await move_to(Vector2i.ZERO)
		# Wait for the complete 1024-region request, beyond move_to's nearby check.
		while world.get("IsGeneratingRegions"):
			await create_timer(0.01).timeout
		require(terrain.data.get_region_count() == 1024, "Full window is incomplete")
		await move_to(Vector2i(1,0))
		while world.get("IsGeneratingRegions"):
			await create_timer(0.01).timeout
		require(origin() == Vector2i(1,0), "Full window did not rebase before clipping")
		require(terrain.data.get_region_count() == 1024, "Full window has gaps or aliases after rebase")
		print("CHECK 32x32 window: ", terrain.data.get_region_count(), " active regions")
	print("CHECK RESULT failures=", failures)
	await create_timer(1).timeout
	quit(failures)
