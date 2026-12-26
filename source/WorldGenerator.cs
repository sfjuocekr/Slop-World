
using Godot;
using System;
using System.Collections.Generic;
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
	private const int WorkerCount = 8;
	private const int RebaseThreshold = 8;

	// Absolute region at local (0, 0). Terrain3D only sees local coordinates.
	public long WorldOriginRegionX { get; private set; }
	public long WorldOriginRegionZ { get; private set; }
	public bool IsGeneratingRegions => regionGenerationRunning;
	private readonly Dictionary<(long X, long Z), Terrain3DRegion> startingRegions = new();
	[ExportGroup("Terrain Generation")]
	[Export]
	public int WorldSeed { get; set; } = 12345;
	[Export(PropertyHint.Range, "1,32,1")]
	public int RegionGridSize { get; set; } = 3;
	[ExportToolButton("Generate Regions")]
	public Callable GenerateButton => Callable.From(GenerateRegionsInEditor);
	private const float NoiseFrequency = 0.0005f;
	[Export(PropertyHint.Range, "0,300,1")]
	public float NoiseAmplitudeMeters { get; set; } = 75.0f;

	public Terrain3D terrain;

	private CharacterBody3D player;

	private bool runtimeReady;
	private bool actorsPlaced;

	private Vector2I lastCenter = new(int.MinValue, int.MinValue);

	private bool regionGenerationRunning;

	public override void _Ready()
	{
		if (Engine.IsEditorHint())
			return;
		var ui = GetNode<Control>("UI");
		player = GetNode<CharacterBody3D>("Player");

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
		await CreateTerrain();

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
			var locations = GetGridLocations(Vector2I.Zero, Mathf.Clamp(RegionGridSize, 1, 32));
			await GenerateLocationsAsync(data, locations, overwrite: true);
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

	private void UpdateRegions(Vector3 playerPosition)
	{
		var data = terrain.Data;

		// Determine the player's current region.
		Vector2I center = data.GetRegionLocation(playerPosition);

		// Wait for pending worker results before changing their coordinate frame.
		if (regionGenerationRunning)
			return;
		if (NeedsRebase(center))
		{
			RebaseWorld(center);
			center = data.GetRegionLocation(player.GlobalPosition);
		}
		if (center == lastCenter)
			return;
		lastCenter = center;

		var requiredRegions = GetGridLocations(center, Mathf.Clamp(RegionGridSize, 1, 32));

		// Generate missing regions in batches of up to eight workers;
		// all Terrain3D resources and map updates remain on the main thread.
		if (!regionGenerationRunning)
			_ = GenerateMissingRegionsAsync(requiredRegions);
	}

	private bool NeedsRebase(Vector2I center)
	{
		int size = Mathf.Clamp(RegionGridSize, 1, 32);
		int minOffset = -(size / 2);
		int maxOffset = minOffset + size - 1;
		return Math.Abs((long)center.X) >= RebaseThreshold || Math.Abs((long)center.Y) >= RebaseThreshold ||
			center.X + minOffset < RegionMapMin || center.X + maxOffset > RegionMapMax ||
			center.Y + minOffset < RegionMapMin || center.Y + maxOffset > RegionMapMax;
	}

	private void RebaseWorld(Vector2I shift)
	{
		if (shift == Vector2I.Zero)
			return;
		var data = terrain.Data;
		var retained = new List<Terrain3DRegion>();
		var locations = data.RegionLocations.Select(value => value.AsVector2I()).ToArray();
		foreach (var location in locations)
		{
			var destination = location - shift;
			if (IsLocalRegion(destination))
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
		data.UpdateMaps();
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

	private async Task GenerateMissingRegionsAsync(List<Vector2I> requestedRegions)
	{
		regionGenerationRunning = true;
		try
		{
			var data = terrain.Data;
			Vector2I center = data.GetRegionLocation(player.GlobalPosition);
			var orderedRegions = requestedRegions
				.OrderBy(location => (location.X - center.X) * (location.X - center.X) +
					(location.Y - center.Y) * (location.Y - center.Y))
				.ThenBy(location => location.X)
				.ThenBy(location => location.Y)
				.ToList();

			bool restored = false;
			foreach (var location in requestedRegions)
				restored |= RestoreStartingRegion(data, location);
			if (restored)
				data.UpdateMaps();

			// Generate the center first so the player can stand on terrain promptly.
			if (requestedRegions.Contains(center) && !data.HasRegion(center))
			{
				int resolution = (int)terrain.RegionSize;
				int seed = WorldSeed;
				float amplitude = NoiseAmplitudeMeters;
				long worldX = WorldOriginRegionX + center.X;
				long worldZ = WorldOriginRegionZ + center.Y;
				var centerHeightData = await Task.Run(() => GenerateHeightMapData(worldX, worldZ, resolution, seed, amplitude));
				if (!IsInsideTree())
					return;
				CommitRegion(data, center, centerHeightData);
				data.UpdateMaps();
				PlaceActorsOnTerrain(data);
			}

			var pending = orderedRegions.Where(location => !data.HasRegion(location) && location != center).ToList();
			await GenerateLocationsAsync(data, pending);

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

	private async Task GenerateLocationsAsync(Terrain3DData data, List<Vector2I> locations, bool overwrite = false)
	{
		for (int start = 0; start < locations.Count; start += WorkerCount)
		{
			var batch = locations.Skip(start).Take(WorkerCount).ToArray();
			int resolution = (int)terrain.RegionSize;
			int seed = WorldSeed;
			float amplitude = NoiseAmplitudeMeters;
			long originX = WorldOriginRegionX;
			long originZ = WorldOriginRegionZ;
			var jobs = batch.Select(location => Task.Run(() =>
				(location, heights: GenerateHeightMapData(originX + location.X, originZ + location.Y, resolution, seed, amplitude)))).ToArray();
			var results = await Task.WhenAll(jobs);
			if (!IsInsideTree())
				return;
			foreach (var result in results)
				CommitRegion(data, result.location, result.heights, overwrite);
			data.UpdateMaps();
			await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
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
		GD.Print($"Generated world region ({WorldOriginRegionX + location.X}, {WorldOriginRegionZ + location.Y}) at local {location}, height range: {region.HeightRange}");
	}


	// ---------------------------------------------------------
	// REGION GENERATION
	// ---------------------------------------------------------

	private static byte[] GenerateHeightMapData(long regionX, long regionZ, int resolution, int seed, float amplitude)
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
					seed
				);

				height *= amplitude;
				int index = (z * resolution + x) * sizeof(float);
				BitConverter.TryWriteBytes(pixels.AsSpan(index, sizeof(float)), height);
			}
		}

		return pixels;
	}

	// Pure C# noise keeps worker tasks away from Godot Resource APIs.
	private static float SampleNoise(double worldX, double worldZ, int seed)
	{
		double sampleX = worldX * NoiseFrequency;
		double sampleZ = worldZ * NoiseFrequency;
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
			Frequency = 0.004f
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
