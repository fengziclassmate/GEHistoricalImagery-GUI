using GEHistoricalImagery;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.OGR;
using OSGeo.OSR;
using System.IO.Compression;

namespace GEHistoricalImageryTest;

[TestClass]
public sealed class RegionAndCacheTests
{
    private string _directory = null!;
    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(AppContext.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        GdalLib.Register();
    }
    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    [DataRow(4326)]
    [DataRow(3857)]
    public void ShapefileUsesLongitudeLatitudeAndReprojects(int epsg)
    {
        var file = CreateShapefile(epsg);
        var options = RegionFileLoader.LoadOptions(file);
        try
        {
            Assert.HasCount(1, options);
            Assert.AreEqual(121.69, options[0].Region.LeftMostX, 0.000001);
            Assert.AreEqual(121.70, options[0].Region.RightMostX, 0.000001);
            Assert.AreEqual(29.97, options[0].Region.MinY, 0.000001);
            Assert.AreEqual(29.98, options[0].Region.MaxY, 0.000001);
            Assert.IsGreaterThan(0, options[0].AreaSquareMeters);
        }
        finally { foreach (var option in options) option.Region.Dispose(); }
    }

    [TestMethod]
    public void ShapefilePreservesHoles()
    {
        var options = RegionFileLoader.LoadOptions(CreateShapefile(4326, hole: true));
        try
        {
            using var geometry = options[0].Region.GetMultiPolygon();
            using var polygon = geometry.GetGeometryRef(0);
            Assert.AreEqual(2, polygon.GetGeometryCount());
        }
        finally { foreach (var option in options) option.Region.Dispose(); }
    }

    [TestMethod]
    public void ZippedShapefileRejectsTraversal()
    {
        var file = Path.Combine(_directory, "unsafe.zip");
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using var stream = archive.CreateEntry("../outside.shp").Open();
            stream.WriteByte(1);
        }
        var error = Assert.Throws<InvalidDataException>(() => RegionFileLoader.LoadOptions(file));
        StringAssert.Contains(error.Message, "unsafe path");
    }

    [TestMethod]
    public async Task AvailabilityCacheRoundTripsWithoutNetwork()
    {
        using var region = Rectangle();
        var query = new AvailabilityQuery { Region = region, ZoomLevel = 18, AvailabilityCacheDir = _directory };
        var key = AvailabilityService.CreateCacheKey(query);
        AvailableDateOption[] expected = [new(new DateOnly(2025, 4, 29), 3, 4, "TM")];
        AvailabilityService.WriteCachedOptions(query, key, expected, null);
        var actual = await new AvailabilityService().QueryAsync(query);
        CollectionAssert.AreEqual(expected, actual.ToArray());
        Assert.HasCount(0, Directory.GetFiles(_directory, "*.tmp"));
        Assert.IsFalse(AvailabilityService.TryReadCachedOptions(query with { AvailabilityCacheMaxAge = TimeSpan.Zero }, key, null, out _));
        Assert.AreNotEqual(key, AvailabilityService.CreateCacheKey(query with { ZoomLevel = 19 }));
        Assert.AreNotEqual(key, AvailabilityService.CreateCacheKey(query with { WaybackLayerDate = true }));
        Assert.AreNotEqual(key, AvailabilityService.CreateCacheKey(query with { Provider = Provider.TM }));
    }

    [TestMethod]
    public async Task EmptyResultReplacesOlderDateCache()
    {
        using var region = Rectangle();
        var query = new AvailabilityQuery { Region = region, ZoomLevel = 18, AvailabilityCacheDir = _directory };
        var key = AvailabilityService.CreateCacheKey(query);
        AvailabilityService.WriteCachedOptions(query, key, [new(new DateOnly(2025, 4, 29), 1, 1, "TM")], null);
        AvailabilityService.WriteCachedOptions(query, key, [], null);
        Assert.HasCount(0, await new AvailabilityService().QueryAsync(query));
    }

    [TestMethod]
    public void ShapefileWithoutProjectionIsRejected()
    {
        var file = CreateShapefile(4326);
        File.Delete(Path.ChangeExtension(file, ".prj"));
        var error = Assert.Throws<InvalidDataException>(() => RegionFileLoader.LoadOptions(file));
        StringAssert.Contains(error.Message, ".prj");
    }

    [TestMethod]
    public void MultipleFeaturesIncludeCombinedRegionByDefault()
    {
        var options = RegionFileLoader.LoadOptions(CreateShapefile(4326, copies: 2));
        try
        {
            Assert.HasCount(3, options);
            StringAssert.Contains(options[0].Name, "all features");
            Assert.AreEqual(options[1].AreaSquareMeters, options[0].AreaSquareMeters, 0.01);
        }
        finally { foreach (var option in options) option.Region.Dispose(); }
    }

    [TestMethod]
    public async Task ExistingOutputIsRejectedBeforeNetworkAccess()
    {
        using var region = Rectangle();
        var output = Path.Combine(_directory, "existing.tif");
        File.WriteAllText(output, "existing result");
        var job = new DownloadJob { Region = region, Dates = [new(2025, 1, 1)], ZoomLevel = 18, OutputPath = output };
        await Assert.ThrowsAsync<IOException>(() => new DownloadService().RunAsync(job));
        Assert.AreEqual("existing result", File.ReadAllText(output));
    }

    [TestMethod]
    public void CorruptCacheIsIgnored()
    {
        using var region = Rectangle();
        var query = new AvailabilityQuery { Region = region, ZoomLevel = 18, AvailabilityCacheDir = _directory };
        var key = AvailabilityService.CreateCacheKey(query);
        File.WriteAllText(Path.Combine(_directory, key + ".json"), "{broken");
        Assert.IsFalse(AvailabilityService.TryReadCachedOptions(query, key, null, out _));
    }

    [TestMethod]
    public async Task CancelledQueryDoesNotReturnCachedData()
    {
        using var region = Rectangle();
        var query = new AvailabilityQuery { Region = region, ZoomLevel = 18, AvailabilityCacheDir = _directory };
        await Assert.ThrowsAsync<OperationCanceledException>(() => new AvailabilityService().QueryAsync(query, null, new CancellationToken(true)));
    }

    [TestMethod]
    public void RasterOptionsDoNotLeakBetweenJobs()
    {
        using var region = Rectangle();
        var job = new DownloadJob { Region = region, Dates = [new(2025, 1, 1)], OutputPath = "test.tif", ZoomLevel = 18 };
        var changed = DownloadService.CreateRasterOptions(job with { CreationOptions = new Dictionary<string, string> { ["JPEG_QUALITY"] = "99" } });
        var defaults = DownloadService.CreateRasterOptions(job);
        Assert.AreEqual("99", changed.Options["JPEG_QUALITY"]);
        Assert.AreEqual("75", defaults.Options["JPEG_QUALITY"]);
    }

    private static GeoRegion<Wgs1984> Rectangle() => GeoRegion<Wgs1984>.Create(
        new Wgs1984(29.97, 121.69), new Wgs1984(29.98, 121.69),
        new Wgs1984(29.98, 121.70), new Wgs1984(29.97, 121.70));

    private string CreateShapefile(int epsg, bool hole = false, int copies = 1)
    {
        var file = Path.Combine(_directory, "region.shp");
        using var driver = Ogr.GetDriverByName("ESRI Shapefile");
        using var dataset = driver.CreateDataSource(file, []);
        using var wgs84 = new SpatialReference(null);
        wgs84.Import<Wgs1984>();
        using var target = new SpatialReference(null);
        target.ImportFromEPSG(epsg);
        target.ApplyAxisMap();
        using var layer = dataset.CreateLayer("region", target, wkbGeometryType.wkbPolygon, []);
        var wkt = hole
            ? "POLYGON ((121.69 29.97,121.69 29.98,121.70 29.98,121.70 29.97,121.69 29.97),(121.692 29.972,121.698 29.972,121.698 29.978,121.692 29.978,121.692 29.972))"
            : "POLYGON ((121.69 29.97,121.69 29.98,121.70 29.98,121.70 29.97,121.69 29.97))";
        using var polygon = Geometry.CreateFromWkt(wkt);
        polygon.AssignSpatialReference(wgs84);
        if (epsg != 4326)
        {
            using var transform = new CoordinateTransformation(wgs84, target);
            polygon.Transform(transform);
        }
        using var definition = layer.GetLayerDefn();
        using var feature = new Feature(definition);
        feature.SetGeometry(polygon);
        for (int i = 0; i < copies; i++)
        {
            feature.SetFID(-1);
            Assert.AreEqual(0, layer.CreateFeature(feature));
        }
        return file;
    }
}
