using LibMapCommon;
using LibMapCommon.Geometry;
using System.Globalization;

namespace GEHistoricalImagery;

public sealed record AvailabilityQuery
{
	public required GeoRegion<Wgs1984> Region { get; init; }
	public Provider Provider { get; init; } = Provider.Wayback;
	public int ZoomLevel { get; init; }
	public int Parallelism { get; init; }
	public bool WaybackLayerDate { get; init; }
	public string? CacheDir { get; init; }
	public string? AvailabilityCacheDir { get; init; }
	public bool RefreshAvailabilityCache { get; init; }
	public TimeSpan AvailabilityCacheMaxAge { get; init; } = TimeSpan.FromDays(30);
}

public sealed record AvailableDateOption(DateOnly Date, long AvailableTiles, long TotalTiles, string Source)
{
	public bool IsComplete => AvailableTiles == TotalTiles;
	public double Coverage => TotalTiles == 0 ? 0 : AvailableTiles / (double)TotalTiles;
	public string DisplayText
		=> string.Format(
			CultureInfo.InvariantCulture,
			"{0:yyyy/MM/dd}  |  {1:N0}/{2:N0} tiles  |  {3:P0}  |  {4}",
			Date,
			AvailableTiles,
			TotalTiles,
			Coverage,
			Source);
}

public sealed record AvailabilityQueryProgress
{
	public required string Status { get; init; }
	public double Progress { get; init; }
	public long ProcessedItems { get; init; }
	public long TotalItems { get; init; }
}
