
using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using TokisanGames;

[Tool]
public partial class WorldGenerator : Node
{
	private const string TerrainDataDirectory = "res://terrain_data";
	[Signal]
	public delegate void TerrainRegionsChangedEventHandler();

	private const int RegionSize = 2048;
	private const int RegionMapMin = -16;
	private const int RegionMapMax = 15;
	private const int RebaseThreshold = 8;

	// Absolute region at local (0, 0). Terrain3D only sees local coordinates.
	public long WorldOriginRegionX { get; private set; }
	public long WorldOriginRegionZ { get; private set; }
	public bool IsGeneratingRegions => regionGenerationRunning;
	private readonly Dictionary<(long X, long Z), Terrain3DRegion> startingRegions = new();
	private readonly Dictionary<(long X, long Z), Terrain3DRegion> regionCache = new();
	private readonly Dictionary<HeightMapCacheKey, byte[]> generatedHeightMaps = new();
	private readonly Queue<(HeightMapCacheKey Key, byte[] Heights)> generatedHeightMapOrder = new();
	private readonly record struct HeightMapCacheKey(long X, long Z, int Seed, int AmplitudeBits, int FrequencyBits);
	[ExportGroup("Terrain Generation")]
	[Export]
	public int WorldSeed { get; set; } = 12345;
	[Export(PropertyHint.Range, "1,32,1")]
	public int RegionGridSize { get; set; } = 3;
	[Export(PropertyHint.Range, "1,16,0.5")]
	public float RegionDistance { get; set; } = 6.0f;
	[Export(PropertyHint.Range, "0,10,0.25")]
	public float UnloadGraceSeconds { get; set; } = 1.5f;
	[Export(PropertyHint.Range, "1,16,1")]
	public int GenerationWorkers { get; set; } = 8;
	[Export(PropertyHint.Range, "0,8192,1")]
	public int CachedHeightMapLimit { get; set; } = 512;
	[ExportToolButton("Generate Regions")]
	public Callable GenerateButton => Callable.From(GenerateRegionsInEditor);
	[Export(PropertyHint.Range, "0.00005,0.005,0.00005,or_greater")]
	public float HeightNoiseFrequency { get; set; } = 0.0005f;
	[Export(PropertyHint.Range, "0.0005,0.02,0.0005,or_greater")]
	public float SurfaceNoiseFrequency { get; set; } = 0.004f;
	[Export(PropertyHint.Range, "0,300,1")]
	public float NoiseAmplitudeMeters { get; set; } = 75.0f;
	[ExportGroup("Debug")]
	[Export]
	public bool LogGenerationTimings { get; set; }

	public Terrain3D terrain;

	private CharacterBody3D player;
	private Camera3D playerCamera;

	private bool runtimeReady;
	private bool actorsPlaced;

	private Vector2I lastCenter = new(int.MinValue, int.MinValue);

	private bool regionGenerationRunning;
	private readonly Dictionary<Vector2I, ulong> synchronizedRegions = new();
	private readonly Dictionary<(long X, long Z), ulong> pendingRegionUnloads = new();

	public override void _Ready()
	{
		if (Engine.IsEditorHint())
			return;
		var ui = GetNode<Control>("UI");
		player = GetNode<CharacterBody3D>("Player");
		playerCamera = GetViewport().GetCamera3D();

		ui.Set("player", player);
		player.SetPhysicsProcess(false);
		GetNode<CharacterBody3D>("Enemy").SetPhysicsProcess(false);

		_ = CreateTerrainAsync();
	}

	public override void _Process(double delta)
	{
		if (Engine.IsEditorHint())
			return;
		if (!runtimeReady || terrain == null || player == null)
			return;

		UpdateRegions(player.GlobalPosition);
	}

	private async Task CreateTerrainAsync()
	{
		if (Engine.IsEditorHint())
			return;
		await CreateTerrain();
		if (Engine.IsEditorHint() || !IsInsideTree())
			return;

		// Spawn within the center region, away from grid boundaries.
		player.GlobalPosition = new Vector3(RegionSize / 2f, 50, RegionSize / 2f);
		GetNode<CharacterBody3D>("Enemy").GlobalPosition = player.GlobalPosition + new Vector3(10, 0, 10);
		PlaceActorsOnTerrain(terrain.Data);
		runtimeReady = true;
		UpdateRegions(player.GlobalPosition);

		// Enable navigation baking after the initial terrain exists.
		var baker = GetNode<Node>("RuntimeNavigationBaker");
		baker.Set("terrain", terrain);
		baker.Set("enabled", true);
		baker.Call("connect_terrain_updates");
	}

	private async Task CreateTerrain()
	{
		// Grass texture.
		var greenGr = new Gradient();
		greenGr.SetColor(
			0,
			Color.FromHsv(100f / 360f, 0.35f, 0.3f)
		);
		greenGr.SetColor(
			1,
			Color.FromHsv(120f / 360f, 0.4f, 0.37f)
		);

		var greenTa = await CreateTextureAsset(
			"Grass",
			greenGr,
			1024
		);

		greenTa.UvScale = 0.02f;

		// Dirt texture.
		var brownGr = new Gradient();
		brownGr.SetColor(
			0,
			Color.FromHsv(30f / 360f, 0.4f, 0.3f)
		);
		brownGr.SetColor(
			1,
			Color.FromHsv(30f / 360f, 0.4f, 0.4f)
		);

		var brownTa = await CreateTextureAsset(
			"Dirt",
			brownGr,
			1024
		);

		brownTa.UvScale = 0.03f;

		// Grass mesh.
		var grassMa = CreateMeshAsset(
			"Grass",
			Color.FromHsv(120f / 360f, 0.4f, 0.37f)
		);

		// Reuse a Terrain3D node already placed in the scene.
		terrain = FindTerrainChild(this);
		if (terrain == null)
		{
			terrain = Terrain3D.Instantiate();
			terrain.Name = "Terrain3D";
			terrain.FreeEditorTextures = false;
			terrain.RegionSize = Terrain3D.RegionSizeEnum.Size256;
			AddChild(terrain, true);
			terrain.Owner = GetTree().GetCurrentScene();
		}
		ConfigureTerrain();

		// Terrain material.
		var material = terrain.Material;
		material.WorldBackground =
			Terrain3DMaterial.WorldBackgroundEnum.None;

		material.AutoShaderEnabled = true;
		material.SetShaderParam("auto_slope", 10f);
		material.SetShaderParam("blend_sharpness", 0.975f);

		// Register assets.
		var assets = terrain.Assets;

		assets.SetTextureAsset(0, greenTa);
		assets.SetTextureAsset(1, brownTa);
		assets.SetMeshAsset(0, grassMa);

		// Keep immutable snapshots of authored maps for visits back to the start.
		foreach (Variant value in terrain.Data.RegionLocations)
		{
			var location = value.AsVector2I();
			var snapshot = Terrain3DRegion.Bind(terrain.Data.GetRegion(location).Duplicate(false));
			startingRegions[(location.X, location.Y)] = snapshot;
		}
		RecordSynchronizedRegions(terrain.Data);
		GD.Print($"Loaded {terrain.Data.GetRegionCount()} saved terrain regions.");
	}

	private async void GenerateRegionsInEditor()
	{
		if (!Engine.IsEditorHint() || regionGenerationRunning)
			return;

		terrain = FindTerrainChild(this);
		if (terrain == null)
		{
			terrain = Terrain3D.Instantiate();
			terrain.Name = "Terrain3D";
			terrain.RegionSize = Terrain3D.RegionSizeEnum.Size256;
			AddChild(terrain, true);
			terrain.Owner = GetTree().EditedSceneRoot;
		}
		ConfigureTerrain();

		regionGenerationRunning = true;
		try
		{
			var data = terrain.Data;
			var existingLocations = data.RegionLocations.Select(value => value.AsVector2I()).ToArray();
			foreach (var location in existingLocations)
				data.RemoveRegionl(location, false);
			if (existingLocations.Length > 0)
				await RebuildRegionMapsAsync(data);

			var locations = GetGridLocations(Vector2I.Zero, Mathf.Clamp(RegionGridSize, 1, 32));
			await GenerateLocationsAsync(data, locations, overwrite: true, editorOnly: true);
			if (!Engine.IsEditorHint() || !IsInsideTree())
				return;
			DirAccess.MakeDirRecursiveAbsolute(ProjectSettings.GlobalizePath(TerrainDataDirectory));
			data.SaveDirectory(TerrainDataDirectory);
			GD.Print($"Generated {RegionGridSize}x{RegionGridSize} regions with seed {WorldSeed}.");
		}
		catch (Exception error)
		{
			GD.PushError($"Terrain generation failed: {error}");
		}
		finally
		{
			regionGenerationRunning = false;
		}
	}

	private void ConfigureTerrain()
	{
		// Native region size is the number of samples, not its world footprint.
		// Preserve saved image dimensions and scale spacing to 2048 metres.
		terrain.VertexSpacing = RegionSize / (double)(int)terrain.RegionSize;
		terrain.FreeEditorTextures = false;
		if (terrain.DataDirectory != TerrainDataDirectory)
			terrain.DataDirectory = TerrainDataDirectory;
	}

	private Terrain3D FindTerrainChild(Node parent)
	{
		foreach (Node child in parent.GetChildren())
		{
			if (child is Terrain3D found)
				return found;
			var nested = FindTerrainChild(child);
			if (nested != null)
				return nested;
		}
		return null;
	}

	// ---------------------------------------------------------
	// REGION STREAMING
	// ---------------------------------------------------------

	private async void UpdateRegions(Vector3 playerPosition)
	{
		var data = terrain.Data;
		playerCamera = GetViewport().GetCamera3D();

		// Determine the player's current region.
		Vector2I center = data.GetRegionLocation(playerPosition);

		// Wait for pending worker results before changing their coordinate frame.
		if (regionGenerationRunning)
			return;
		if (NeedsRebase(center))
		{
			regionGenerationRunning = true;
			try
			{
				await RebaseWorldAsync(center);
			}
			catch (Exception error)
			{
				GD.PushError($"Terrain rebase failed: {error}");
			}
			finally
			{
				regionGenerationRunning = false;
			}
			center = data.GetRegionLocation(player.GlobalPosition);
		}
		lastCenter = center;

		var requiredSet = GetGridLocations(center, Mathf.Clamp(RegionGridSize, 1, 32)).ToHashSet();
		requiredSet.UnionWith(GetDirectionalRegions(center, playerCamera));
		var requiredRegions = requiredSet.ToList();
		bool hasMissing = requiredRegions.Any(location => !data.HasRegion(location));
		var desiredWorld = requiredSet.Select(location =>
			(WorldOriginRegionX + location.X, WorldOriginRegionZ + location.Y)).ToHashSet();
		foreach (var world in desiredWorld)
			pendingRegionUnloads.Remove(world);
		ulong now = Time.GetTicksMsec();
		ulong graceMs = (ulong)(Math.Max(0.0f, UnloadGraceSeconds) * 1000.0f);
		var expiredLocations = new List<Vector2I>();
		foreach (Variant value in data.RegionLocations)
		{
			var location = value.AsVector2I();
			var world = (WorldOriginRegionX + location.X, WorldOriginRegionZ + location.Y);
			if (desiredWorld.Contains(world))
				continue;
			if (!pendingRegionUnloads.TryGetValue(world, out var firstOutside))
			{
				if (graceMs == 0)
					expiredLocations.Add(location);
				else
					pendingRegionUnloads[world] = now;
			}
			else if (now - firstOutside >= graceMs)
			{
				expiredLocations.Add(location);
				pendingRegionUnloads.Remove(world);
			}
		}
		bool hasExpired = expiredLocations.Count > 0;
		if (!hasMissing && !hasExpired)
			return;

		// Generate missing regions in batches of up to eight workers;
		// all Terrain3D resources and map updates remain on the main thread.
		if (!regionGenerationRunning)
			_ = GenerateMissingRegionsAsync(requiredRegions, expiredLocations);
	}

	private HashSet<Vector2I> GetDirectionalRegions(Vector2I center, Camera3D camera)
	{
		float baseDistance = Mathf.Clamp(RegionDistance, 1.0f, 16.0f);
		if (camera == null)
			return new HashSet<Vector2I>();

		var forward = -camera.GlobalBasis.Z;
		var flatForward = new Vector2(forward.X, forward.Z).Normalized();
		int maximumRadius = Mathf.Clamp((int)Math.Ceiling(baseDistance), 1, 16);
		var result = new HashSet<Vector2I>();
		foreach (var location in GetCircularLocations(center, maximumRadius))
		{
			var delta = location - center;
			float distance = delta.Length();
			if (distance <= 0.001f)
			{
				result.Add(location);
				continue;
			}
			var direction = new Vector2(delta.X, delta.Y) / distance;
			float alignment = direction.Dot(flatForward);
			float limit = baseDistance;
			// Expand ahead only inside a forward cone. Side-facing regions remain
			// in the configured safety grid instead of being pulled in as the
			// camera sweeps across the horizon.
			if (alignment >= 0.5f && distance < limit)
				result.Add(location);
		}
		return result;
	}

	private bool NeedsRebase(Vector2I center)
	{
		int size = Mathf.Clamp(RegionGridSize, 1, 32);
		int minOffset = -(size / 2);
		int maxOffset = minOffset + size - 1;
		int viewRadius = Mathf.Clamp((int)Math.Ceiling(RegionDistance), 1, 16);
		minOffset = Math.Min(minOffset, -viewRadius);
		maxOffset = Math.Max(maxOffset, viewRadius);
		return Math.Abs((long)center.X) >= RebaseThreshold || Math.Abs((long)center.Y) >= RebaseThreshold ||
			center.X + minOffset < RegionMapMin || center.X + maxOffset > RegionMapMax ||
			center.Y + minOffset < RegionMapMin || center.Y + maxOffset > RegionMapMax;
	}

	private async Task RebaseWorldAsync(Vector2I shift)
	{
		if (shift == Vector2I.Zero)
			return;
		var data = terrain.Data;
		var retained = new List<Terrain3DRegion>();
		// A large saved starting grid is a reusable cache, not the live terrain
		// window. Keep only the post-rebase window in Terrain3D's active maps.
		var activeWindow = new HashSet<Vector2I>();
		for (int x = RegionMapMin; x <= RegionMapMax; x++)
			for (int z = RegionMapMin; z <= RegionMapMax; z++)
				activeWindow.Add(new Vector2I(x, z));
		var locations = data.RegionLocations.Select(value => value.AsVector2I()).ToArray();
		foreach (var location in locations)
		{
			var destination = location - shift;
			var worldLocation = (WorldOriginRegionX + location.X, WorldOriginRegionZ + location.Y);
			var region = data.GetRegion(location);
			if (region != null)
				CacheRegion(worldLocation, region);
			if (activeWindow.Contains(destination))
			{
				// remove_region marks its resource deleted and keeps it in a dictionary.
				// Use a new resource so moving it cannot revive the old dictionary entry.
				var copy = Terrain3DRegion.Bind(data.GetRegion(location).Duplicate(false));
				copy.Location = destination;
				copy.Deleted = false;
				copy.Modified = false;
				retained.Add(copy);
			}
			data.RemoveRegionl(location, false);
		}
		foreach (var region in retained)
		{
			var error = data.AddRegion(region, false);
			if (error != Error.Ok)
				throw new InvalidOperationException($"Could not rebase region {region.Location}: {error}");
		}

		WorldOriginRegionX = checked(WorldOriginRegionX + shift.X);
		WorldOriginRegionZ = checked(WorldOriginRegionZ + shift.Y);
		var displacement = new Vector3(shift.X * (float)RegionSize, 0, shift.Y * (float)RegionSize);
		ShiftWorldNodes(this, displacement);
		await RebuildRegionMapsAsync(data);
		terrain.Collision.Update(rebuild: true);

		var enemy = GetNode<CharacterBody3D>("Enemy");
		enemy.GetNode<NavigationAgent3D>("NavigationAgent3D").TargetPosition = player.GlobalPosition;
		GetNode<Node>("RuntimeNavigationBaker").Call("on_world_rebased");
		lastCenter = new Vector2I(int.MinValue, int.MinValue);
		GD.Print($"World origin moved to region ({WorldOriginRegionX}, {WorldOriginRegionZ}).");
	}

	private void ShiftWorldNodes(Node parent, Vector3 displacement)
	{
		foreach (Node child in parent.GetChildren())
		{
			// The terrain remains at zero; navigation is invalidated separately.
			if (child is Terrain3D || child == GetNode<Node>("RuntimeNavigationBaker"))
				continue;
			if (child is Node3D spatial && FindTerrainChild(child) == null)
			{
				spatial.GlobalPosition -= displacement;
				spatial.ResetPhysicsInterpolation();
			}
			else
				ShiftWorldNodes(child, displacement);
		}
	}

	private static bool IsLocalRegion(Vector2I location) =>
		location.X >= RegionMapMin && location.X <= RegionMapMax &&
		location.Y >= RegionMapMin && location.Y <= RegionMapMax;

	private bool RestoreStartingRegion(Terrain3DData data, Vector2I local)
	{
		if (data.HasRegion(local))
			return false;
		var world = (WorldOriginRegionX + local.X, WorldOriginRegionZ + local.Y);
		if (regionCache.TryGetValue(world, out var cached))
		{
			// GD.Print($"Reused cached Terrain3DRegion for world region ({world.Item1}, {world.Item2}).");
			var cachedCopy = Terrain3DRegion.Bind(cached.Duplicate(false));
			cachedCopy.Location = local;
			cachedCopy.Deleted = false;
			var cachedError = data.AddRegion(cachedCopy, false);
			if (cachedError != Error.Ok)
				throw new InvalidOperationException($"Could not restore cached region {world}: {cachedError}");
			return true;
		}
		if (!startingRegions.TryGetValue(world, out var saved))
			return false;
		var copy = Terrain3DRegion.Bind(saved.Duplicate(false));
		copy.Location = local;
		copy.Deleted = false;
		copy.Modified = false;
		var error = data.AddRegion(copy, false);
		if (error != Error.Ok)
			throw new InvalidOperationException($"Could not restore saved region {world}: {error}");
		return true;
	}

	private async Task GenerateMissingRegionsAsync(List<Vector2I> requestedRegions, List<Vector2I> expiredLocations)
	{
		regionGenerationRunning = true;
		try
		{
			var data = terrain.Data;
			Vector2I center = data.GetRegionLocation(player.GlobalPosition);
			bool removed = false;
			foreach (var location in expiredLocations)
			{
				if (!data.HasRegion(location))
					continue;
				var world = (WorldOriginRegionX + location.X, WorldOriginRegionZ + location.Y);
				var region = data.GetRegion(location);
				if (region != null)
					CacheRegion(world, region);
				data.RemoveRegionl(location, false);
				removed = true;
			}
			var orderedRegions = requestedRegions
				.OrderBy(location => (location.X - center.X) * (location.X - center.X) +
					(location.Y - center.Y) * (location.Y - center.Y))
				.ThenBy(location => location.X)
				.ThenBy(location => location.Y)
				.ToList();

			bool restored = false;
			foreach (var location in requestedRegions)
				restored |= RestoreStartingRegion(data, location);
			bool mapsUpdated = false;
			if (restored)
			{
				await RebuildRegionMapsAsync(data);
				mapsUpdated = true;
			}

			// Generate the center first so the player can stand on terrain promptly.
			if (requestedRegions.Contains(center) && !data.HasRegion(center))
			{
				int resolution = (int)terrain.RegionSize;
				int seed = WorldSeed;
				float amplitude = NoiseAmplitudeMeters;
				float frequency = Math.Max(0.00005f, HeightNoiseFrequency);
				long worldX = WorldOriginRegionX + center.X;
				long worldZ = WorldOriginRegionZ + center.Y;
				var centerCacheKey = MakeHeightMapCacheKey(worldX, worldZ, seed, amplitude, frequency);
				if (!generatedHeightMaps.TryGetValue(centerCacheKey, out var centerHeightData))
				{
					long generationStarted = Stopwatch.GetTimestamp();
					centerHeightData = await Task.Run(() => GenerateHeightMapData(worldX, worldZ, resolution, seed, amplitude, frequency));
					// GD.Print($"Generated heightmap for world region ({worldX}, {worldZ}) in {Stopwatch.GetElapsedTime(generationStarted).TotalMilliseconds:0.0} ms.");
					CacheHeightMap(centerCacheKey, centerHeightData);
				}
				// GD.Print($"Reused cached heightmap for world region ({worldX}, {worldZ}).");
				if (!IsInsideTree())
					return;
				CommitRegion(data, center, centerHeightData);
				await RebuildRegionMapsAsync(data);
				mapsUpdated = true;
				PlaceActorsOnTerrain(data);
			}

			var pending = orderedRegions.Where(location => !data.HasRegion(location) && location != center).ToList();
			await GenerateLocationsAsync(data, pending);
			if (removed && pending.Count == 0 && !mapsUpdated)
				await RebuildRegionMapsAsync(data);

			EmitSignal(SignalName.TerrainRegionsChanged);
			// _Process compares the current player region with the completed request.
			// A move during the batch remains pending and is handled next frame.
		}
		catch (Exception error)
		{
			GD.PushError($"Terrain generation failed: {error}");
		}
		finally
		{
			regionGenerationRunning = false;
		}
	}

	private void PlaceActorsOnTerrain(Terrain3DData data)
	{
		if (actorsPlaced)
			return;
		var playerHeight = data.GetHeight(player.GlobalPosition);
		if (!double.IsNaN(playerHeight))
			player.GlobalPosition = new Vector3(player.GlobalPosition.X, (float)playerHeight + 2.0f, player.GlobalPosition.Z);

		var enemy = GetNode<CharacterBody3D>("Enemy");
		var enemyHeight = data.GetHeight(enemy.GlobalPosition);
		if (!double.IsNaN(enemyHeight))
			enemy.GlobalPosition = new Vector3(enemy.GlobalPosition.X, (float)enemyHeight + 2.0f, enemy.GlobalPosition.Z);
		if (double.IsFinite(playerHeight) && double.IsFinite(enemyHeight))
		{
			player.Velocity = Vector3.Zero;
			enemy.Velocity = Vector3.Zero;
			player.SetPhysicsProcess(true);
			enemy.SetPhysicsProcess(true);
			actorsPlaced = true;
		}
	}

	private async Task GenerateLocationsAsync(Terrain3DData data, List<Vector2I> locations, bool overwrite = false, bool editorOnly = false)
	{
		int batchSize = Mathf.Clamp(GenerationWorkers, 1, 16);
		for (int start = 0; start < locations.Count; start += batchSize)
		{
			if (editorOnly && (!Engine.IsEditorHint() || !IsInsideTree()))
				return;
			var batch = locations.Skip(start).Take(batchSize).ToArray();
			int resolution = (int)terrain.RegionSize;
			int seed = WorldSeed;
			float amplitude = NoiseAmplitudeMeters;
			float frequency = Math.Max(0.00005f, HeightNoiseFrequency);
			long originX = WorldOriginRegionX;
			long originZ = WorldOriginRegionZ;
			long workersStarted = Stopwatch.GetTimestamp();
			var jobs = batch.Select(location =>
			{
				long worldX = originX + location.X;
				long worldZ = originZ + location.Y;
				var cacheKey = MakeHeightMapCacheKey(worldX, worldZ, seed, amplitude, frequency);
				if (generatedHeightMaps.TryGetValue(cacheKey, out var cachedHeights))
				{
					// GD.Print($"Reused cached heightmap for world region ({worldX}, {worldZ}).");
					return Task.FromResult((location, heights: cachedHeights, cacheKey, generationMs: 0.0));
				}

				return Task.Run(() =>
				{
					long generationStarted = Stopwatch.GetTimestamp();
					var heights = GenerateHeightMapData(worldX, worldZ, resolution, seed, amplitude, frequency);
					return (location, heights, cacheKey, generationMs: Stopwatch.GetElapsedTime(generationStarted).TotalMilliseconds);
				});
			}).ToArray();
			var results = await Task.WhenAll(jobs);
			double workersMs = Stopwatch.GetElapsedTime(workersStarted).TotalMilliseconds;
			if (!IsInsideTree() || (editorOnly && !Engine.IsEditorHint()))
				return;

			long commitStarted = Stopwatch.GetTimestamp();
			foreach (var result in results)
			{
				// if (LogGenerationTimings && result.generationMs > 0) GD.Print($"Generated heightmap for world region ({result.cacheKey.X}, {result.cacheKey.Z}) in {result.generationMs:0.0} ms.");
				CacheHeightMap(result.cacheKey, result.heights);
				CommitRegion(data, result.location, result.heights, overwrite);
			}
			double commitMs = Stopwatch.GetElapsedTime(commitStarted).TotalMilliseconds;

			await RebuildRegionMapsAsync(data);

			double yieldMs = 0;
			if (start + batchSize < locations.Count)
			{
				long yieldStarted = Stopwatch.GetTimestamp();
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				yieldMs = Stopwatch.GetElapsedTime(yieldStarted).TotalMilliseconds;
			}
			if (LogGenerationTimings)
				GD.Print($"Terrain batch {start / batchSize + 1}: {batch.Length} regions, workers {workersMs:0.0} ms, commit {commitMs:0.0} ms, frame yield {yieldMs:0.0} ms");
		}
	}

	private List<Vector2I> GetGridLocations(Vector2I center, int size)
	{
		var result = new List<Vector2I>();
		int start = -(size / 2);
		for (int x = 0; x < size; x++)
			for (int z = 0; z < size; z++)
			{
				var location = center + new Vector2I(start + x, start + z);
				if (IsLocalRegion(location))
					result.Add(location);
			}
		return result;
	}

	private static List<Vector2I> GetCircularLocations(Vector2I center, int radius)
	{
		var result = new List<Vector2I>();
		int radiusSquared = radius * radius;
		for (int x = -radius; x <= radius; x++)
			for (int z = -radius; z <= radius; z++)
				if (x * x + z * z <= radiusSquared)
				{
					var location = center + new Vector2I(x, z);
					if (IsLocalRegion(location))
						result.Add(location);
				}
		return result;
	}


	// Adding/removing/remapping regions changes texture-array layer indices.
	// Those operations always rebuild each map array, irrespective of Edited.
	private async Task RebuildRegionMapsAsync(Terrain3DData data)
	{
		// Structural changes require all map arrays, but updating each type in
		// its own frame keeps one large UpdateMaps call from monopolizing a frame.
		foreach (Variant value in data.RegionLocations)
		{
			var region = data.GetRegion(value.AsVector2I());
			if (region.Edited)
			{
				region.CalcHeightRange();
				region.Modified = true;
			}
		}

		var mapTypes = new[]
		{
			Terrain3DRegion.MapType.Height,
			Terrain3DRegion.MapType.Control,
			Terrain3DRegion.MapType.Color
		};
		foreach (var mapType in mapTypes)
		{
			UpdateMapsTimed(data, mapType, allRegions: true, "full rebuild");
			if (mapType != Terrain3DRegion.MapType.Color)
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
		}
		RecordSynchronizedRegions(data);
	}

	private void UpdateMapsTimed(Terrain3DData data, Terrain3DRegion.MapType mapType, bool allRegions, string reason)
	{
		long started = Stopwatch.GetTimestamp();
		data.UpdateMaps(mapType, allRegions);
		if (LogGenerationTimings)
			GD.Print($"UpdateMaps ({reason}, map={mapType}, allRegions={allRegions}) took {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.0} ms.");
	}

	private void RecordSynchronizedRegions(Terrain3DData data)
	{
		synchronizedRegions.Clear();
		foreach (Variant value in data.RegionLocations)
		{
			var location = value.AsVector2I();
			var region = data.GetRegion(location);
			synchronizedRegions[location] = region.GetInstanceId();
			region.Edited = false;
		}
	}

	/// <summary>
	/// Call on the main thread after modifying existing region maps and setting
	/// their Edited flags. Returns false during streaming; retry after it completes.
	/// An accepted flush continues across frames and raises TerrainRegionsChanged when done.
	/// Structural changes fall back to a complete rebuild.
	/// </summary>
	public bool FlushTerrainEdits()
	{
		if (terrain == null || !IsInsideTree() || regionGenerationRunning)
			return false;
		_ = FlushTerrainEditsAcrossFramesAsync();
		return true;
	}

	/// <summary>Uploads edited map types in separate frames to reduce a single-frame spike.</summary>
	public void FlushTerrainEditsAcrossFrames()
	{
		FlushTerrainEdits();
	}

	private async Task FlushTerrainEditsAcrossFramesAsync()
	{
		regionGenerationRunning = true;
		try
		{
			var data = terrain.Data;
			var active = data.RegionLocations.Select(value => value.AsVector2I()).ToArray();
			var edited = active.Select(data.GetRegion).Where(region => region.Edited).ToArray();
			foreach (var region in edited)
			{
				region.CalcHeightRange();
				region.Modified = true;
			}
			if (active.Length != synchronizedRegions.Count || active.Any(location =>
				!synchronizedRegions.TryGetValue(location, out var id) || id != data.GetRegion(location).GetInstanceId()))
			{
				await RebuildRegionMapsAsync(data);
				return;
			}
			if (edited.Length == 0)
				return;
			foreach (var mapType in new[] { Terrain3DRegion.MapType.Height, Terrain3DRegion.MapType.Control, Terrain3DRegion.MapType.Color })
			{
				UpdateMapsTimed(data, mapType, allRegions: false, $"edited {mapType}");
				if (mapType != Terrain3DRegion.MapType.Color)
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				if (!IsInsideTree())
					return;
			}
			data.CalcHeightRange();
			foreach (var region in edited)
				region.Edited = false;
			terrain.Collision.Update(rebuild: true);
			EmitSignal(SignalName.TerrainRegionsChanged);
		}
		catch (Exception error)
		{
			GD.PushError($"Terrain edit update failed: {error}");
		}
		finally
		{
			regionGenerationRunning = false;
		}
	}

	private void CommitRegion(Terrain3DData data, Vector2I location, byte[] heights, bool overwrite = false)
	{
		if (data.HasRegion(location) && !overwrite)
			return;
		var region = data.HasRegion(location) ? data.GetRegion(location) : data.AddRegionBlank(location, false);
		if (region == null)
		{
			GD.PushWarning($"Could not add Terrain3D region {location}.");
			return;
		}
		var image = Image.CreateFromData((int)terrain.RegionSize, (int)terrain.RegionSize, false, Image.Format.Rf, heights);
		region.SetMap(Terrain3DRegion.MapType.Height, image);
		region.CalcHeightRange();
		region.Modified = true;
		// GD.Print($"Applied heightmap to world region ({WorldOriginRegionX + location.X}, {WorldOriginRegionZ + location.Y}) at local {location}, height range: {region.HeightRange}");
	}

	private static HeightMapCacheKey MakeHeightMapCacheKey(long worldX, long worldZ, int seed, float amplitude, float frequency) =>
		new(worldX, worldZ, seed, BitConverter.SingleToInt32Bits(amplitude), BitConverter.SingleToInt32Bits(frequency));

	private void CacheRegion((long X, long Z) world, Terrain3DRegion region)
	{
		var snapshot = Terrain3DRegion.Bind(region.Duplicate(false));
		snapshot.Deleted = false;
		regionCache[world] = snapshot;
	}

	private void CacheHeightMap(HeightMapCacheKey key, byte[] heights)
	{
		int limit = Mathf.Clamp(CachedHeightMapLimit, 0, 8192);
		if (limit == 0 || generatedHeightMaps.ContainsKey(key))
			return;

		generatedHeightMaps.Add(key, heights);
		generatedHeightMapOrder.Enqueue((key, heights));
		while (generatedHeightMaps.Count > limit && generatedHeightMapOrder.TryDequeue(out var oldest))
		{
			if (generatedHeightMaps.TryGetValue(oldest.Key, out var current) && ReferenceEquals(current, oldest.Heights))
				generatedHeightMaps.Remove(oldest.Key);
		}
	}


	// ---------------------------------------------------------
	// REGION GENERATION
	// ---------------------------------------------------------

	private static byte[] GenerateHeightMapData(long regionX, long regionZ, int resolution, int seed, float amplitude, float frequency)
	{
		var pixels = new byte[resolution * resolution * sizeof(float)];

		double offsetX = (double)regionX * RegionSize;
		double offsetZ = (double)regionZ * RegionSize;
		float sampleSpacing = RegionSize / (float)resolution;

		for (int x = 0; x < resolution; x++)
		{
			for (int z = 0; z < resolution; z++)
			{
				float height = SampleNoise(
					offsetX + x * sampleSpacing,
					offsetZ + z * sampleSpacing,
					seed,
					frequency
				);

				height *= amplitude;
				int index = (z * resolution + x) * sizeof(float);
				BitConverter.TryWriteBytes(pixels.AsSpan(index, sizeof(float)), height);
			}
		}

		return pixels;
	}

	// Pure C# noise keeps worker tasks away from Godot Resource APIs.
	private static float SampleNoise(double worldX, double worldZ, int seed, float frequency)
	{
		double sampleX = worldX * frequency;
		double sampleZ = worldZ * frequency;
		long x0 = (long)Math.Floor(sampleX);
		long z0 = (long)Math.Floor(sampleZ);
		float tx = Smooth((float)(sampleX - x0));
		float tz = Smooth((float)(sampleZ - z0));
		float a = HashNoise(x0, z0, seed);
		float b = HashNoise(x0 + 1, z0, seed);
		float c = HashNoise(x0, z0 + 1, seed);
		float d = HashNoise(x0 + 1, z0 + 1, seed);
		float top = a + (b - a) * tx;
		float bottom = c + (d - c) * tx;
		return top + (bottom - top) * tz;
	}

	private static float Smooth(float value) => value * value * (3f - 2f * value);

	private static float HashNoise(long x, long z, int seed)
	{
		uint hash = unchecked((uint)x * 0x8da6b343u ^ (uint)z * 0xd8163841u ^ (uint)seed * 0xcb1ab31fu);
		hash ^= hash >> 13;
		hash *= 0x85ebca6bu;
		hash ^= hash >> 16;
		return (hash / (float)uint.MaxValue) * 2f - 1f;
	}

	// ---------------------------------------------------------
	// TEXTURE ASSETS
	// ---------------------------------------------------------

	private async Task<Terrain3DTextureAsset> CreateTextureAsset(
		string assetName,
		Gradient gradient,
		int textureSize = 512)
	{
		var fnl = new FastNoiseLite
		{
			Frequency = Math.Max(0.0005f, SurfaceNoiseFrequency)
		};

		var albNoiseTex = new NoiseTexture2D
		{
			Width = textureSize,
			Height = textureSize,
			Seamless = true,
			Noise = fnl,
			ColorRamp = gradient
		};

		await ToSignal(
			albNoiseTex,
			NoiseTexture2D.SignalName.Changed
		);

		var albNoiseImg = albNoiseTex.GetImage();

		for (int x = 0; x < albNoiseImg.GetWidth(); x++)
		{
			for (int y = 0; y < albNoiseImg.GetHeight(); y++)
			{
				var clr = albNoiseImg.GetPixel(x, y);
				clr.A = clr.V;
				albNoiseImg.SetPixel(x, y, clr);
			}
		}

		albNoiseImg.GenerateMipmaps();

		var albedo = ImageTexture.CreateFromImage(albNoiseImg);

		var nrmNoiseTex = new NoiseTexture2D
		{
			Width = textureSize,
			Height = textureSize,
			AsNormalMap = true,
			Seamless = true,
			Noise = fnl
		};

		await ToSignal(
			nrmNoiseTex,
			NoiseTexture2D.SignalName.Changed
		);

		var nrmNoiseImg = nrmNoiseTex.GetImage();

		for (int x = 0; x < nrmNoiseImg.GetWidth(); x++)
		{
			for (int y = 0; y < nrmNoiseImg.GetHeight(); y++)
			{
				var normalRgh = nrmNoiseImg.GetPixel(x, y);
				normalRgh.A = 0.8f;
				nrmNoiseImg.SetPixel(x, y, normalRgh);
			}
		}

		nrmNoiseImg.GenerateMipmaps();

		var normal = ImageTexture.CreateFromImage(nrmNoiseImg);

		var ta = Terrain3DTextureAsset.Instantiate();
		ta.Name = assetName;
		ta.AlbedoTexture = albedo;
		ta.NormalTexture = normal;

		return ta;
	}

	// ---------------------------------------------------------
	// MESH ASSETS
	// ---------------------------------------------------------

	private Terrain3DMeshAsset CreateMeshAsset(
		string assetName,
		Color color)
	{
		var ma = Terrain3DMeshAsset.Instantiate();

		ma.Name = assetName;
		ma.GeneratedType =
			Terrain3DMeshAsset.GenType.TextureCard;

		ma.HeightOffset = 0.5f;
		ma.Lod0Range = 128.0f;

		(ma.MaterialOverride as StandardMaterial3D).AlbedoColor =
			color;

		return ma;
	}
}
