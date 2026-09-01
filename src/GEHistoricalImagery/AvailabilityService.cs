using LibEsri;
using LibEsri.Geometry;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GEHistoricalImagery;

public sealed partial class AvailabilityService
{
    private const int CACHE_VERSION = 3;

    public async Task<IReadOnlyList<AvailableDateOption>> QueryAsync(
        AvailabilityQuery query,
        IProgress<AvailabilityQueryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateQuery(query);
        cancellationToken.ThrowIfCancellationRequested();
        GdalLib.Register();

        var cacheKey = CreateCacheKey(query);
        if (!query.RefreshAvailabilityCache && TryReadCachedOptions(query, cacheKey, progress, out var cachedOptions))
            return cachedOptions;

        var options = query.Provider is Provider.Wayback
            ? query.WaybackLayerDate
                ? await QueryWaybackLayerDatesAsync(query, progress, cancellationToken)
                : await QueryWaybackCaptureDatesAsync(query, progress, cancellationToken)
            : await QueryTimeMachineDatesAsync(query, progress, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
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
        var root = await DbRoot.CreateAsync(Database.TimeMachine, ResolveOptionalHttpCache(query.CacheDir), query.RefreshAvailabilityCache, cancellationToken);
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
        var wayBack = await WayBack.CreateAsync(ResolveOptionalHttpCache(query.CacheDir), query.RefreshAvailabilityCache, cancellationToken);
        using var region = query.Region.Transform<WebMercator>();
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
        var wayBack = await WayBack.CreateAsync(ResolveOptionalHttpCache(query.CacheDir), query.RefreshAvailabilityCache, cancellationToken);
        using var region = query.Region.Transform<WebMercator>();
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
            var datesOnLayer = await wayBack.GetDatesOnLayerAsync(layer, region, query.ZoomLevel);
            var covered = new HashSet<int>();
            foreach (var dateOnLayer in datesOnLayer)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var datedRegion = await wayBack.GetDatedRegionAsync(dateOnLayer, region);
                if (datedRegion is null)
                    continue;
                using var geometry = datedRegion.GetMultiPolygon();
                for (int index = 0; index < tiles.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (covered.Contains(index)) continue;
                    using var tileGeometry = OSGeo.OGR.OgrExtensions.GetPolygon(tiles[index]);
                    if (tileGeometry.Intersects(geometry)) covered.Add(index);
                }
                if (covered.Count == tiles.Length) break;
            }
            // The UI uses this date as a layer identifier, never a capture date.
            return new LayerDates(layer.Date, covered.Count);
        }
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
        where TTile : IGeoTile<TTile, TCoordinate>
        where TCoordinate : IGeoCoordinate<TCoordinate>
    {
        var estimatedTotal = region.GetRectangularRegionStats<TTile>(zoomLevel).TileCount;
        var tileProgress = new InlineProgress<double>(value =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            progress?.Report(new AvailabilityQueryProgress
            {
                Status = status,
                Progress = value,
                ProcessedItems = (long)Math.Round(value * estimatedTotal),
                TotalItems = estimatedTotal
            });
        });

        foreach (var tile in region.EnumerateTiles<TTile>(zoomLevel, tileProgress).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return tile;
        }
    }

    private static int NormalizeParallelism(int parallelism)
        => Math.Clamp(parallelism <= 0 ? Environment.ProcessorCount : parallelism, 1, 100);

    internal static string CreateCacheKey(AvailabilityQuery query)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"v={CACHE_VERSION}");
        builder.AppendLine($"provider={query.Provider}");
        builder.AppendLine($"zoom={query.ZoomLevel.ToString(CultureInfo.InvariantCulture)}");
        builder.AppendLine($"waybackLayerDate={query.WaybackLayerDate}");

        builder.AppendLine(query.Region.WKT);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static bool TryReadCachedOptions(
        AvailabilityQuery query,
        string cacheKey,
        IProgress<AvailabilityQueryProgress>? progress,
        out IReadOnlyList<AvailableDateOption> options)
    {
        options = Array.Empty<AvailableDateOption>();
        try
        {
            var cacheFile = GetCacheFile(query, cacheKey);
            if (!File.Exists(cacheFile)) return false;
            var entry = JsonSerializer.Deserialize(File.ReadAllText(cacheFile), AvailabilityJsonContext.Default.AvailabilityCacheEntry);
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

    internal static void WriteCachedOptions(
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

            var temporaryFile = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryFile, JsonSerializer.Serialize(entry, AvailabilityJsonContext.Default.AvailabilityCacheEntry));
                File.Move(temporaryFile, cacheFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryFile)) File.Delete(temporaryFile);
            }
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
        var cacheDir = CachePaths.ResolveAvailabilityCacheDir(query.AvailabilityCacheDir);

        return Path.Combine(cacheDir, $"{cacheKey}.json");
    }

    private static string? ResolveOptionalHttpCache(string? cacheDir)
        => cacheDir is null ? null : CachePaths.ResolveHttpCacheDir(cacheDir);

    private sealed record TileDates(DateOnly[] Dates)
    {
        public static TileDates Empty { get; } = new([]);
    }

    private sealed record LayerDates(DateOnly Date, long AvailableTiles);
    private sealed record AvailabilityCacheEntry(int Version, string Key, DateTimeOffset CreatedUtc, AvailabilityCacheOption[] Options);
    private sealed record AvailabilityCacheOption(DateOnly Date, long AvailableTiles, long TotalTiles, string Source);

    [JsonSerializable(typeof(AvailabilityCacheEntry))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    private sealed partial class AvailabilityJsonContext : JsonSerializerContext;
}
