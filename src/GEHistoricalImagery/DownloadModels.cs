using LibMapCommon;
using LibMapCommon.Geometry;

namespace GEHistoricalImagery;

public enum DownloadStage
{
	FindingTiles,
	DownloadingTiles,
	SavingImage,
	Completed
}

public sealed record DownloadJob
{
	public required GeoRegion<Wgs1984> Region { get; init; }
	public required IReadOnlyList<DateOnly> Dates { get; init; }
	public required string OutputPath { get; init; }
	public Provider Provider { get; init; } = Provider.TM;
	public int ZoomLevel { get; init; }
	public int DownloadParallelism { get; init; }
	public int SaveParallelism { get; init; }
	public bool ExactMatch { get; init; }
    public DateMatchType DateMatch { get; init; } = DateMatchType.Closest;
    public string OutputFormat { get; init; } = "GTiff";
    public IReadOnlyDictionary<string, string> CreationOptions { get; init; } = new Dictionary<string, string>();
	public bool LayerDate { get; init; }
	public string? TargetSpatialReference { get; init; }
	public string? CacheDir { get; init; }
	public double ScaleFactor { get; init; } = 1d;
	public double OffsetX { get; init; }
	public double OffsetY { get; init; }
	public bool ScaleFirst { get; init; }
}

public sealed record DownloadProgress
{
	public required DownloadStage Stage { get; init; }
	public double Progress { get; init; }
	public long ProcessedTiles { get; init; }
	public long DownloadedTiles { get; init; }
	public long TotalTiles { get; init; }
	public string? Status { get; init; }
	public string? Warning { get; init; }
}

public sealed record DownloadResult
{
	public required string OutputPath { get; init; }
	public long TotalTiles { get; init; }
	public long DownloadedTiles { get; init; }
	public bool Saved { get; init; }
}
