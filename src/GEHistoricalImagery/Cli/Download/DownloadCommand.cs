using CommandLine;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;

namespace GEHistoricalImagery.Cli.Download;

[Verb("download", HelpText = "Download historical imagery to a single raster image")]
internal partial class DownloadCommand : FileDownloadVerb
{
	[Option('o', "output", HelpText = "Output raster image save location", MetaValue = "<file.ext>", Required = true)]
	public override string? SavePath { get; set; }

	[Option("of", HelpText = "GDAL raster file output format", Default = "GTiff", MetaValue = "<FORMAT>")]
	public string? OutputFormat { get; set; }

	[Option("co", HelpText = "GDAL raster file creation options", MetaValue = "<NAME>=<VALUE>")]
	public IEnumerable<string>? CreationOptions { get; set; }

	[Option("scale", HelpText = "Geo transform scale factor", MetaValue = "<S>", Default = 1d)]
	public double ScaleFactor { get; set; } = 1.0;

	[Option("offset-x", HelpText = "Geo transform X offset", MetaValue = "<X>", Default = 0d)]
	public double OffsetX { get; set; }

	[Option("offset-y", HelpText = "Geo transform Y offset", MetaValue = "<Y>", Default = 0d)]
	public double OffsetY { get; set; }

	[Option("scale-first", HelpText = "Perform scaling before offsetting X and Y", Default = false)]
	public bool ScaleFirst { get; set; }

    private readonly Dictionary<string, string> _creationOptions = new();

    protected override IEnumerable<string> GetValidationErrors()
    {
        foreach (var error in base.GetValidationErrors())
            yield return error;
        using var driver = Gdal.GetDriverByName(OutputFormat ?? "GTiff");
        if (driver is null)
            yield return $"Output format {OutputFormat} is not supported.";
        _creationOptions.Clear();
        foreach (var option in CreationOptions ?? [])
        {
            var pair = option.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace))
                yield return $"Invalid creation option: {option}";
            else
                _creationOptions[pair[0]] = pair[1];
        }
    }

    public override async Task RunAsync()
    {
        if (AnyValidationErrors()) return;
        DownloadStage? previousStage = null;
        var progress = new InlineProgress<DownloadProgress>(update =>
        {
            if (Quiet) return;
            if (previousStage != update.Stage)
            {
                ProgressWriter.Instance.EndProgress();
                ProgressWriter.Instance.BeginProgress((update.Status ?? update.Stage.ToString()) + ": ");
                previousStage = update.Stage;
            }
            if (update.Warning is not null) Console.Error.WriteLine(update.Warning);
            ProgressWriter.Instance.ReportProgress(update.Progress);
        });
        try
        {
            var result = await new DownloadService().RunAsync(new DownloadJob
            {
                Region = Region,
                Dates = Dates!.ToArray(),
                OutputPath = SavePath!,
                Provider = Provider,
                ZoomLevel = ZoomLevel,
                DownloadParallelism = ConcurrentDownload,
                SaveParallelism = ConcurrentDownload,
                DateMatch = DateMatch,
                ExactMatch = ExactMatch,
                LayerDate = LayerDate,
                TargetSpatialReference = TargetSpatialReference,
                CacheDir = CacheDir,
                ScaleFactor = ScaleFactor,
                OffsetX = OffsetX,
                OffsetY = OffsetY,
                ScaleFirst = ScaleFirst,
                OutputFormat = OutputFormat ?? "GTiff",
                CreationOptions = _creationOptions
            }, progress);
            Console.Error.WriteLine($"{result.DownloadedTiles} out of {result.TotalTiles} downloaded");
        }
        finally
        {
            if (!Quiet) ProgressWriter.Instance.EndProgress();
            Region.Dispose();
        }
    }
}
