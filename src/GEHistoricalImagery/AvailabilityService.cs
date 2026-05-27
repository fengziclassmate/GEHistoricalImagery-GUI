using LibEsri;
using LibEsri.Geometry;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GEHistoricalImagery;

public sealed class AvailabilityService
{
	private const int CACHE_VERSION = 1;

	public async Task<IReadOnlyList<AvailableDateOption>> QueryAsync(
		AvailabilityQuery query,
		IProgress<AvailabilityQueryProgress>? progress = null,
		CancellationToken cancellationToken = default)
	{
		ValidateQuery(query);

		var cacheKey = CreateCacheKey(query);
		if (!query.RefreshAvailabilityCache && TryReadCachedOptions(query, cacheKey, progress, out var cachedOptions))
			return cachedOptions;

		var options = query.Provider is Provider.Wayback
			? query.WaybackLayerDate
				? await QueryWaybackLayerDatesAsync(query, progress, cancellationToken)
				: await QueryWaybackCaptureDatesAsync(query, progress, cancellationToken)
			: await QueryTimeMachineDatesAsync(query, progress, cancellationToken);

		WriteCachedOptions(query, cacheKey, options, progress);
		return options;
	}

	private static void ValidateQuery(AvailabilityQuery query)
	{
		ArgumentNullException.ThrowIfNull(query);

		if (query.ZoomLevel is < 1 or > 23)
			throw new ArgumentOutOfRangeException(nameof(query), $"Zoom level must be between 1 and 23. Value: {query.ZoomLevel}");
	}

	private static async Task<IReadOnlyList<AvailableDateOption>> QueryTimeMachineDatesAsync(
		AvailabilityQuery query,
		IProgress<AvailabilityQueryProgress>? progress,
		CancellationToken cancellationToken)
	{
		var root = await DbRoot.CreateAsync(Database.TimeMachine, query.CacheDir);
		var tiles = EnumerateTiles<KeyholeTile, Wgs1984>(query.Region, query.ZoomLevel, "Finding TM tiles", progress, cancellationToken).ToArray();

		progress?.Report(new AvailabilityQueryProgress
		{
			Status = $"Reading TM dates from {tiles.Length:N0} tiles",
			Progress = 0,
			TotalItems = tiles.Length
		});

		long processed = 0;
		var processor = new ParallelProcessor<TileDates>(NormalizeParallelism(query.Parallelism));
		var tileDates = new List<TileDates>(tiles.Length);
		await foreach (var result in processor.EnumerateResults(tiles.Select(ReadTileDates), cancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();
			tileDates.Add(result);
			var done = Interlocked.Increment(ref processed);
			progress?.Report(new AvailabilityQueryProgress
			{
				Status = $"Reading TM dates {done:N0}/{tiles.Length:N0}",
				Progress = tiles.Length == 0 ? 1 : done / (double)tiles.Length,
				ProcessedItems = done,
				TotalItems = tiles.Length
			});
		}

		return BuildOptions(tileDates, tiles.Length, "TM");

		async Task<TileDates> ReadTileDates(KeyholeTile tile)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (await root.GetNodeAsync(tile) is not TileNode node)
				return TileDates.Empty;

			var dates = node.GetAllDatedTiles()
				.Select(t => t.Date)
				.Where(date => date != default)
				.Distinct()
				.ToArray();

			return new TileDates(dates);
		}
	}

	private static async Task<IReadOnlyList<AvailableDateOption>> QueryWaybackCaptureDatesAsync(
		AvailabilityQuery query,
		IProgress<AvailabilityQueryProgress>? progress,
		CancellationToken cancellationToken)
	{
		var wayBack = await WayBack.CreateAsync(query.CacheDir);
		var region = query.Region.ToWebMercator();
		var tiles = EnumerateTiles<EsriTile, WebMercator>(region, query.ZoomLevel, "Finding Wayback tiles", progress, cancellationToken).ToArray();

		progress?.Report(new AvailabilityQueryProgress
		{
			Status = $"Reading Wayback capture dates from {tiles.Length:N0} tiles",
			Progress = 0,
			TotalItems = tiles.Length
		});

		long processed = 0;
		var processor = new ParallelProcessor<TileDates>(NormalizeParallelism(query.Parallelism));
		var tileDates = new List<TileDates>(tiles.Length);
		await foreach (var result in processor.EnumerateResults(tiles.Select(ReadTileDates), cancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();
			tileDates.Add(result);
			var done = Interlocked.Increment(ref processed);
			progress?.Report(new AvailabilityQueryProgress
			{
				Status = $"Reading Wayback capture dates {done:N0}/{tiles.Length:N0}",
				Progress = tiles.Length == 0 ? 1 : done / (double)tiles.Length,
				ProcessedItems = done,
				TotalItems = tiles.Length
			});
		}

		return BuildOptions(tileDates, tiles.Length, "Wayback capture");

		async Task<TileDates> ReadTileDates(EsriTile tile)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var dates = new List<DateOnly>();
			await foreach (var datedTile in wayBack.GetDatesAsync(tile))
			{
				cancellationToken.ThrowIfCancellationRequested();
				dates.Add(datedTile.CaptureDate);
			}

			return new TileDates(dates.Distinct().ToArray());
		}
	}

	private static async Task<IReadOnlyList<AvailableDateOption>> QueryWaybackLayerDatesAsync(
		AvailabilityQuery query,
		IProgress<AvailabilityQueryProgress>? progress,
		CancellationToken cancellationToken)
	{
		var wayBack = await WayBack.CreateAsync(query.CacheDir);
		var region = query.Region.ToWebMercator();
		var tiles = EnumerateTiles<EsriTile, WebMercator>(region, query.ZoomLevel, "Finding Wayback tiles", progress, cancellationToken).ToArray();
		var layers = wayBack.Layers.OrderByDescending(layer => layer.Date).ToArray();

		progress?.Report(new AvailabilityQueryProgress
		{
			Status = $"Checking {layers.Length:N0} Wayback layers",
			Progress = 0,
			TotalItems = layers.Length
		});

		long processed = 0;
		var processor = new ParallelProcessor<LayerDates>(Math.Min(NormalizeParallelism(query.Parallelism), 10));
		var layerDates = new List<LayerDates>(layers.Length);
		await foreach (var result in processor.EnumerateResults(layers.Select(ReadLayerAvailability), cancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();
			layerDates.Add(result);
			var done = Interlocked.Increment(ref processed);
			progress?.Report(new AvailabilityQueryProgress
			{
				Status = $"Checking Wayback layers {done:N0}/{layers.Length:N0}",
				Progress = layers.Length == 0 ? 1 : done / (double)layers.Length,
				ProcessedItems = done,
				TotalItems = layers.Length
			});
		}

		return layerDates
			.Where(d => d.AvailableTiles > 0)
			.GroupBy(d => d.Date)
			.Select(g => new AvailableDateOption(g.Key, g.Max(d => d.AvailableTiles), tiles.Length, "Wayback layer"))
			.OrderByDescending(o => o.Date)
			.ToArray();

		async Task<LayerDates> ReadLayerAvailability(Layer layer)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var dateRegions = await wayBack.GetDateRegionsAsync(layer, region, query.ZoomLevel);
			var availableTiles = CountCoveredTiles(tiles, dateRegions, cancellationToken);
			return new LayerDates(layer.Date, availableTiles);
		}
	}

	private static long CountCoveredTiles(EsriTile[] tiles, DatedRegion[] dateRegions, CancellationToken cancellationToken)
	{
		if (dateRegions.Length == 0)
			return 0;

		long count = 0;
		foreach (var tile in tiles)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (dateRegions.Any(region => region.ContainsTile(tile)))
				count++;
		}

		return count;
	}

	private static IReadOnlyList<AvailableDateOption> BuildOptions(IEnumerable<TileDates> tileDates, long totalTiles, string source)
	{
		var counts = new Dictionary<DateOnly, long>();
		foreach (var tile in tileDates)
		{
			foreach (var date in tile.Dates)
			{
				counts.TryGetValue(date, out var count);
				counts[date] = count + 1;
			}
		}

		return counts
			.Select(kvp => new AvailableDateOption(kvp.Key, kvp.Value, totalTiles, source))
			.OrderByDescending(option => option.Date)
			.ToArray();
	}

	private static IEnumerable<TTile> EnumerateTiles<TTile, TCoordinate>(
		GeoRegion<TCoordinate> region,
		int zoomLevel,
		string status,
		IProgress<AvailabilityQueryProgress>? progress,
		CancellationToken cancellationToken)
		where TTile : ITile<TTile, TCoordinate>
		where TCoordinate : IGeoCoordinate<TCoordinate>
	{
		var allRectStats = region.Polygons.Select(p => p.GetRectangularRegionStats<TTile>(zoomLevel)).ToArray();
		double totalTileCount = allRectStats.Sum(s => s.TileCount);
		long numTilesChecked = 0;

		progress?.Report(new AvailabilityQueryProgress
		{
			Status = status,
			Progress = 0,
			TotalItems = (long)totalTileCount
		});

		for (int i = 0; i < allRectStats.Length; i++)
		{
			var polygon = region.Polygons[i];
			var stats = allRectStats[i];
			var polygonTiles = polygon.EnumerateTiles<TTile>(stats, () =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				var done = ++numTilesChecked;
				progress?.Report(new AvailabilityQueryProgress
				{
					Status = status,
					Progress = totalTileCount == 0 ? 1 : done / totalTileCount,
					ProcessedItems = done,
					TotalItems = (long)totalTileCount
				});
			});
			foreach (var tile in polygonTiles)
				yield return tile;
		}
	}

	private static int NormalizeParallelism(int parallelism)
		=> Math.Clamp(parallelism <= 0 ? Environment.ProcessorCount : parallelism, 1, 100);

	private static string CreateCacheKey(AvailabilityQuery query)
	{
		var builder = new StringBuilder();
		builder.AppendLine($"v={CACHE_VERSION}");
		builder.AppendLine($"provider={query.Provider}");
		builder.AppendLine($"zoom={query.ZoomLevel.ToString(CultureInfo.InvariantCulture)}");
		builder.AppendLine($"waybackLayerDate={query.WaybackLayerDate}");

		foreach (var polygon in query.Region.Polygons)
		{
			builder.AppendLine("polygon");
			foreach (var edge in polygon.Edges)
			{
				builder.Append(edge.Origin.X.ToString("0.##########", CultureInfo.InvariantCulture));
				builder.Append(',');
				builder.AppendLine(edge.Origin.Y.ToString("0.##########", CultureInfo.InvariantCulture));
			}
		}

		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
		return Convert.ToHexString(hash).ToLowerInvariant();
	}

	private static bool TryReadCachedOptions(
		AvailabilityQuery query,
		string cacheKey,
		IProgress<AvailabilityQueryProgress>? progress,
		out IReadOnlyList<AvailableDateOption> options)
	{
		options = Array.Empty<AvailableDateOption>();
		var cacheFile = GetCacheFile(query, cacheKey);
		if (!File.Exists(cacheFile))
			return false;

		try
		{
			var entry = JsonSerializer.Deserialize<AvailabilityCacheEntry>(File.ReadAllText(cacheFile));
			if (entry is null ||
				entry.Version != CACHE_VERSION ||
				entry.Key != cacheKey ||
				DateTimeOffset.UtcNow - entry.CreatedUtc > query.AvailabilityCacheMaxAge)
			{
				return false;
			}

			options = entry.Options
				.Select(o => new AvailableDateOption(o.Date, o.AvailableTiles, o.TotalTiles, o.Source))
				.OrderByDescending(o => o.Date)
				.ToArray();

			progress?.Report(new AvailabilityQueryProgress
			{
				Status = $"Loaded cached dates ({options.Count:N0})",
				Progress = 1,
				ProcessedItems = options.Count,
				TotalItems = options.Count
			});
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static void WriteCachedOptions(
		AvailabilityQuery query,
		string cacheKey,
		IReadOnlyList<AvailableDateOption> options,
		IProgress<AvailabilityQueryProgress>? progress)
	{
		try
		{
			var cacheFile = GetCacheFile(query, cacheKey);
			Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
			var entry = new AvailabilityCacheEntry(
				CACHE_VERSION,
				cacheKey,
				DateTimeOffset.UtcNow,
				options.Select(o => new AvailabilityCacheOption(o.Date, o.AvailableTiles, o.TotalTiles, o.Source)).ToArray());

			File.WriteAllText(cacheFile, JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
			progress?.Report(new AvailabilityQueryProgress
			{
				Status = "Saved date cache",
				Progress = 1,
				ProcessedItems = options.Count,
				TotalItems = options.Count
			});
		}
		catch
		{
			// Cache failures should not block the actual query result.
		}
	}

	private static string GetCacheFile(AvailabilityQuery query, string cacheKey)
	{
		var cacheDir = string.IsNullOrWhiteSpace(query.AvailabilityCacheDir)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GEHistoricalImagery", "availability-cache")
			: PathHelper.ReplaceUnixHomeDir(query.AvailabilityCacheDir);

		return Path.Combine(cacheDir, $"{cacheKey}.json");
	}

	private sealed record TileDates(DateOnly[] Dates)
	{
		public static TileDates Empty { get; } = new([]);
	}

	private sealed record LayerDates(DateOnly Date, long AvailableTiles);
	private sealed record AvailabilityCacheEntry(int Version, string Key, DateTimeOffset CreatedUtc, AvailabilityCacheOption[] Options);
	private sealed record AvailabilityCacheOption(DateOnly Date, long AvailableTiles, long TotalTiles, string Source);
}
