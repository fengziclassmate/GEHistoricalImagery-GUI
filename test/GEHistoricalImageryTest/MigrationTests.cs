using GEHistoricalImagery;
using LibEsri;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;

namespace GEHistoricalImageryTest;

[TestClass]
public class MigrationTests
{
    [TestMethod]
    public void SmallAoiInsideOneTileIsClipped()
    {
        GdalLib.Register();
        var tile = EsriTile.GetTile(new Wgs1984(30, 121).ToWebMercator(), 18);
        var center = tile.Center;
        var halfWidth = (tile.UpperRight.X - tile.UpperLeft.X) / 4;
        using var aoi = GeoRegion<WebMercator>.Create(
            WebMercator.Create(center.X - halfWidth, center.Y - halfWidth),
            WebMercator.Create(center.X - halfWidth, center.Y + halfWidth),
            WebMercator.Create(center.X + halfWidth, center.Y + halfWidth),
            WebMercator.Create(center.X + halfWidth, center.Y - halfWidth));
        using var driver = Gdal.GetDriverByName("MEM");
        var input = driver.Create("", 256, 256, 3, DataType.GDT_Byte, null);
        for (var i = 1; i <= 3; i++)
        {
            using var band = input.GetRasterBand(i);
            band.Fill(200, 0);
        }
        using var result = DownloadService.TrimDataset(input, aoi, tile);
        using var firstBand = result.GetRasterBand(1);
        var pixels = new byte[256 * 256];
        firstBand.ReadRaster(0, 0, 256, 256, pixels, 256, 256, 0, 0);
        Assert.AreEqual((byte)0, pixels[0], "Outside the AOI must not retain imagery.");
        Assert.AreEqual((byte)200, pixels[128 * 256 + 128]);
    }

    [TestMethod]
    public async Task ParallelProcessorPreservesOriginalException()
    {
        var processor = new ParallelProcessor<int>(1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var value in processor.EnumerateResults(
                new[] { Task.FromException<int>(new InvalidOperationException("expected")) }))
            { }
        });
    }

    [TestMethod]
    public async Task ParallelProcessorDisposesUnconsumedResults()
    {
        var first = new DisposableResult();
        var second = new DisposableResult();
        var processor = new ParallelProcessor<DisposableResult>(2);
        await foreach (var result in processor.EnumerateResults(
            new[] { Task.FromResult(first), Task.FromResult(second) }))
        {
            result.Dispose();
            break;
        }
        Assert.IsTrue(first.Disposed && second.Disposed);
    }

    private sealed class DisposableResult : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
