using LibEsri;
using LibMapCommon;
using LibMapCommon.Geometry;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using System.Xml.Linq;

namespace GEHistoricalImageryTest;

[TestClass]
public sealed class WayBackMetadataTests
{
    private static readonly EsriTile Tile = EsriTile.Create(1, 1, 2);

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"features\":[]}")]
    [DataRow("{\"features\":[{}]}")]
    [DataRow("{\"features\":[{\"attributes\":{}}]}")]
    [DataRow("{\"features\":[{\"attributes\":{\"SRC_DATE2\":null}}]}")]
    [DataRow("{\"features\":[{\"attributes\":{\"SRC_DATE2\":\"unknown\"}}]}")]
    [DataRow("{\"features\":[{\"attributes\":{\"SRC_DATE2\":9223372036854775807}}]}")]
    public async Task MissingOrInvalidCaptureDateNeverFallsBackToLayerDate(string response)
    {
        using var fixture = new Fixture([response]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDateAsync(fixture.Layer, Tile));
    }

    [TestMethod]
    public async Task CaptureDateUsesUnixMillisecondsInUtc()
    {
        using var fixture = new Fixture(["""{"features":[{"attributes":{"SRC_DATE2":946684800000}}]}"""]);
        Assert.AreEqual(new DateOnly(2000, 1, 1), await fixture.WayBack.GetDateAsync(fixture.Layer, Tile));
    }

    [TestMethod]
    public async Task CaptureDateMayLegitimatelyEqualLayerDate()
    {
        var milliseconds = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        using var fixture = new Fixture([FeaturePage(false, (1, milliseconds))]);
        Assert.AreEqual(fixture.Layer.Date, await fixture.WayBack.GetDateAsync(fixture.Layer, Tile));
    }

    [TestMethod]
    [DataRow("{broken")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{\"error\":{\"code\":500,\"message\":\"unavailable\"}}")]
    [DataRow("{}")]
    [DataRow("{\"data\":[]}")]
    [DataRow("{\"data\":[\"unknown\"]}")]
    public async Task TileMapErrorsAreNotReportedAsNoImagery(string response)
    {
        using var fixture = new Fixture([response]);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var tile in fixture.WayBack.GetDatesAsync(Tile)) { }
        });
    }

    [TestMethod]
    public async Task ValidTileMapWithoutImageryIsEmpty()
    {
        using var fixture = new Fixture(["""{"data":[0]}"""]);
        var count = 0;
        await foreach (var tile in fixture.WayBack.GetDatesAsync(Tile)) count++;
        Assert.AreEqual(0, count);
    }

    [TestMethod]
    [DataRow("{broken")]
    [DataRow("null")]
    [DataRow("{\"error\":{\"code\":500}}")]
    [DataRow("{}")]
    [DataRow("{\"features\":null}")]
    [DataRow("{\"features\":[{}]}")]
    [DataRow("{\"features\":[{\"attributes\":{\"OBJECTID\":1}}]}")]
    [DataRow("{\"features\":[{\"attributes\":{\"SRC_DATE2\":946684800000}}]}")]
    [DataRow("{\"features\":[],\"exceededTransferLimit\":\"true\"}")]
    public async Task InvalidFeatureResponsesThrowInsteadOfReturningEmpty(string response)
    {
        using var fixture = new Fixture([response]);
        using var region = CreateRegion();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
    }

    [TestMethod]
    [DataRow("{\"features\":[]}")]
    [DataRow("{\"features\":[],\"exceededTransferLimit\":false}")]
    public async Task SuccessfulEmptyFeaturesRemainEmpty(string response)
    {
        using var fixture = new Fixture([response]);
        using var region = CreateRegion();
        Assert.HasCount(0, await fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
    }

    [TestMethod]
    public async Task FeaturePagesAreCombinedSortedAndRequestContentsDisposed()
    {
        using var fixture = new Fixture([
            FeaturePage(true, (1, 978307200000)),
            FeaturePage(false, (2, 946684800000))]);
        using var region = CreateRegion();
        var dates = await fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18);
        CollectionAssert.AreEqual(new long[] { 2, 1 }, dates.Select(d => d.ObjectId).ToArray());
        CollectionAssert.AreEqual(new DateOnly[] { new(2000, 1, 1), new(2001, 1, 1) }, dates.Select(d => d.SourceDate).ToArray());
        Assert.IsTrue(dates.All(d => !d.IsComplete && ReferenceEquals(d.Layer, fixture.Layer)));
        var bodies = fixture.Handler.Bodies.ToArray();
        Assert.HasCount(2, bodies);
        Assert.AreEqual("1", HttpUtility.ParseQueryString(bodies[1])["resultOffset"]);
        foreach (var content in fixture.Handler.Contents)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task TerminalEmptyPageIsNotAnError()
    {
        using var fixture = new Fixture([FeaturePage(true, (1, 946684800000)), FeaturePage(false)]);
        using var region = CreateRegion();
        var dates = await fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18);
        Assert.HasCount(1, dates);
        Assert.IsTrue(dates[0].IsComplete);
    }

    [TestMethod]
    public async Task EmptyPageWithMoreResultsThrowsWithoutLooping()
    {
        using var fixture = new Fixture([FeaturePage(true)]);
        using var region = CreateRegion();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
        Assert.AreEqual(1, fixture.Handler.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RepeatedPageThrowsWithoutLooping(bool moreResults)
    {
        using var fixture = new Fixture([
            FeaturePage(true, (1, 946684800000)),
            FeaturePage(moreResults, (1, 946684800000))]);
        using var region = CreateRegion();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
        Assert.AreEqual(2, fixture.Handler.RequestCount);
    }

    [TestMethod]
    public async Task LaterPageFailureDoesNotReturnPartialFeatures()
    {
        using var fixture = new Fixture([FeaturePage(true, (1, 946684800000)), """{"error":{"code":503}}"""]);
        using var region = CreateRegion();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
        foreach (var content in fixture.Handler.Contents)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task HttpFailurePropagatesFromGetAndPost()
    {
        using var fixture = new Fixture([]);
        fixture.Handler.StatusCode = HttpStatusCode.ServiceUnavailable;
        using var region = CreateRegion();
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.WayBack.GetDateAsync(fixture.Layer, Tile));
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
    }

    [TestMethod]
    public async Task CancellationPropagatesFromFeatureRequest()
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = new Fixture([FeaturePage(false)], cancellation.Token);
        fixture.Handler.BeforeResponse = () => cancellation.Cancel();
        using var region = CreateRegion();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.WayBack.GetDatesOnLayerAsync(fixture.Layer, region, 18));
        Assert.AreEqual(1, fixture.Handler.RequestCount);
    }

    [TestMethod]
    public async Task CancellationPropagatesFromCaptureDateRequest()
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = new Fixture([FeaturePage(false, (1, 946684800000))], cancellation.Token);
        fixture.Handler.BeforeResponse = () => cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.WayBack.GetDateAsync(fixture.Layer, Tile));
        Assert.AreEqual(1, fixture.Handler.RequestCount);
    }

    [TestMethod]
    public async Task CancellationBetweenLayersStopsEnumeration()
    {
        using var cancellation = new CancellationTokenSource();
        using var fixture = new Fixture([
            """{"data":[1]}""", FeaturePage(false, (1, 978307200000)),
            """{"data":[1]}""", FeaturePage(false, (1, 946684800000))], cancellation.Token, layerCount: 3);
        await using var iterator = fixture.WayBack.GetDatesAsync(Tile).GetAsyncEnumerator();
        Assert.IsTrue(await iterator.MoveNextAsync());
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => iterator.MoveNextAsync().AsTask());
        Assert.AreEqual(4, fixture.Handler.RequestCount);
    }

    [TestMethod]
    public async Task PreCancelledCreationDoesNotStartNetworkWork()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => WayBack.CreateAsync(null, cancellationToken: new CancellationToken(true)));
    }

    [TestMethod]
    public async Task EmptyGeometryFeaturesForKnownObjectThrow()
    {
        using var fixture = new Fixture(["""{"features":[]}"""]);
        using var region = CreateRegion();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatedRegionAsync(DateOnLayer(fixture.Layer, region), region));
        StringAssert.Contains(error.Message, "OBJECTID 1");
    }

    [TestMethod]
    [DataRow("{broken")]
    [DataRow("{\"error\":{\"code\":500}}")]
    [DataRow("{\"features\":[{\"attributes\":{\"OBJECTID\":1}}]}")]
    public async Task GeometryMetadataFailuresPropagate(string response)
    {
        using var fixture = new Fixture([response]);
        using var region = CreateRegion();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.WayBack.GetDatedRegionAsync(DateOnLayer(fixture.Layer, region), region));
    }

    [TestMethod]
    [DataRow(900d)]
    [DataRow(2000d)]
    public async Task GeometryWithoutPolygonIntersectionReturnsNull(double origin)
    {
        using var fixture = new Fixture([GeometryResponse]);
        using var region = CreateRegion(origin);
        Assert.IsNull(await fixture.WayBack.GetDatedRegionAsync(DateOnLayer(fixture.Layer, region), region));
    }

    [TestMethod]
    public async Task GeometrySharingOnlyAnEdgeReturnsNull()
    {
        GdalLib.Register();
        using var fixture = new Fixture([GeometryResponse]);
        using var region = GeoRegion<WebMercator>.Create(
            WebMercator.Create(900, 100), WebMercator.Create(900, 900),
            WebMercator.Create(1900, 900), WebMercator.Create(1900, 100));
        Assert.IsNull(await fixture.WayBack.GetDatedRegionAsync(DateOnLayer(fixture.Layer, region), region));
    }

    [TestMethod]
    public async Task ConcurrentGeometryRequestsKeepIndependentNativeFiles()
    {
        using var fixture = new Fixture(Enumerable.Repeat(GeometryResponse, 16));
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            using var region = CreateRegion();
            using var dated = await fixture.WayBack.GetDatedRegionAsync(DateOnLayer(fixture.Layer, region), region);
            Assert.IsNotNull(dated);
            using var polygon = dated.GetMultiPolygon();
            Assert.AreEqual(640000d, polygon.Area(), 0.01);
        })).ToArray();
        await Task.WhenAll(tasks);
    }

    private const string GeometryResponse = """
        {"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":3857},
         "fields":[{"name":"OBJECTID","type":"esriFieldTypeOID"}],
         "features":[{"attributes":{"OBJECTID":1},
           "geometry":{"rings":[[[100,100],[100,900],[900,900],[900,100],[100,100]]]}}]}
        """;

    private static DateOnLayer DateOnLayer(Layer layer, GeoRegion<WebMercator> region)
        => new(layer, new DateOnly(2000, 1, 1), 1, true, layer.GetMetadataQueryUrl(18), region.GetRectangularRegionStats<EsriTile>(18));

    private static GeoRegion<WebMercator> CreateRegion(double origin = 0)
    {
        GdalLib.Register();
        return GeoRegion<WebMercator>.Create(WebMercator.Create(origin, origin), WebMercator.Create(origin, origin + 1000),
            WebMercator.Create(origin + 1000, origin + 1000), WebMercator.Create(origin + 1000, origin));
    }

    private static string FeaturePage(bool moreResults, params (long Id, long Date)[] items)
        => new JsonObject
        {
            ["features"] = new JsonArray(items.Select(item => (JsonNode)new JsonObject
            {
                ["attributes"] = new JsonObject { ["OBJECTID"] = item.Id, ["SRC_DATE2"] = item.Date }
            }).ToArray()),
            ["exceededTransferLimit"] = moreResults
        }.ToJsonString();

    private sealed class Fixture : IDisposable
    {
        public StubHandler Handler { get; }
        private readonly HttpClient _client;
        public WayBack WayBack { get; }
        public Layer Layer { get; }

        public Fixture(IEnumerable<string> responses, CancellationToken cancellationToken = default, int layerCount = 1)
        {
            Handler = new StubHandler(responses);
            _client = new HttpClient(Handler);
            var layers = Enumerable.Range(1, layerCount).Select(id => LibEsri.Layer.Parse(XElement.Parse($$"""
                <Layer xmlns="http://www.opengis.net/wmts/1.0" xmlns:ows="https://www.opengis.net/ows/1.1">
                  <ows:Title>World Imagery (Wayback 2025-01-01)</ows:Title>
                  <ows:Identifier>WB_2025_R{{id}}</ows:Identifier><Format>image/jpeg</Format>
                  <ResourceURL template="https://wayback.example.test/World_Imagery/MapServer/tile/{{id}}/{TileMatrix}/{TileRow}/{TileCol}" />
                  <TileMatrixSetLink><TileMatrixSet>default</TileMatrixSet></TileMatrixSetLink>
                </Layer>
                """))).ToDictionary(layer => layer.ID);
            Layer = layers[1];
            WayBack = new WayBack(new CachedHttpClient(null, cancellationToken: cancellationToken, httpClient: _client), layers);
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class StubHandler(IEnumerable<string> responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _responses = new(responses);
        private int _requestCount;
        public int RequestCount => _requestCount;
        public ConcurrentQueue<HttpContent> Contents { get; } = new();
        public ConcurrentQueue<string> Bodies { get; } = new();
        public Action? BeforeResponse { get; set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            if (request.Content is { } content)
            {
                Contents.Enqueue(content);
                Bodies.Enqueue(await content.ReadAsStringAsync(cancellationToken));
            }
            BeforeResponse?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (StatusCode != HttpStatusCode.OK)
                return new HttpResponseMessage(StatusCode) { Content = new StringContent("unavailable") };
            Assert.IsTrue(_responses.TryDequeue(out var response), "Unexpected request; pagination may not be making progress.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response!, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
