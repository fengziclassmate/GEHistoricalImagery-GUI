using LibEsri.Geometry;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LibEsri;

public record DateOnLayer(Layer Layer, DateOnly SourceDate, long ObjectId, bool IsComplete, string QueryUrl, TileStats Stats)
{
	internal DatedRegion ToDatedRegion(OSGeo.OGR.Geometry geometry)
		=> new(Layer, IsComplete, Stats, SourceDate, geometry);
}

public class WayBack
{
	private const string WayBackUrl = "https://wayback.maptiles.arcgis.com/arcgis/rest/services/world_imagery/mapserver/wmts/1.0.0/wmtscapabilities.xml";
	private readonly CachedHttpClient HttpClient;
	private Dictionary<int, Layer> Capabilities { get; }
	public IReadOnlyCollection<Layer> Layers => Capabilities.Values;

	internal WayBack(CachedHttpClient cacheHttpClient, Dictionary<int, Layer> capabilities)
	{
		Capabilities = capabilities;
		HttpClient = cacheHttpClient;
	}

	public static async Task<WayBack> CreateAsync(string? cacheDir, bool refreshCache = false, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var cacheDirInfo = cacheDir is null ? null : new DirectoryInfo(cacheDir);
		cacheDirInfo?.Create();

		var cachedHttpClient = new CachedHttpClient(cacheDirInfo, refreshCache, cancellationToken);

		using var stream = await cachedHttpClient.GetStreamAsync(WayBackUrl);
		// The capabilities parser has no token parameter; finish cancellable network reads first.
		using var buffer = new MemoryStream();
		await stream.CopyToAsync(buffer, cancellationToken);
		buffer.Position = 0;
		cancellationToken.ThrowIfCancellationRequested();
		var caps = await LibEsri.Capabilities.LoadAsync(buffer)
			?? throw new InvalidDataException("Invalid Wayback capabilities response.");
		cancellationToken.ThrowIfCancellationRequested();

		return new WayBack(cachedHttpClient, caps.Layers.ToDictionary(l => l.ID));
	}

	/// <summary>
	/// Gets the image capture date for the given tile on the given layer, 
	/// by querying the feature server for that layer and tile center point.
	/// </summary>
	/// <param name="layer">The layer to query.</param>
	/// <param name="tile">The tile to query.</param>
	/// <returns>The image capture date.</returns>
	/// <exception cref="InvalidDataException">The response does not contain a valid capture date.</exception>
	public async Task<DateOnly> GetDateAsync(Layer layer, EsriTile tile)
	{
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		var queryUrl = layer.GetMetadataQueryUrl(tile.Level);
		var query = Layer.GetPointQuery(tile.Center);
		queryUrl += "?" + query.ToQueryString();

		var esriJson = await TryDownloadJsonAsync(queryUrl);
		try
		{
			var features = ReadFeatures(esriJson, queryUrl);
			if (features.Count == 0)
				throw new InvalidDataException($"Missing capture date for {layer.Title} at {tile.Center}.");
			return ReadCaptureDate(ReadAttributes(features[0], queryUrl), queryUrl);
		}
		catch (InvalidDataException)
		{
			await HttpClient.DeleteCachedPageAsync(queryUrl);
			throw;
		}
	}
	/// <summary>
	/// Queries the given date on layer for its geometry, and returns a dated region
	/// representing the intersection of that geometry with the given region, or null
	/// if there is no polygon intersection. Missing known features and metadata failures throw.
	/// </summary>
	public async Task<DatedRegion?> GetDatedRegionAsync(DateOnLayer dateOnLayer, GeoRegion<WebMercator> trimTo)
	{
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		var query = new EsriQuery
		{
			ReturnGeometry = true,
			GeometryPrecision = 2,
			ObjectIds = [dateOnLayer.ObjectId]
		};
		var queryUrl = dateOnLayer.QueryUrl + "?" + query.ToQueryString();

		string memFile = $"/vsimem/wayback-{Guid.NewGuid():N}.json";
		try
		{
			var esriJson = await TryDownloadJsonAsync(queryUrl);
			var features = ReadFeatures(esriJson, queryUrl);
			if (features.Count == 0)
				throw new InvalidDataException($"Previously reported OBJECTID {dateOnLayer.ObjectId} is missing from {queryUrl}.");
			if (features.Count != 1 || features[0] is not JsonObject featureJson || featureJson["geometry"] is not JsonObject)
				throw new InvalidDataException($"Invalid geometry metadata from {queryUrl}.");
			HttpClient.CancellationToken.ThrowIfCancellationRequested();
			Gdal.FileFromMemBuffer(memFile, Encoding.UTF8.GetBytes(esriJson.ToJsonString()));

			using var driver = Ogr.GetDriverByName("ESRIJSON")
				?? throw new InvalidOperationException("GDAL ESRIJSON driver is unavailable.");
			using var ds = driver.Open(memFile, 0)
				?? throw new InvalidDataException($"Cannot read geometry metadata from {queryUrl}.");
			if (ds.GetLayerCount() != 1)
				throw new InvalidDataException($"Expected one geometry layer from {queryUrl}.");
			using var layer = ds.GetLayerByIndex(0)
				?? throw new InvalidDataException($"Missing geometry layer from {queryUrl}.");
			using var feature = layer.GetNextFeature()
				?? throw new InvalidDataException($"Missing geometry feature from {queryUrl}.");
			using var geom = feature.GetGeometryRef()
				?? throw new InvalidDataException($"Missing feature geometry from {queryUrl}.");

			var region = TrimDatedRegionToMultipolygon(geom, trimTo);
			try
			{
				HttpClient.CancellationToken.ThrowIfCancellationRequested();
				return region is null ? null : dateOnLayer.ToDatedRegion(region);
			}
			catch
			{
				region?.Dispose();
				throw;
			}
		}
		catch (InvalidDataException)
		{
			await HttpClient.DeleteCachedPageAsync(queryUrl);
			throw;
		}
		finally
		{
			Gdal.Unlink(memFile);
		}
	}

	/// <summary>
	/// Queries the given layer for all features intersecting the given region.
	/// </summary>
	/// <param name="layer">The layer to query.</param>
	/// <param name="region">The region to query within.</param>
	/// <param name="zoom">The zoom level for the query.</param>
	/// <returns>An array of all dated regions within the specified region.</returns>
	public async Task<DateOnLayer[]> GetDatesOnLayerAsync(Layer layer, GeoRegion<WebMercator> region, int zoom)
	{
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		var queryUrl = layer.GetMetadataQueryUrl(zoom);
		var query = Layer.GetPolygonQuery(region);
		query.OrderByFields = "OBJECTID ASC";
		var stats = region.GetRectangularRegionStats<EsriTile>(zoom);

		var esriJson = await GetFeaturesAsync(queryUrl, query);
		var features = ReadFeatures(esriJson, queryUrl);
		var dates = new DateOnLayer[features.Count];
		for (int i = 0; i < dates.Length; i++)
		{
			HttpClient.CancellationToken.ThrowIfCancellationRequested();
			var attributes = ReadAttributes(features[i], queryUrl);
			var date = ReadCaptureDate(attributes, queryUrl);
			var oid = ReadInteger(attributes["OBJECTID"], "OBJECTID", queryUrl);
			dates[i] = new(layer, date, oid, dates.Length == 1, queryUrl, stats);
		}
		Array.Sort(dates, (a, b) => a.SourceDate.CompareTo(b.SourceDate));
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		return dates;
	}

	/// <summary>
	/// Queries the feature server, concatenating results if the result limit is exceeded, until all features are retrieved or an error occurs.
	/// </summary>
	/// <param name="queryUrl">The URL of the feature server to query.</param>
	/// <param name="query">The query parameters.</param>
	/// <returns>A JSON node containing all features. Failed or incomplete responses throw.</returns>
	private async Task<JsonObject> GetFeaturesAsync(string queryUrl, EsriQuery query)
	{
		JsonObject? result = null;
		JsonArray? combinedFeatures = null;
		var seenIds = new HashSet<long>();
		var offset = query.ResultOffset ?? 0;
		while (true)
		{
			HttpClient.CancellationToken.ThrowIfCancellationRequested();
			using var content = query.ToFormContent();
			try
			{
				var bytes = await HttpClient.PostByteArrayAsync(queryUrl, content);
				HttpClient.CancellationToken.ThrowIfCancellationRequested();
				var page = ParseResponse(bytes, queryUrl);
				var features = ReadFeatures(page, queryUrl);
				var moreResults = ReadTransferLimit(page, queryUrl);
				var pageCount = features.Count;
				if (pageCount == 0 && moreResults)
					throw new InvalidDataException($"Metadata pagination made no progress at offset {offset}: {queryUrl}.");

				foreach (var feature in features)
				{
					HttpClient.CancellationToken.ThrowIfCancellationRequested();
					var attributes = ReadAttributes(feature, queryUrl);
					var oid = ReadInteger(attributes["OBJECTID"], "OBJECTID", queryUrl);
					ReadCaptureDate(attributes, queryUrl);
					if (!seenIds.Add(oid))
						throw new InvalidDataException($"Metadata pagination repeated OBJECTID {oid} at offset {offset}: {queryUrl}.");
				}

				if (result is null)
				{
					result = page;
					combinedFeatures = features;
				}
				else
				{
					var incoming = features.ToArray();
					features.Clear();
					foreach (var feature in incoming)
					{
						HttpClient.CancellationToken.ThrowIfCancellationRequested();
						combinedFeatures!.Add(feature);
					}
				}
				result["exceededTransferLimit"] = moreResults;
				HttpClient.CancellationToken.ThrowIfCancellationRequested();
				if (!moreResults) return result;
				offset = checked(offset + pageCount);
				query.ResultOffset = offset;
			}
			catch (InvalidDataException)
			{
				await HttpClient.DeleteCachedPageAsync(queryUrl, content);
				throw;
			}
		}
	}
	/// <summary>
	/// Intersect the given geometry with the given region, and return the result as a multipolygon.
	/// </summary>
	private static OSGeo.OGR.Geometry? TrimDatedRegionToMultipolygon(OSGeo.OGR.Geometry geom, GeoRegion<WebMercator> trimTo)
	{
		OSGeo.OGR.Geometry intersect;
		if (geom.IsValid())
		{
			intersect = trimTo.Intersect(geom);
		}
		else
		{
			using var gValid = geom.MakeValid(["MODE=STRUCTURE"]);
			if (gValid is null || !gValid.IsValid())
				throw new InvalidDataException("Cannot repair Wayback feature geometry.");
			intersect = trimTo.Intersect(gValid);
		}

		if (intersect is null)
			throw new InvalidDataException("Cannot intersect Wayback feature geometry with the requested region.");
		using (intersect)
		{
			if (intersect.IsEmpty()) return null;
			var type = intersect.GetGeometryType();
			if (type is wkbGeometryType.wkbMultiPolygon)
				return intersect.Clone();
			if (type is not (wkbGeometryType.wkbGeometryCollection or wkbGeometryType.wkbPolygon))
				return null;

			var multiPolygon = new OSGeo.OGR.Geometry(wkbGeometryType.wkbMultiPolygon);
			try
			{
				using var sr = intersect.GetSpatialReference();
				multiPolygon.AssignSpatialReference(sr);
				if (type is wkbGeometryType.wkbPolygon)
				{
					if (multiPolygon.AddGeometry(intersect) != 0)
						throw new InvalidDataException("Cannot copy Wayback polygon geometry.");
				}
				else
				{
					for (int i = intersect.GetGeometryCount() - 1; i >= 0; i--)
					{
						using var subGeom = intersect.GetGeometryRef(i);
						if (subGeom.GetGeometryType() is wkbGeometryType.wkbPolygon && multiPolygon.AddGeometry(subGeom) != 0)
							throw new InvalidDataException("Cannot copy Wayback polygon geometry.");
					}
				}
				if (!multiPolygon.IsEmpty()) return multiPolygon;
			}
			catch
			{
				multiPolygon.Dispose();
				throw;
			}
			multiPolygon.Dispose();
			return null;
		}
	}

	public async Task<byte[]> DownloadTileAsync(Layer layer, EsriTile tile)
	{
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		var url = layer.GetAssetUrl(tile);
		var bts = await HttpClient.GetByteArrayAsync(url);
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		return bts;
	}

	public async Task<DatedEsriTile?> GetNearestDatedTileAsync(EsriTile tile, DateOnly desiredDate)
	{
		DatedEsriTile? datedTile = null;

		await foreach (var dt in GetDatesAsync(tile))
		{
			HttpClient.CancellationToken.ThrowIfCancellationRequested();
			datedTile ??= dt;
			if (dt.CaptureDate <= desiredDate)
			{
				var d1 = datedTile.CaptureDate.DayNumber - desiredDate.DayNumber;
				var d2 = desiredDate.DayNumber - dt.CaptureDate.DayNumber;

				if (d2 < d1)
					datedTile = dt;

				break;
			}

			datedTile = dt;
		}
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		return datedTile;
	}

	public async IAsyncEnumerable<DatedEsriTile> GetDatesAsync(EsriTile tile)
	{
		int? skipUntil = null;
		DateOnly? lastDate = null;
		Layer? last = null;

		foreach (var (i, layer) in Capabilities)
		{
			HttpClient.CancellationToken.ThrowIfCancellationRequested();
			if (skipUntil != null)
			{
				if (skipUntil == i)
					skipUntil = null;
				continue;
			}

			var url = layer.GetTileMapUrl(tile);
			var ss = await TryDownloadJsonAsync(url);
			Layer f = layer;
			long hasData;
			try
			{
				if (ss["data"] is not JsonArray data || data.Count == 0)
					throw new InvalidDataException($"Missing tile availability data from {url}.");
				hasData = ReadInteger(data[0], "data", url);
				if (hasData is not (0 or 1))
					throw new InvalidDataException($"Invalid tile availability data from {url}.");
				if (ss["select"] is { } selection)
				{
					if (selection is not JsonArray selected)
						throw new InvalidDataException($"Invalid tile layer selection from {url}.");
					if (selected.Count > 0)
					{
						var id = ReadInteger(selected[0], "select", url);
						if (id < int.MinValue || id > int.MaxValue || !Capabilities.TryGetValue((int)id, out var selectedLayer))
							throw new InvalidDataException($"Unknown Wayback layer {id} in {url}.");
						f = selectedLayer;
						skipUntil = id == i ? null : (int)id;
					}
				}
			}
			catch (InvalidDataException)
			{
				await HttpClient.DeleteCachedPageAsync(url);
				throw;
			}

			if (hasData == 1)
			{
				var date = await GetDateAsync(f, tile);
				HttpClient.CancellationToken.ThrowIfCancellationRequested();
				if (lastDate.HasValue && last != null && lastDate.Value != date)
				{
					//Only emit a layer once the actual tile date changes.
					//In this way, only the earliest version with unique imagery is emitted.
					yield return new DatedEsriTile(lastDate.Value, last, tile);
				}
				lastDate = date;
				last = f;
			}
		}

		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		if (lastDate.HasValue && last != null)
			yield return new DatedEsriTile(lastDate.Value, last, tile);
	}

	protected async Task<JsonNode> TryDownloadJsonAsync(string url)
	{
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		var bytes = await HttpClient.GetByteArrayAsync(url);
		HttpClient.CancellationToken.ThrowIfCancellationRequested();
		try
		{
			return ParseResponse(bytes, url);
		}
		catch (InvalidDataException)
		{
			await HttpClient.DeleteCachedPageAsync(url);
			throw;
		}
	}

	private static JsonObject ParseResponse(byte[] bytes, string url)
	{
		try
		{
			if (JsonNode.Parse(bytes) is not JsonObject result)
				throw new InvalidDataException($"Expected a metadata JSON object from {url}.");
			if (result["error"] is { } error)
				throw new InvalidDataException($"Wayback metadata error from {url}: {error.ToJsonString()}");
			return result;
		}
		catch (JsonException ex)
		{
			throw new InvalidDataException($"Malformed metadata JSON from {url}.", ex);
		}
	}

	private static JsonArray ReadFeatures(JsonNode response, string url)
		=> response["features"] as JsonArray
			?? throw new InvalidDataException($"Missing metadata features array from {url}.");

	private static JsonObject ReadAttributes(JsonNode? feature, string url)
		=> feature is JsonObject item && item["attributes"] is JsonObject attributes ? attributes
			: throw new InvalidDataException($"Missing feature attributes from {url}.");

	private static long ReadInteger(JsonNode? node, string field, string url)
		=> node is JsonValue value && value.TryGetValue<long>(out var number) ? number
			: throw new InvalidDataException($"Missing or invalid {field} in metadata from {url}.");

	private static DateOnly ReadCaptureDate(JsonObject attributes, string url)
	{
		var milliseconds = ReadInteger(attributes["SRC_DATE2"], "SRC_DATE2", url);
		try
		{
			return DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime);
		}
		catch (ArgumentOutOfRangeException ex)
		{
			throw new InvalidDataException($"Invalid capture date in metadata from {url}.", ex);
		}
	}

	private static bool ReadTransferLimit(JsonObject response, string url)
	{
		if (response["exceededTransferLimit"] is not { } limit) return false;
		return limit is JsonValue value && value.TryGetValue<bool>(out var exceeded) ? exceeded
			: throw new InvalidDataException($"Invalid exceededTransferLimit in metadata from {url}.");
	}

	protected async Task<string> DownloadStringAsync(string url)
		=> Encoding.UTF8.GetString(await HttpClient.GetByteArrayAsync(url));
}
