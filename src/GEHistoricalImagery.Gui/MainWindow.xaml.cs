using LibEsri;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;
using System.Globalization;
using System.IO;
using System.Windows;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Forms = System.Windows.Forms;

namespace GEHistoricalImagery.Gui;

public partial class MainWindow : Window
{
	private CancellationTokenSource? _cancellationTokenSource;

	public MainWindow()
	{
		InitializeComponent();

		ProviderComboBox.ItemsSource = Enum.GetValues<Provider>();
		ProviderComboBox.SelectedItem = Provider.Wayback;
		OutputFolderTextBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
	}

	private void BrowseRegion_Click(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Filter = "Region files (*.shp;*.zip;*.kml;*.kmz)|*.shp;*.zip;*.kml;*.kmz|All files (*.*)|*.*",
			Title = "Select region file"
		};

		if (dialog.ShowDialog(this) != true)
			return;

		try
		{
			RegionFileTextBox.Text = dialog.FileName;
			var options = RegionFileLoader.LoadOptions(dialog.FileName).ToArray();
			RegionOptionComboBox.ItemsSource = options;
			RegionOptionComboBox.SelectedIndex = options.Length > 0 ? 0 : -1;
			AvailableDatesListBox.ItemsSource = null;
			AvailableDatesSummaryTextBlock.Text = "Query dates for the selected AOI";
			AppendLog($"Loaded {options.Length} region option(s) from {dialog.FileName}");
		}
		catch (Exception ex)
		{
			RegionFileTextBox.Text = "";
			RegionOptionComboBox.ItemsSource = null;
			ShowError(ex.Message);
		}
	}

	private void RegionOptionComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
	{
		if (RegionOptionComboBox.SelectedItem is RegionFileOption option)
			UpdateCoordinateBoxes(option.Region);
	}

	private void BrowseOutput_Click(object sender, RoutedEventArgs e)
	{
		using var dialog = new Forms.FolderBrowserDialog
		{
			Description = "Select output folder",
			UseDescriptionForTitle = true,
			SelectedPath = Directory.Exists(OutputFolderTextBox.Text)
				? OutputFolderTextBox.Text
				: Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
		};

		if (dialog.ShowDialog() == Forms.DialogResult.OK)
			OutputFolderTextBox.Text = dialog.SelectedPath;
	}

	private async void Start_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			var jobs = CreateJobs().ToArray();
			if (jobs.Length == 0)
			{
				ShowError("No download jobs were created.");
				return;
			}

			_cancellationTokenSource = new CancellationTokenSource();
			SetRunningState(true);
			ProgressBar.Value = 0;

			var service = new DownloadService();
			foreach (var job in jobs)
			{
				_cancellationTokenSource.Token.ThrowIfCancellationRequested();

				if (File.Exists(job.OutputPath))
				{
					AppendLog($"Skipping existing file: {job.OutputPath}");
					continue;
				}

				AppendLog($"Starting: {job.OutputPath}");
				var progress = new Progress<DownloadProgress>(ReportProgress);
				var result = await service.RunAsync(job, progress, _cancellationTokenSource.Token);
				AppendLog(result.Saved
					? $"Saved {result.DownloadedTiles:N0}/{result.TotalTiles:N0} tiles: {result.OutputPath}"
					: $"No imagery downloaded for: {result.OutputPath}");
			}

			StatusTextBlock.Text = "Completed";
			AppendLog("All queued jobs finished.");
		}
		catch (OperationCanceledException)
		{
			StatusTextBlock.Text = "Cancelled";
			AppendLog("Cancelled.");
		}
		catch (Exception ex)
		{
			StatusTextBlock.Text = "Failed";
			ShowError(ex.Message);
		}
		finally
		{
			SetRunningState(false);
			_cancellationTokenSource?.Dispose();
			_cancellationTokenSource = null;
		}
	}

	private void Cancel_Click(object sender, RoutedEventArgs e)
		=> _cancellationTokenSource?.Cancel();

	private async void QueryDates_Click(object sender, RoutedEventArgs e)
		=> await QueryDatesAsync(refreshCache: false);

	private async void RefreshDates_Click(object sender, RoutedEventArgs e)
		=> await QueryDatesAsync(refreshCache: true);

	private async Task QueryDatesAsync(bool refreshCache)
	{
		try
		{
			var query = new AvailabilityQuery
			{
				Region = GetRegion(),
				Provider = (Provider)(ProviderComboBox.SelectedItem ?? Provider.Wayback),
				ZoomLevel = ParsePositiveInt(ZoomTextBox.Text, "Zoom"),
				Parallelism = ParsePositiveInt(DownloadParallelTextBox.Text, "Downloads"),
				WaybackLayerDate = LayerDateCheckBox.IsChecked == true,
				RefreshAvailabilityCache = refreshCache
			};

			_cancellationTokenSource = new CancellationTokenSource();
			SetRunningState(true);
			ProgressBar.Value = 0;
			AvailableDatesListBox.ItemsSource = null;
			AvailableDatesSummaryTextBlock.Text = "Querying...";
			AppendLog(refreshCache
				? $"Refreshing available dates for {query.Provider} at z{query.ZoomLevel}."
				: $"Querying available dates for {query.Provider} at z{query.ZoomLevel}; cache will be used when available.");

			var service = new AvailabilityService();
			var progress = new Progress<AvailabilityQueryProgress>(ReportAvailabilityProgress);
			var dates = await service.QueryAsync(query, progress, _cancellationTokenSource.Token);

			AvailableDatesListBox.ItemsSource = dates;
			AvailableDatesSummaryTextBlock.Text = dates.Count == 0
				? "No available dates found"
				: $"{dates.Count:N0} available date(s), {dates.Count(d => d.IsComplete):N0} complete";
			StatusTextBlock.Text = "Dates Ready";
			AppendLog(dates.Count == 0
				? "No available dates found for this AOI and zoom."
				: $"Found {dates.Count:N0} available date(s). Select one or more and click Use Selected.");
		}
		catch (OperationCanceledException)
		{
			StatusTextBlock.Text = "Cancelled";
			AppendLog("Date query cancelled.");
		}
		catch (Exception ex)
		{
			StatusTextBlock.Text = "Failed";
			ShowError(ex.Message);
		}
		finally
		{
			SetRunningState(false);
			_cancellationTokenSource?.Dispose();
			_cancellationTokenSource = null;
		}
	}

	private void UseSelectedDates_Click(object sender, RoutedEventArgs e)
		=> UseSelectedAvailableDates();

	private void AvailableDatesListBox_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
		=> UseSelectedAvailableDates();

	private void Estimate_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			var region = GetRegion();
			var zoom = ParsePositiveInt(ZoomTextBox.Text, "Zoom");
			var provider = (Provider)(ProviderComboBox.SelectedItem ?? Provider.Wayback);

			TileStats stats = provider is Provider.Wayback
				? region.ToWebMercator().GetRectangularRegionStats<EsriTile>(zoom)
				: region.GetRectangularRegionStats<KeyholeTile>(zoom);

			var pixelsX = stats.NumColumns * 256L;
			var pixelsY = stats.NumRows * 256L;
			var rawGb = pixelsX * pixelsY * 3d / 1024 / 1024 / 1024;

			AppendLog($"Estimate: {stats.TileCount:N0} tiles, {pixelsX:N0} x {pixelsY:N0} px, about {rawGb:N2} GB raw RGB per output.");
		}
		catch (Exception ex)
		{
			ShowError(ex.Message);
		}
	}

	private IEnumerable<DownloadJob> CreateJobs()
	{
		var region = GetRegion();
		var dates = ParseDates(DatesTextBox.Text).ToArray();
		var zoom = ParsePositiveInt(ZoomTextBox.Text, "Zoom");
		var downloadParallelism = ParsePositiveInt(DownloadParallelTextBox.Text, "Downloads");
		var saveParallelism = ParsePositiveInt(SaveParallelTextBox.Text, "Save threads");
		var provider = (Provider)(ProviderComboBox.SelectedItem ?? Provider.Wayback);
		var outputFolder = OutputFolderTextBox.Text.Trim();

		if (!Directory.Exists(outputFolder))
			Directory.CreateDirectory(outputFolder);

		var prefix = string.IsNullOrWhiteSpace(FilePrefixTextBox.Text)
			? "imagery"
			: SanitizeFileName(FilePrefixTextBox.Text.Trim());

		foreach (var date in dates)
		{
			var outputPath = Path.Combine(outputFolder, $"{prefix}_{provider}_{date:yyyyMMdd}_z{zoom}.tif");
			yield return new DownloadJob
			{
				Region = region,
				Dates = [date],
				OutputPath = outputPath,
				Provider = provider,
				ZoomLevel = zoom,
				DownloadParallelism = downloadParallelism,
				SaveParallelism = saveParallelism,
				ExactMatch = ExactDateCheckBox.IsChecked == true,
				LayerDate = provider is Provider.Wayback && LayerDateCheckBox.IsChecked == true
			};
		}
	}

	private GeoRegion<Wgs1984> GetRegion()
	{
		if (RegionOptionComboBox.SelectedItem is RegionFileOption option)
			return option.Region;

		var lowerLeft = ParseCoordinate(LowerLeftTextBox.Text, "Lower-left");
		var upperRight = ParseCoordinate(UpperRightTextBox.Text, "Upper-right");

		var llX = lowerLeft.Longitude;
		var llY = lowerLeft.Latitude;
		var urX = upperRight.Longitude;
		var urY = upperRight.Latitude;
		if (urX < llX)
			urX += 360;

		return GeoRegion<Wgs1984>.Create(
			new Wgs1984(llY, llX),
			new Wgs1984(urY, llX),
			new Wgs1984(urY, urX),
			new Wgs1984(llY, urX));
	}

	private void UpdateCoordinateBoxes(GeoRegion<Wgs1984> region)
	{
		LowerLeftTextBox.Text = FormatCoordinate(region.MinY, region.LeftMostX);
		UpperRightTextBox.Text = FormatCoordinate(region.MaxY, region.RightMostX);
		AppendLog($"AOI bounds: {LowerLeftTextBox.Text} to {UpperRightTextBox.Text}");
	}

	private static string FormatCoordinate(double latitude, double longitude)
		=> string.Format(CultureInfo.InvariantCulture, "{0:0.##########},{1:0.##########}", latitude, longitude);

	private static Wgs1984 ParseCoordinate(string text, string fieldName)
	{
		var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length != 2 ||
			!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
			!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
		{
			throw new FormatException($"{fieldName} must be formatted as latitude,longitude.");
		}

		return new Wgs1984(lat, lon);
	}

	private static IEnumerable<DateOnly> ParseDates(string text)
	{
		var tokens = text.Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		foreach (var token in tokens)
		{
			if (!DateOnly.TryParse(token, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				throw new FormatException($"Invalid date: {token}");

			yield return date;
		}
	}

	private static int ParsePositiveInt(string text, string fieldName)
	{
		if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0)
			throw new FormatException($"{fieldName} must be a positive integer.");

		return value;
	}

	private static string SanitizeFileName(string value)
	{
		foreach (var c in Path.GetInvalidFileNameChars())
			value = value.Replace(c, '_');
		return value;
	}

	private void ReportProgress(DownloadProgress progress)
	{
		ProgressBar.Value = Math.Clamp(progress.Progress, 0, 1);
		StatusTextBlock.Text = progress.Status ?? progress.Stage.ToString();

		if (progress.Warning is not null)
			AppendLog(progress.Warning);
	}

	private void ReportAvailabilityProgress(AvailabilityQueryProgress progress)
	{
		ProgressBar.Value = Math.Clamp(progress.Progress, 0, 1);
		StatusTextBlock.Text = progress.Status;
	}

	private void SetRunningState(bool isRunning)
	{
		StartButton.IsEnabled = !isRunning;
		QueryDatesButton.IsEnabled = !isRunning;
		RefreshDatesButton.IsEnabled = !isRunning;
		UseDatesButton.IsEnabled = !isRunning;
		CancelButton.IsEnabled = isRunning;
	}

	private void UseSelectedAvailableDates()
	{
		var selectedDates = AvailableDatesListBox.SelectedItems
			.OfType<AvailableDateOption>()
			.OrderBy(option => option.Date)
			.ToArray();

		if (selectedDates.Length == 0)
		{
			ShowError("Select one or more available dates first.");
			return;
		}

		DatesTextBox.Text = string.Join(", ", selectedDates.Select(option => option.Date.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)));
		AvailableDatesSummaryTextBlock.Text = $"{selectedDates.Length:N0} selected date(s)";
		AppendLog($"Using selected date(s): {DatesTextBox.Text}");
	}

	private void ShowError(string message)
	{
		AppendLog("ERROR: " + message);
		System.Windows.MessageBox.Show(this, message, "GE Historical Imagery", MessageBoxButton.OK, MessageBoxImage.Error);
	}

	private void AppendLog(string message)
	{
		LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
		LogTextBox.ScrollToEnd();
	}
}
