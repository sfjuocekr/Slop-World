
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TokisanGames;

public partial class WorldGenerator : Node
{
	[Signal]
	public delegate void TerrainRegionsChangedEventHandler();

	private const int RegionSize = 2048;
	private const int RegionResolution = 256;
	private const int RegionMapMin = -16;
	private const int RegionMapMax = 15;
	private const int CircleRadius = 16;
	private const int WorkerCount = 8;
	private const int WorldSeed = 12345;
	private const float NoiseFrequency = 0.0005f;
	[ExportGroup("Terrain Generation")]
	[Export(PropertyHint.Range, "0,300,1")]
	public float NoiseAmplitudeMeters { get; set; } = 75.0f;

	public Terrain3D terrain;

	private CharacterBody3D player;

	private readonly HashSet<Vector2I> loadedRegions = new();
	private readonly HashSet<Vector2I> regionsInFlight = new();

	private Vector2I lastCenter = new(int.MinValue, int.MinValue);
	private Vector2I desiredCenter = new(int.MinValue, int.MinValue);

	private bool regionGenerationRunning;

	public override void _Ready()
	{
		var ui = GetNode<Control>("UI");
		player = GetNode<CharacterBody3D>("Player");

		ui.Set("player", player);

		_ = CreateTerrainAsync();
	}

	public override void _Process(double delta)
	{
		if (terrain == null || player == null)
			return;

		UpdateRegions(player.GlobalPosition);
	}

	private async Task CreateTerrainAsync()
	{
		await CreateTerrain();

		// Load the center region first, then fill the surrounding 5x5 window.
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

		// Create Terrain3D.
		terrain = Terrain3D.Instantiate();
		terrain.Name = "Terrain3D";
		terrain.FreeEditorTextures = false;

		terrain.RegionSize = Terrain3D.RegionSizeEnum.Size2048;

		AddChild(terrain, true);
		terrain.Owner = GetTree().GetCurrentScene();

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
	}

	// ---------------------------------------------------------
	// REGION STREAMING
	// ---------------------------------------------------------

	private void UpdateRegions(Vector3 playerPosition)
	{
		var data = terrain.Data;

		// Determine the player's current region.
		Vector2I center = data.GetRegionLocation(playerPosition);

		// Only update when the player enters another region.
		if (center == lastCenter)
			return;

		lastCenter = center;
		desiredCenter = center;

		var requiredRegions = new HashSet<Vector2I>();
		for (int x = Math.Max(RegionMapMin, center.X - CircleRadius);
			x <= Math.Min(RegionMapMax, center.X + CircleRadius); x++)
		{
			for (int z = Math.Max(RegionMapMin, center.Y - CircleRadius);
				z <= Math.Min(RegionMapMax, center.Y + CircleRadius); z++)
			{
				int dx = x - center.X;
				int dz = z - center.Y;
				if (dx * dx + dz * dz <= CircleRadius * CircleRadius)
					requiredRegions.Add(new Vector2I(x, z));
			}
		}

		// Generate missing regions sequentially. Height samples run on a worker;
		// all Terrain3D resources and map updates remain on the main thread.
		if (!regionGenerationRunning)
			_ = GenerateMissingRegionsAsync(requiredRegions);
	}

	private async Task GenerateMissingRegionsAsync(HashSet<Vector2I> requestedRegions)
	{
		regionGenerationRunning = true;
		var data = terrain.Data;
		bool mapsChanged = false;

		Vector2I center = data.GetRegionLocation(player.GlobalPosition);
		var orderedRegions = requestedRegions
			.OrderBy(location => (location.X - center.X) * (location.X - center.X) +
				(location.Y - center.Y) * (location.Y - center.Y))
			.ThenBy(location => location.X)
			.ThenBy(location => location.Y)
			.ToList();

		// Finish the center region first so the player can stand on terrain while
		// the surrounding circular batch is computed by up to eight workers.
		if (orderedRegions.Count > 0 && !loadedRegions.Contains(center))
		{
			var centerHeightData = await Task.Run(() => GenerateHeightMapData(center));
			CommitRegion(data, center, centerHeightData);
			data.UpdateMaps();
			PlaceActorsOnTerrain(data);
		}

		var pending = orderedRegions.Where(location => !loadedRegions.Contains(location)).ToList();
		for (int start = 0; start < pending.Count; start += WorkerCount)
		{
			var batch = pending.Skip(start).Take(WorkerCount).ToArray();
			var jobs = batch.Select(location => Task.Run(() =>
				(location, heights: GenerateHeightMapData(location)))).ToArray();
			var results = await Task.WhenAll(jobs);

			var currentCenter = data.GetRegionLocation(player.GlobalPosition);
			foreach (var (location, heights) in results)
			{
				if (loadedRegions.Contains(location) || !IsRequiredBy(currentCenter, location))
					continue;
				CommitRegion(data, location, heights);
				mapsChanged = true;
			}

			if (mapsChanged)
			{
				data.UpdateMaps();
				mapsChanged = false;
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
			}
		}

		regionGenerationRunning = false;
		var latestCenter = data.GetRegionLocation(player.GlobalPosition);
		if (latestCenter != desiredCenter)
		{
			lastCenter = new Vector2I(int.MinValue, int.MinValue);
			UpdateRegions(player.GlobalPosition);
		}
		else
			EmitSignal(SignalName.TerrainRegionsChanged);
	}

	private void PlaceActorsOnTerrain(Terrain3DData data)
	{
		var playerHeight = data.GetHeight(player.GlobalPosition);
		if (!double.IsNaN(playerHeight))
			player.GlobalPosition = new Vector3(player.GlobalPosition.X, (float)playerHeight + 2.0f, player.GlobalPosition.Z);

		var enemy = GetNode<CharacterBody3D>("Enemy");
		var enemyHeight = data.GetHeight(enemy.GlobalPosition);
		if (!double.IsNaN(enemyHeight))
			enemy.GlobalPosition = new Vector3(enemy.GlobalPosition.X, (float)enemyHeight + 2.0f, enemy.GlobalPosition.Z);
	}

	private void CommitRegion(Terrain3DData data, Vector2I location, byte[] heights)
	{
		var region = data.AddRegionBlank(location, false);
		if (region == null)
		{
			GD.PushWarning($"Could not add Terrain3D region {location}.");
			return;
		}
		var image = Image.CreateFromData(RegionResolution, RegionResolution, false, Image.Format.Rf, heights);
		region.HeightMap = image;
		region.CalcHeightRange();
		loadedRegions.Add(location);
		GD.Print($"Generated region: {location}, height range: {region.HeightRange}");
	}

	private static bool IsRequiredBy(Vector2I center, Vector2I location)
	{
		int dx = location.X - center.X;
		int dz = location.Y - center.Y;
		return location.X >= RegionMapMin && location.X <= RegionMapMax &&
			location.Y >= RegionMapMin && location.Y <= RegionMapMax &&
			dx * dx + dz * dz <= CircleRadius * CircleRadius;
	}

	// ---------------------------------------------------------
	// REGION GENERATION
	// ---------------------------------------------------------

	private byte[] GenerateHeightMapData(Vector2I location)
	{
		var pixels = new byte[RegionResolution * RegionResolution * sizeof(float)];

		float offsetX = location.X * RegionSize;
		float offsetZ = location.Y * RegionSize;
		float sampleSpacing = RegionSize / (float)RegionResolution;

		for (int x = 0; x < RegionResolution; x++)
		{
			for (int z = 0; z < RegionResolution; z++)
			{
				float height = SampleNoise(
					offsetX + x * sampleSpacing,
					offsetZ + z * sampleSpacing
				);

				height *= NoiseAmplitudeMeters;
				int index = (z * RegionResolution + x) * sizeof(float);
				BitConverter.TryWriteBytes(pixels.AsSpan(index, sizeof(float)), height);
			}
		}

		return pixels;
	}

	// Pure C# noise keeps worker tasks away from Godot Resource APIs.
	private static float SampleNoise(float worldX, float worldZ)
	{
		float sampleX = worldX * NoiseFrequency;
		float sampleZ = worldZ * NoiseFrequency;
		int x0 = (int)Math.Floor(sampleX);
		int z0 = (int)Math.Floor(sampleZ);
		float tx = Smooth(sampleX - x0);
		float tz = Smooth(sampleZ - z0);
		float a = HashNoise(x0, z0);
		float b = HashNoise(x0 + 1, z0);
		float c = HashNoise(x0, z0 + 1);
		float d = HashNoise(x0 + 1, z0 + 1);
		float top = a + (b - a) * tx;
		float bottom = c + (d - c) * tx;
		return top + (bottom - top) * tz;
	}

	private static float Smooth(float value) => value * value * (3f - 2f * value);

	private static float HashNoise(int x, int z)
	{
		uint hash = unchecked((uint)x * 0x8da6b343u ^ (uint)z * 0xd8163841u ^ (uint)WorldSeed * 0xcb1ab31fu);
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
