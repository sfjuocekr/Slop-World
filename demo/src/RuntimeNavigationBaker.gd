extends Node

signal bake_finished

@export var enabled: bool = true : set = set_enabled
@export var enter_cost: float = 0.0 : set = set_enter_cost
@export var travel_cost: float = 1.0 : set = set_travel_cost
@export_flags_3d_navigation var navigation_layers: int = 1 : set = set_navigation_layers
@export var template: NavigationMesh : set = set_template
@export var terrain: Terrain3D
@export var player: Node3D
@export var mesh_size := Vector3(256, 512, 256)
@export var min_rebake_distance: float = 64.0
@export var bake_cooldown: float = 1.0
@export_group("Debug")
@export var log_timing: bool = false

var _scene_geometry: NavigationMeshSourceGeometryData3D
var _current_center := Vector3(INF,INF,INF)

var _bake_task_id: int = -1
var _bake_task_timer: float = 0.0
var _bake_cooldown_timer: float = 0.0
var _nav_region: NavigationRegion3D
var _revision: int = 0
var _pending_rebake: bool = false


func _ready():
	_nav_region = NavigationRegion3D.new()
	_nav_region.navigation_layers = navigation_layers
	_nav_region.enabled = enabled
	_nav_region.enter_cost = enter_cost
	_nav_region.travel_cost = travel_cost
	
	# Enabling edge connections comes with a performance penalty that causes hitches whenever
	# the nav mesh is updated. The navigation server has to compare each edge, and it does this on
	# the main thread.
	_nav_region.use_edge_connections = false
	
	add_child(_nav_region)
	
	_update_map_cell_size()
	
	# If you're using ProtonScatter, you will want to delay this next call until after all
	# your scatter nodes have finished setting up. Here, we just defer one frame so that nodes
	# after this one in the tree get set up first
	parse_scene.call_deferred()


func set_enabled(p_value: bool) -> void:
	enabled = p_value
	if _nav_region:
		_nav_region.enabled = enabled
	set_process(enabled and template)


func set_enter_cost(p_value: bool) -> void:
	enter_cost = p_value
	if _nav_region:
		_nav_region.enter_cost = enter_cost


func set_travel_cost(p_value: bool) -> void:
	travel_cost = p_value
	if _nav_region:
		_nav_region.travel_cost = travel_cost


func set_navigation_layers(p_value: int) -> void:
	navigation_layers = p_value
	if _nav_region:
		_nav_region.navigation_layers = navigation_layers


func set_template(p_value: NavigationMesh) -> void:
	template = p_value
	set_process(enabled and template)
	_update_map_cell_size()


func parse_scene() -> void:
	_scene_geometry = NavigationMeshSourceGeometryData3D.new()
	NavigationServer3D.parse_source_geometry_data(template, _scene_geometry, self)


func _update_map_cell_size() -> void:
	if get_viewport() and template:
		var map := get_viewport().find_world_3d().navigation_map
		NavigationServer3D.map_set_cell_size(map, template.cell_size)
		NavigationServer3D.map_set_cell_height(map, template.cell_height)


func _process(p_delta: float) -> void:
	if _bake_task_id != -1:
		_bake_task_timer += p_delta
	
	if not player or _bake_task_id != -1:
		return
	
	if _bake_cooldown_timer > 0.0:
		_bake_cooldown_timer -= p_delta
		return
	
	var track_pos := player.global_position
	if player is CharacterBody3D:
		# Center on where the player is likely _going to be_:
		track_pos += player.velocity * bake_cooldown
	
	if _pending_rebake or track_pos.distance_squared_to(_current_center) >= min_rebake_distance * min_rebake_distance:
		_pending_rebake = false
		_current_center = track_pos
		_rebake(_current_center)


func _rebake(p_center: Vector3) -> void:
	assert(template != null)
	# Defer one frame so Terrain3D has applied the just-updated region maps.
	_bake_task_id = -2
	_bake_task_timer = 0.0
	_bake_cooldown_timer = bake_cooldown
	_start_bake.call_deferred(p_center, _revision)


func request_rebake() -> void:
	_revision += 1
	_pending_rebake = true
	_bake_cooldown_timer = 0.0


func on_world_rebased() -> void:
	# Any running worker owns an immutable snapshot in the previous coordinates.
	# Drop its result and queue a replacement after it finishes.
	request_rebake()
	_current_center = Vector3(INF, INF, INF)
	_nav_region.navigation_mesh = null
	parse_scene()


func connect_terrain_updates() -> void:
	if terrain and terrain.get_parent().has_signal("terrain_regions_changed"):
		var callback := Callable(self, "request_rebake")
		if not terrain.get_parent().is_connected("terrain_regions_changed", callback):
			terrain.get_parent().connect("terrain_regions_changed", callback)


func _start_bake(p_center: Vector3, revision: int) -> void:
	if revision != _revision or not enabled:
		_bake_finished(null, revision)
		return
	var nav_mesh: NavigationMesh = template.duplicate()
	nav_mesh.filter_baking_aabb = AABB(-mesh_size * 0.5, mesh_size)
	nav_mesh.filter_baking_aabb_offset = p_center
	var source_geometry: NavigationMeshSourceGeometryData3D
	source_geometry = _scene_geometry.duplicate()
	
	if terrain:
		var aabb: AABB = nav_mesh.filter_baking_aabb
		aabb.position += nav_mesh.filter_baking_aabb_offset
		var faces: PackedVector3Array = terrain.generate_nav_mesh_source_geometry(aabb, false)
		if not faces.is_empty():
			source_geometry.add_faces(faces, Transform3D.IDENTITY)
	
	if not source_geometry.has_data():
		_bake_finished(null, revision)
		return

	_bake_task_id = WorkerThreadPool.add_task(
		_task_bake.bind(nav_mesh, source_geometry, revision),
		false,
		"RuntimeNavigationBake"
	)


func _task_bake(nav_mesh: NavigationMesh, source_geometry: NavigationMeshSourceGeometryData3D, revision: int) -> void:
	NavigationServer3D.bake_from_source_geometry_data(nav_mesh, source_geometry)
	_bake_finished.call_deferred(nav_mesh, revision)


func _bake_finished(p_nav_mesh: NavigationMesh, revision: int) -> void:
	if _bake_task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(_bake_task_id)
	if log_timing:
		print("Navigation bake took ", _bake_task_timer, "s")
	
	_bake_task_timer = 0.0
	_bake_task_id = -1
	
	if revision != _revision:
		_pending_rebake = true
		return
	_nav_region.navigation_mesh = p_nav_mesh
	
	bake_finished.emit()
	assert(!NavigationServer3D.region_get_use_edge_connections(_nav_region.get_region_rid()))


func _exit_tree() -> void:
	if _bake_task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(_bake_task_id)
