using CommandLine;
using GEHistoricalImagery;

namespace GEHistoricalImagery.Cli;

[Verb("download", HelpText = "Download historical imagery to a single GeoTiff")]
internal class Download : FileDownloadVerb
{
	[Option('o', "output", HelpText = "Output GeoTiff save location", MetaValue = "out.tif", Required = true)]
	public override string? SavePath { get; set; }

	[Option("scale", HelpText = "Geo transform scale factor", MetaValue = "S", Default = 1d)]
	public double ScaleFactor { get; set; }

	[Option("offset-x", HelpText = "Geo transform X offset", MetaValue = "X", Default = 0d)]
	public double OffsetX { get; set; }

	[Option("offset-y", HelpText = "Geo transform Y offset", MetaValue = "Y", Default = 0d)]
	public double OffsetY { get; set; }

	[Option("scale-first", HelpText = "Perform scaling before offsetting X and Y", Default = false)]
	public bool ScaleFirst { get; set; }

	[Option("save-parallel", HelpText = "(Default: ALL_CPUS) Number of threads used when saving the GeoTiff", MetaValue = "N")]
	public int SaveParallelism { get; set; }

	private DownloadStage? _consoleStage;
	private bool _consoleStageHasProgress;

	public override async Task RunAsync()
	{
		if (AnyFileDownloadErrors())
			return;

		FileInfo saveFile;
		try
		{
			//Try to create the output file so any problems will cause early failure
			saveFile = new FileInfo(PathHelper.ReplaceUnixHomeDir(SavePath!));
			saveFile.Create().Dispose();
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Error saving file {SavePath}");
			Console.Error.WriteLine($"\t{ex.Message}");
			return;
		}

		var job = new DownloadJob
		{
			Region = Region,
			Dates = Dates!.ToArray(),
			OutputPath = saveFile.FullName,
			Provider = Provider,
			ZoomLevel = ZoomLevel,
			DownloadParallelism = ConcurrentDownload,
			SaveParallelism = SaveParallelism,
			ExactMatch = ExactMatch,
			LayerDate = LayerDate,
			TargetSpatialReference = TargetSpatialReference,
			CacheDir = CacheDir,
			ScaleFactor = ScaleFactor,
			OffsetX = OffsetX,
			OffsetY = OffsetY,
			ScaleFirst = ScaleFirst
		};

		var service = new DownloadService();
		await service.RunAsync(job, new InlineProgress<DownloadProgress>(ReportDownloadProgress));
	}

	private void ReportDownloadProgress(DownloadProgress update)
	{
		if (update.Warning is not null)
			Console.Error.WriteLine($"{Environment.NewLine}{update.Warning}");

		if (update.Stage == DownloadStage.Completed)
		{
			if (_consoleStageHasProgress)
				ReplaceProgress($"Done!{Environment.NewLine}");

			Console.WriteLine($"{update.DownloadedTiles} out of {update.TotalTiles} downloaded");
			_consoleStage = null;
			_consoleStageHasProgress = false;
			return;
		}

		if (_consoleStage != update.Stage)
		{
			if (_consoleStageHasProgress)
				ReplaceProgress($"Done!{Environment.NewLine}");

			Console.Write($"{update.Status ?? GetStageText(update.Stage)}: ");
			_consoleStage = update.Stage;
			_consoleStageHasProgress = true;
		}

		ReportProgress(update.Progress);
	}

	private static string GetStageText(DownloadStage stage) => stage switch
	{
		DownloadStage.FindingTiles => "Finding Tiles Inside Region",
		DownloadStage.DownloadingTiles => "Grabbing Image Tiles",
		DownloadStage.SavingImage => "Saving Image",
		_ => stage.ToString()
	};

	private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
	{
		public void Report(T value) => handler(value);
	}
}
