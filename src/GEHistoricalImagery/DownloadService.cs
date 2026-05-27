using LibEsri;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;

namespace GEHistoricalImagery;

public sealed class DownloadService
{
	private const int TILE_SIZE = 256;
	private const int NUM_BANDS = 3;

	public async Task<DownloadResult> RunAsync(DownloadJob job, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
	{
		ValidateJob(job);

		var saveFile = new FileInfo(PathHelper.ReplaceUnixHomeDir(job.OutputPath));
		saveFile.Directory?.Create();

		return job.Provider is Provider.Wayback
			? await RunEsriAsync(job, saveFile, progress, cancellationToken)
			: await RunKeyholeAsync(job, saveFile, progress, cancellationToken);
	}

	private static void ValidateJob(DownloadJob job)
	{
		ArgumentNullException.ThrowIfNull(job);

		if (job.Dates.Count == 0)
			throw new ArgumentException("At least one date must be specified.", nameof(job));

		if (string.IsNullOrWhiteSpace(job.OutputPath))
			throw new ArgumentException("Invalid output file path.", nameof(job));

		if (job.ZoomLevel is < 1 or > 23)
			throw new ArgumentOutOfRangeException(nameof(job), $"Zoom level must be between 1 and 23. Value: {job.ZoomLevel}");
	}

	#region Esri

	private async Task<DownloadResult> RunEsriAsync(DownloadJob job, FileInfo saveFile, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
	{
		var wayBack = await WayBack.CreateAsync(job.CacheDir);
		var mercAoi = job.Region.ToWebMercator();
		var regionTiles = EnumerateTiles<EsriTile, WebMercator>(mercAoi, job.ZoomLevel, progress, cancellationToken).ToArray();

		return await RunCommonAsync(job, saveFile, mercAoi, regionTiles.Length, GenerateWork(), progress, cancellationToken);

		IEnumerable<Task<TileDataset<WebMercator>>> GenerateWork()
		{
			var aoi = mercAoi.ToPixelRegion(job.ZoomLevel);
			if (job.LayerDate)
			{
				var datedLayer = wayBack.Layers.SortByNearestDates(d => d.Date, job.Dates).FirstOrDefault();
				if (datedLayer is null)
				{
					progress?.Report(new DownloadProgress
					{
						Stage = DownloadStage.DownloadingTiles,
						Progress = 0,
						Warning = "ERROR: No layers found",
						TotalTiles = regionTiles.Length
					});
					return [];
				}
				else if (job.ExactMatch && !datedLayer.IsExactMatch)
				{
					progress?.Report(new DownloadProgress
					{
						Stage = DownloadStage.DownloadingTiles,
						Progress = 0,
						Warning = $"ERROR: Exact layer date match not found. Closest layer date found: {DateString(datedLayer.DatedElement.Date)}",
						TotalTiles = regionTiles.Length
					});
					return [];
				}

				progress?.Report(new DownloadProgress
				{
					Stage = DownloadStage.DownloadingTiles,
					Progress = 0,
					Status = $"Grabbing {regionTiles.Length:N0} Image Tiles From {datedLayer.DatedElement.Title}",
					TotalTiles = regionTiles.Length
				});
				return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, aoi, wayBack, t, datedLayer.DatedElement), cancellationToken));
			}
			else
			{
				var message = job.ExactMatch ? "On" : "Nearest To";
				progress?.Report(new DownloadProgress
				{
					Stage = DownloadStage.DownloadingTiles,
					Progress = 0,
					Status = $"Grabbing {regionTiles.Length:N0} Image Tiles {message} Specified Date{(job.Dates.Count > 1 ? "s" : "")}",
					TotalTiles = regionTiles.Length
				});
				return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, aoi, wayBack, t), cancellationToken));
			}
		}
	}

	private async Task<TileDataset<WebMercator>> DownloadTileAsync(DownloadJob job, PixelRegion aoi, WayBack wayBack, EsriTile tile)
	{
		try
		{
			foreach (var gotTile in EnumerateFallbackTiles(tile))
			{
				var dmr = await wayBack.GetDatesAsync(gotTile).GetCloseteDatedElement(d => d.CaptureDate, job.Dates);
				if (dmr is null)
					continue;

				if (job.ExactMatch && !dmr.IsExactMatch)
					return EmptyDataset(tile, $"Could not find an exact date match for tile at {tile.Wgs84Center} Closest tile date found: {DateString(dmr.DatedElement.CaptureDate)}");

				var imageBts = await RetryHttpAsync(() => wayBack.DownloadTileAsync(dmr.DatedElement.Layer, dmr.DatedElement.Tile));
				var dataset = OpenDataset(imageBts);
				var message = dmr.IsExactMatch ? null : $"Substituting imagery from {DateString(dmr.DatedElement.CaptureDate)} for tile at {tile.Wgs84Center}";

				if (gotTile.Level != tile.Level)
				{
					dataset = ResizeTile(gotTile, dataset, tile);
					message = $"Substituting level {gotTile.Level} imagery from {DateString(dmr.DatedElement.CaptureDate)} for tile at {tile.Wgs84Center}";
				}

				dataset = TrimDataset(dataset, aoi, tile);

				return new(tile)
				{
					Message = message,
					Dataset = dataset
				};
			}
		}
		catch (HttpRequestException)
		{ /* Failed to get a dated tile image. This tile will be black in the final image. */ }

		return EmptyDataset(tile);
	}

	private async Task<TileDataset<WebMercator>> DownloadTileAsync(DownloadJob job, PixelRegion aoi, WayBack wayBack, EsriTile tile, Layer layer)
	{
		foreach (var gotTile in EnumerateFallbackTiles(tile))
		{
			try
			{
				var imageBts = await RetryHttpAsync(() => wayBack.DownloadTileAsync(layer, gotTile));
				var dataset = OpenDataset(imageBts);
				string? message = null;

				if (gotTile.Level != tile.Level)
				{
					dataset = ResizeTile(gotTile, dataset, tile);
					message = $"Substituting level {gotTile.Level} imagery from {layer.Title} for tile at {tile.Wgs84Center}";
				}

				dataset = TrimDataset(dataset, aoi, tile);

				return new(tile)
				{
					Message = message,
					Dataset = dataset
				};
			}
			catch (HttpRequestException)
			{ /* Failed to get a dated tile image. Try to find next level up. */ }
		}

		return EmptyDataset(tile);
	}

	#endregion

	#region Keyhole

	private async Task<DownloadResult> RunKeyholeAsync(DownloadJob job, FileInfo saveFile, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
	{
		var root = await DbRoot.CreateAsync(Database.TimeMachine, job.CacheDir);
		var regionTiles = EnumerateTiles<KeyholeTile, Wgs1984>(job.Region, job.ZoomLevel, progress, cancellationToken).ToArray();

		progress?.Report(new DownloadProgress
		{
			Stage = DownloadStage.DownloadingTiles,
			Progress = 0,
			Status = $"Grabbing {regionTiles.Length:N0} Image Tiles",
			TotalTiles = regionTiles.Length
		});

		return await RunCommonAsync(job, saveFile, job.Region, regionTiles.Length, GenerateWork(), progress, cancellationToken);

		IEnumerable<Task<TileDataset<Wgs1984>>> GenerateWork()
		{
			var aoi = job.Region.ToPixelRegion(job.ZoomLevel);
			return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, aoi, root, t), cancellationToken));
		}
	}

	private async Task<TileDataset<Wgs1984>> DownloadTileAsync(DownloadJob job, PixelRegion aoi, DbRoot root, KeyholeTile tile)
	{
		foreach (var gotTile in EnumerateFallbackTiles(tile))
		{
			if (await root.GetNodeAsync(gotTile) is not TileNode node)
				continue;

			foreach (var dt in node.GetAllDatedTiles().SortByNearestDates(t => t.Date, job.Dates))
			{
				try
				{
					if (job.ExactMatch && !dt.IsExactMatch)
						return EmptyDataset(tile, $"Exact date match not found for tile at {tile.Wgs84Center}. Closest layer date found: {DateString(dt.DatedElement.Date)}");

					if (await RetryHttpAsync(() => root.GetEarthAssetAsync(dt.DatedElement)) is not byte[] imageBts)
						continue;

					var dataset = OpenDataset(imageBts);
					string? message = null;

					if (gotTile.Level != tile.Level)
					{
						dataset = ResizeTile(gotTile, dataset, tile);
						message = dt.DatedElement.Date == default
							? $"Substituting level {gotTile.Level} default imagery of unknown date for tile at {tile.Wgs84Center}"
							: $"Substituting level {gotTile.Level} imagery from {DateString(dt.DatedElement.Date)} for tile at {tile.Wgs84Center}";
					}
					else if (!dt.IsExactMatch)
						message = dt.DatedElement.Date == default
							? $"Substituting default imagery of unknown date for tile at {tile.Wgs84Center}"
							: $"Substituting imagery from {DateString(dt.DatedElement.Date)} for tile at {tile.Wgs84Center}";

					dataset = TrimDataset(dataset, aoi, tile);

					return new(tile)
					{
						Dataset = dataset,
						Message = message
					};
				}
				catch (HttpRequestException)
				{ /* Failed to get a dated tile image. Try again with the next nearest date.*/ }
			}
		}

		return EmptyDataset(tile);
	}

	#endregion

	#region Common

	private async Task<DownloadResult> RunCommonAsync<T>(
		DownloadJob job,
		FileInfo saveFile,
		GeoRegion<T> region,
		long tileCount,
		IEnumerable<Task<TileDataset<T>>> generator,
		IProgress<DownloadProgress>? progress,
		CancellationToken cancellationToken)
		where T : IGeoCoordinate<T>
	{
		var tempFile = Path.GetTempFileName();
		long numTilesProcessed = 0;
		long numTilesDownload = 0;
		var processor = new ParallelProcessor<TileDataset<T>>(NormalizeParallelism(job.DownloadParallelism));

		using var fileLock = saveFile.Create();
		try
		{
			using var image = new EarthImage<T>(region, job.ZoomLevel, tempFile);
			using Dataset? missingTile = CreateMissingTile();

			await foreach (var tds in processor.EnumerateResults(generator, cancellationToken))
				using (tds)
				{
					cancellationToken.ThrowIfCancellationRequested();

					if (tds.Dataset is null)
					{
						image.AddTile(tds.Tile, missingTile);
					}
					else
					{
						image.AddTile(tds.Tile, tds.Dataset);
						numTilesDownload++;
					}

					if (tds.Message is not null)
					{
						progress?.Report(new DownloadProgress
						{
							Stage = DownloadStage.DownloadingTiles,
							Progress = tileCount == 0 ? 1 : numTilesProcessed / (double)tileCount,
							ProcessedTiles = numTilesProcessed,
							DownloadedTiles = numTilesDownload,
							TotalTiles = tileCount,
							Warning = tds.Message
						});
					}

					numTilesProcessed++;
					progress?.Report(new DownloadProgress
					{
						Stage = DownloadStage.DownloadingTiles,
						Progress = tileCount == 0 ? 1 : numTilesProcessed / (double)tileCount,
						ProcessedTiles = numTilesProcessed,
						DownloadedTiles = numTilesDownload,
						TotalTiles = tileCount
					});
				}

			fileLock.Dispose();

			if (numTilesDownload == 0)
			{
				if (saveFile.Exists)
					saveFile.Delete();

				progress?.Report(new DownloadProgress
				{
					Stage = DownloadStage.Completed,
					Progress = 1,
					ProcessedTiles = numTilesProcessed,
					DownloadedTiles = numTilesDownload,
					TotalTiles = tileCount
				});

				return new DownloadResult
				{
					OutputPath = saveFile.FullName,
					TotalTiles = tileCount,
					DownloadedTiles = numTilesDownload,
					Saved = false
				};
			}

			progress?.Report(new DownloadProgress
			{
				Stage = DownloadStage.SavingImage,
				Progress = 0,
				Status = "Saving Image",
				ProcessedTiles = numTilesProcessed,
				DownloadedTiles = numTilesDownload,
				TotalTiles = tileCount
			});

			image.Saving += (_, e) =>
			{
				progress?.Report(new DownloadProgress
				{
					Stage = DownloadStage.SavingImage,
					Progress = e.Progress,
					ProcessedTiles = numTilesProcessed,
					DownloadedTiles = numTilesDownload,
					TotalTiles = tileCount
				});
			};
			image.Save(
				saveFile.FullName,
				job.TargetSpatialReference,
				NormalizeParallelism(job.SaveParallelism),
				job.ScaleFactor,
				job.OffsetX,
				job.OffsetY,
				job.ScaleFirst);

			progress?.Report(new DownloadProgress
			{
				Stage = DownloadStage.Completed,
				Progress = 1,
				ProcessedTiles = numTilesProcessed,
				DownloadedTiles = numTilesDownload,
				TotalTiles = tileCount
			});

			return new DownloadResult
			{
				OutputPath = saveFile.FullName,
				TotalTiles = tileCount,
				DownloadedTiles = numTilesDownload,
				Saved = true
			};
		}
		finally
		{
			if (File.Exists(tempFile))
				File.Delete(tempFile);
		}
	}

	private static IEnumerable<TTile> EnumerateTiles<TTile, TCoordinate>(
		GeoRegion<TCoordinate> region,
		int zoomLevel,
		IProgress<DownloadProgress>? progress,
		CancellationToken cancellationToken)
		where TTile : ITile<TTile, TCoordinate>
		where TCoordinate : IGeoCoordinate<TCoordinate>
	{
		var allRectStats = region.Polygons.Select(p => p.GetRectangularRegionStats<TTile>(zoomLevel)).ToArray();
		double totalTileCount = allRectStats.Sum(s => s.TileCount);
		long numTilesChecked = 0;

		progress?.Report(new DownloadProgress
		{
			Stage = DownloadStage.FindingTiles,
			Progress = 0,
			Status = "Finding Tiles Inside Region",
			TotalTiles = (long)totalTileCount
		});

		for (int i = 0; i < allRectStats.Length; i++)
		{
			var polygon = region.Polygons[i];
			var stats = allRectStats[i];
			var polygonTiles = polygon.EnumerateTiles<TTile>(stats, () =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				var progressValue = totalTileCount == 0 ? 1 : ++numTilesChecked / totalTileCount;
				progress?.Report(new DownloadProgress
				{
					Stage = DownloadStage.FindingTiles,
					Progress = progressValue,
					ProcessedTiles = numTilesChecked,
					TotalTiles = (long)totalTileCount
				});
			});
			foreach (var tile in polygonTiles)
				yield return tile;
		}
	}

	private static Dataset ResizeTile(ITile gotTile, Dataset gotDataset, ITile tile)
	{
		var dimScale = 1 << (tile.Level - gotTile.Level);
		var diffX = tile.Column - gotTile.Column * dimScale;
		var diffY = tile.Row - gotTile.Row * dimScale;

		int side = TILE_SIZE / dimScale;

		int xstart = diffX * side, xend = xstart + side, ystart = diffY * side, yend = ystart + side;

		if (!gotTile.RowsIncreaseToSouth)
			(ystart, yend) = (TILE_SIZE - yend, TILE_SIZE - ystart);

		var image = new TileImage(gotDataset);
		var enlarged = new TileImage(TILE_SIZE, TILE_SIZE, NUM_BANDS);

		for (int xr = xstart, xw = 0; xr < xend; xr++, xw += dimScale)
		{
			for (int yr = ystart, yw = 0; yr < yend; yr++, yw += dimScale)
			{
				var pixel = image.GetPixel(xr, yr);

				for (int dx = 0; dx < dimScale; dx++)
				{
					for (int dy = 0; dy < dimScale; dy++)
					{
						enlarged.SetPixel(xw + dx, yw + dy, pixel);
					}
				}
			}
		}
		gotDataset.Dispose();
		return enlarged.ToDataset();
	}

	private static Dataset OpenDataset(byte[] jpgBytes)
	{
		const GDAL_OF openOptions = GDAL_OF.RASTER | GDAL_OF.INTERNAL | GDAL_OF.READONLY;
		string memFile = $"/vsimem/{Guid.NewGuid()}.jpeg";

		try
		{
			Gdal.FileFromMemBuffer(memFile, jpgBytes);
			return Gdal.OpenEx(memFile, (uint)openOptions, ["JPEG"], null, []);
		}
		finally
		{
			Gdal.Unlink(memFile);
		}
	}

	private static Dataset TrimDataset<T>(Dataset image, PixelRegion aoi, ITile<T> tile)
		where T : IGeoCoordinate<T>
	{
		if (aoi.PolygonIntersects(tile.GetGeoPolygon().ToPixelPolygon(tile.Level)))
		{
			var gpx = tile.GetTopLeftPixel();

			var tileImage = new TileImage(image);
			var zeroPixel = Enumerable.Repeat((byte)0, image.RasterCount).ToArray();

			for (int y = 0; y < image.RasterYSize; y++)
			{
				for (int x = 0; x < image.RasterXSize; x++)
				{
					if (!aoi.ContainsPoint(new PixelPoint(aoi.ZoomLevel, gpx.X + x + 0.5, gpx.Y + y + 0.5)))
						tileImage.SetPixel(x, y, zeroPixel);
				}
			}
			image.Dispose();
			return tileImage.ToDataset();
		}
		else return image;
	}

	private static Dataset CreateMissingTile()
	{
		int pixelSpacing = (int)Math.Ceiling(TILE_SIZE / 3d);

		var image = new TileImage(TILE_SIZE, TILE_SIZE, NUM_BANDS);
		byte[] color = [0, 0, 1];
		for (int i = 0; i < TILE_SIZE; i += pixelSpacing)
		{
			image.SetPixel(0, i, color);
			image.SetPixel(i, 0, color);
		}
		return image.ToDataset();
	}

	private static TileDataset<T> EmptyDataset<T>(ITile<T> tile, string? messageOverride = null) where T : IGeoCoordinate<T> => new(tile)
	{
		Message = messageOverride ?? $"No imagery available for tile at {tile.Wgs84Center}"
	};

	private static IEnumerable<EsriTile> EnumerateFallbackTiles(EsriTile tile)
	{
		var current = tile;
		for (int i = 0; i <= 2; i++)
		{
			yield return current;
			if (current.Level < 2)
				yield break;

			current = EsriTile.Create(current.Row / 2, current.Column / 2, current.Level - 1);
		}
	}

	private static IEnumerable<KeyholeTile> EnumerateFallbackTiles(KeyholeTile tile)
	{
		var current = tile;
		for (int i = 0; i <= 2; i++)
		{
			yield return current;
			if (current.Level < 2)
				yield break;

			current = KeyholeTile.Create(current.Row / 2, current.Column / 2, current.Level - 1);
		}
	}

	private static int NormalizeParallelism(int parallelism)
		=> Math.Clamp(parallelism <= 0 ? Environment.ProcessorCount : parallelism, 1, 100);

	private static async Task<T> RetryHttpAsync<T>(Func<Task<T>> action)
	{
		const int maxAttempts = 3;

		for (int attempt = 1; ; attempt++)
		{
			try
			{
				return await action();
			}
			catch (HttpRequestException) when (attempt < maxAttempts)
			{
				await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << (attempt - 1))));
			}
		}
	}

	private static string DateString(DateOnly date) => date.ToString("yyyy/MM/dd");

	private sealed class TileImage
	{
		private byte[] ImageBytes { get; }
		private int BandCount { get; }
		private int[] BandMap { get; }
		private int RasterX { get; }
		private int RasterY { get; }

		public TileImage(Dataset tile)
		{
			ArgumentNullException.ThrowIfNull(tile, nameof(tile));

			BandCount = tile.RasterCount;
			BandMap = Enumerable.Range(1, BandCount).ToArray();
			RasterX = tile.RasterXSize;
			RasterY = tile.RasterYSize;

			ImageBytes = GC.AllocateUninitializedArray<byte>(RasterX * RasterY * BandCount);
			tile.ReadRaster(0, 0, RasterX, RasterY, ImageBytes, RasterX, RasterY, BandCount, BandMap, BandCount, RasterX * BandCount, 1);
		}

		public TileImage(int width, int height, int bandCount)
		{
			BandCount = bandCount;
			BandMap = Enumerable.Range(1, BandCount).ToArray();
			RasterX = width;
			RasterY = height;
			ImageBytes = new byte[RasterX * RasterY * BandCount];
		}

		public Dataset ToDataset()
		{
			using var tifDriver = Gdal.GetDriverByName("MEM");
			var memDataset = tifDriver.Create("", RasterX, RasterY, BandCount, DataType.GDT_Byte, null);
			memDataset.WriteRaster(0, 0, RasterX, RasterY, ImageBytes, RasterX, RasterY, BandCount, BandMap, BandCount, RasterX * BandCount, 1);
			return memDataset;
		}

		public byte[] GetPixel(int x, int y)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(x, nameof(x));
			ArgumentOutOfRangeException.ThrowIfNegative(y, nameof(y));
			ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, RasterX, nameof(x));
			ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, RasterY, nameof(y));
			var index = (y * RasterX + x) * BandCount;
			var pixel = new byte[BandCount];
			for (int i = 0; i < BandCount; i++)
			{
				if (BandMap[i] != 0)
					pixel[i] = ImageBytes[index + i];
			}
			return pixel;
		}

		public void SetPixel(int x, int y, byte[] values)
		{
			ArgumentNullException.ThrowIfNull(values, nameof(values));
			ArgumentOutOfRangeException.ThrowIfNegative(x, nameof(x));
			ArgumentOutOfRangeException.ThrowIfNegative(y, nameof(y));
			ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, RasterX, nameof(x));
			ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, RasterY, nameof(y));
			if (values.Length != BandCount)
				throw new ArgumentOutOfRangeException(nameof(values));

			var index = (y * RasterX + x) * BandCount;

			for (int i = 0; i < BandCount; i++)
			{
				if (BandMap[i] != 0)
					ImageBytes[index + i] = values[i];
			}
		}
	}

	#endregion
}
