using GEHistoricalImagery;
using GEHistoricalImagery.Gui;
using LibEsri;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;
using OSGeo.OSR;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var output = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? "artifacts/smoke");
        Directory.CreateDirectory(output);
        GdalLib.Register();
        var shapeFile = Path.Combine(output, "ningbo.shp");
        CreateShape(shapeFile);
        var options = RegionFileLoader.LoadOptions(shapeFile);
        var app = new Application();
        var window = new MainWindow { ShowInTaskbar = false, Left = -3000, Top = 0 };
        try
        {
            window.Show();
            var regionChoice = (ComboBox)window.FindName("RegionOptionComboBox");
            regionChoice.ItemsSource = options;
            regionChoice.SelectedIndex = 0;
            ((TextBox)window.FindName("RegionFileTextBox")).Text = shapeFile;
            var lower = ((TextBox)window.FindName("LowerLeftTextBox")).Text;
            Require(lower.StartsWith("29.974,121.696"), "SHP bounds must update the coordinate boxes.");
            var dateList = (ListBox)window.FindName("AvailableDatesListBox");
            dateList.ItemsSource = new[] { new AvailableDateOption(new DateOnly(2025, 4, 29), 2, 2, "Wayback layer") };
            dateList.SelectedIndex = 0;
            ((Button)window.FindName("UseDatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(((TextBox)window.FindName("DatesTextBox")).Text == "2025/04/29", "Date selection failed.");
            Require((DateMatchType)((ComboBox)window.FindName("DateMatchComboBox")).SelectedItem == DateMatchType.Exact, "Selected dates must use exact matching.");
            foreach (var (width, height) in new[] { (1260, 900), (1120, 860) })
            {
                window.Width = width;
                window.Height = height;
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var log = (TextBox)window.FindName("LogTextBox");
                Require(log.ActualWidth > width - 120, "Log must span the window.");
                foreach (var name in new[] { "DateMatchComboBox", "DatesTextBox", "UseDatesButton", "OutputFolderTextBox", "ProgressBar", "StartButton", "CancelButton" })
                {
                    var element = (FrameworkElement)window.FindName(name);
                    var bounds = element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
                    Require(bounds.Right <= window.ActualWidth && bounds.Bottom <= window.ActualHeight && bounds.X >= 0 && bounds.Y >= 0, name + " is clipped.");
                }
                var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var image = File.Create(Path.Combine(output, $"gui-{width}x{height}.png"));
                encoder.Save(image);
            }
            regionChoice.ItemsSource = new[] { options[0], options[0] with { Name = "same bounds, different feature" } };
            regionChoice.SelectedIndex = 0;
            dateList.ItemsSource = new[] { new AvailableDateOption(new DateOnly(2025, 4, 29), 2, 2, "Wayback layer") };
            regionChoice.SelectedIndex = 1;
            Require(dateList.Items.Count == 0, "Changing feature must invalidate dates even if its bounds are unchanged.");
            dateList.ItemsSource = new[] { new AvailableDateOption(new DateOnly(2025, 4, 29), 2, 2, "Wayback layer") };
            ((TextBox)window.FindName("ZoomTextBox")).Text = "19";
            Require(dateList.Items.Count == 0, "Changing zoom must invalidate the date list.");
            var datesBox = (TextBox)window.FindName("DatesTextBox");
            SelectDate();
            var mode = (CheckBox)window.FindName("LayerDateCheckBox");
            mode.IsChecked = mode.IsChecked != true;
            Require(datesBox.Text.Length == 0, "Changing date mode must clear dates copied from query results.");
            SelectDate();
            ((ComboBox)window.FindName("ProviderComboBox")).SelectedItem = Provider.TM;
            Require(datesBox.Text.Length == 0, "Changing provider must clear dates copied from query results.");
            datesBox.Text = "2024/01/01";
            ((TextBox)window.FindName("ZoomTextBox")).Text = "20";
            Require(datesBox.Text == "2024/01/01", "Manually entered dates should remain editable across query changes.");

            void SelectDate()
            {
                dateList.ItemsSource = new[] { new AvailableDateOption(new DateOnly(2025, 4, 29), 2, 2, "Wayback layer") };
                dateList.SelectedIndex = 0;
                ((Button)window.FindName("UseDatesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Console.WriteLine("GUI smoke passed: SHP selection, coordinate binding, date selection, invalidation, two window sizes.");
        }
        finally
        {
            window.Close();
            foreach (var option in options) option.Region.Dispose();
        }
        if (args.Contains("--online"))
            Task.Run(() => CheckDownload(output)).GetAwaiter().GetResult();
        return 0;
    }

    private static async Task CheckDownload(string output)
    {
        var wayback = await WayBack.CreateAsync(null);
        var layer = wayback.Layers.OrderBy(l => Math.Abs(l.Date.DayNumber - new DateOnly(2025, 4, 29).DayNumber)).First();
        using var region = GeoRegion<Wgs1984>.Create(
            new Wgs1984(29.974, 121.696), new Wgs1984(29.9743, 121.696),
            new Wgs1984(29.9743, 121.6963), new Wgs1984(29.974, 121.6963));
        using var mercator = region.Transform<WebMercator>();
        var tile = mercator.EnumerateTiles<EsriTile>(18).First();
        var captureDate = await wayback.GetDateAsync(layer, tile);
        var datesOnLayer = await wayback.GetDatesOnLayerAsync(layer, mercator, 18);
        Require(datesOnLayer.Length > 0, "Online metadata did not contain the smoke region.");
        using var datedRegion = await wayback.GetDatedRegionAsync(datesOnLayer[0], mercator);
        Require(datedRegion is not null, "Online metadata geometry did not intersect the smoke region.");
        Console.WriteLine($"Online Wayback metadata passed: layer {layer.Date}, center capture {captureDate}, {datesOnLayer.Length} source date feature(s).");
        var path = Path.Combine(output, "wayback-" + Guid.NewGuid().ToString("N") + ".tif");
        var result = await new DownloadService().RunAsync(new DownloadJob
        {
            Region = region, Dates = [layer.Date], Provider = Provider.Wayback, LayerDate = true,
            DateMatch = DateMatchType.Exact, ZoomLevel = 18, OutputPath = path,
            DownloadParallelism = 2, SaveParallelism = 1
        });
        Require(result.Saved && result.DownloadedTiles > 0, "Online download produced no imagery.");
        using var raster = Gdal.Open(path, Access.GA_ReadOnly);
        Require(raster.RasterXSize > 0 && raster.RasterYSize > 0 && raster.RasterCount == 3, "Invalid output raster.");
        var transform = new double[6];
        raster.GetGeoTransform(transform);
        Require(transform[1] > 0 && transform[5] < 0, "Invalid georeferencing.");
        using var band = raster.GetRasterBand(1);
        var pixels = new byte[raster.RasterXSize * raster.RasterYSize];
        band.ReadRaster(0, 0, raster.RasterXSize, raster.RasterYSize, pixels, raster.RasterXSize, raster.RasterYSize, 0, 0);
        Require(pixels.Any(value => value > 0), "Online output raster is blank.");
        Console.WriteLine($"Online Wayback smoke passed: {layer.Date}, {result.DownloadedTiles}/{result.TotalTiles} tiles, {raster.RasterXSize}x{raster.RasterYSize} pixels; {path}");
    }

    private static void CreateShape(string path)
    {
        if (File.Exists(path)) return;
        using var driver = Ogr.GetDriverByName("ESRI Shapefile");
        using var dataset = driver.CreateDataSource(path, []);
        using var spatialReference = new SpatialReference(null);
        spatialReference.Import<Wgs1984>();
        using var layer = dataset.CreateLayer("ningbo", spatialReference, wkbGeometryType.wkbPolygon, []);
        using var geometry = OSGeo.OGR.Geometry.CreateFromWkt("POLYGON ((121.696 29.974,121.696 29.9743,121.6963 29.9743,121.6963 29.974,121.696 29.974))");
        using var definition = layer.GetLayerDefn();
        using var feature = new Feature(definition);
        feature.SetGeometry(geometry);
        Require(layer.CreateFeature(feature) == 0, "Could not create smoke SHP.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
