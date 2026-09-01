using LibEsri;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;

namespace GEHistoricalImagery;

public sealed class DownloadService
{
    private const int TILE_SIZE = 256;

    public async Task<DownloadResult> RunAsync(DownloadJob job, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ValidateJob(job);
        cancellationToken.ThrowIfCancellationRequested();
        GdalLib.Register();

        var saveFile = new FileInfo(job.OutputPath.ReplaceUnixHomeDir());
        if (saveFile.Exists)
            throw new IOException($"Output file already exists: {saveFile.FullName}");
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
        var wayBack = await WayBack.CreateAsync(ResolveOptionalHttpCache(job.CacheDir), cancellationToken: cancellationToken);
        using var mercAoi = job.Region.Transform<WebMercator>();
        var regionTiles = EnumerateTiles<EsriTile, WebMercator>(mercAoi, job.ZoomLevel, progress, cancellationToken).ToArray();

        return await RunCommonAsync(job, saveFile, mercAoi, regionTiles.Length, GenerateWork(), progress, cancellationToken);

        IEnumerable<Task<TileDataset<WebMercator>>> GenerateWork()
        {
            if (job.LayerDate)
            {
                var datedLayer = wayBack.Layers.SortByNearestDates(job.Dates, MatchType(job)).FirstOrDefault();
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
                else if (MatchType(job) == DateMatchType.Exact && !datedLayer.IsExactMatch)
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
                return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, mercAoi, wayBack, t, datedLayer.DatedElement, cancellationToken), cancellationToken));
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
                return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, mercAoi, wayBack, t, cancellationToken), cancellationToken));
            }
        }
    }

    private async Task<TileDataset<WebMercator>> DownloadTileAsync(DownloadJob job, GeoRegion<WebMercator> aoi, WayBack wayBack, EsriTile tile, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var gotTile in EnumerateFallbackTiles(tile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dmr = await wayBack.GetDatesAsync(gotTile).GetClosestDatedElement(job.Dates, MatchType(job));
                if (dmr is null)
                    continue;

                if (MatchType(job) == DateMatchType.Exact && !dmr.IsExactMatch)
                    return EmptyDataset(tile, $"Could not find an exact date match for tile at {tile.Wgs84Center} Closest tile date found: {DateString(dmr.DatedElement.CaptureDate)}");

                var imageBts = await RetryHttpAsync(() => wayBack.DownloadTileAsync(dmr.DatedElement.Layer, dmr.DatedElement.Tile), cancellationToken);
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

    private async Task<TileDataset<WebMercator>> DownloadTileAsync(DownloadJob job, GeoRegion<WebMercator> aoi, WayBack wayBack, EsriTile tile, LibEsri.Layer layer, CancellationToken cancellationToken)
    {
        foreach (var gotTile in EnumerateFallbackTiles(tile))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var imageBts = await RetryHttpAsync(() => wayBack.DownloadTileAsync(layer, gotTile), cancellationToken);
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
        var root = await DbRoot.CreateAsync(Database.TimeMachine, ResolveOptionalHttpCache(job.CacheDir), cancellationToken: cancellationToken);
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
            return regionTiles.Select(t => Task.Run(() => DownloadTileAsync(job, job.Region, root, t, cancellationToken), cancellationToken));
        }
    }

    private async Task<TileDataset<Wgs1984>> DownloadTileAsync(DownloadJob job, GeoRegion<Wgs1984> aoi, DbRoot root, KeyholeTile tile, CancellationToken cancellationToken)
    {
        foreach (var gotTile in EnumerateFallbackTiles(tile))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await root.GetNodeAsync(gotTile) is not TileNode node)
                continue;

            foreach (var dt in node.GetAllDatedTiles().SortByNearestDates(job.Dates, MatchType(job)))
            {
                try
                {
                    if (MatchType(job) == DateMatchType.Exact && !dt.IsExactMatch)
                        return EmptyDataset(tile, $"Exact date match not found for tile at {tile.Wgs84Center}. Closest layer date found: {DateString(dt.DatedElement.Date)}");

                    if (await RetryHttpAsync(() => root.GetEarthAssetAsync(dt.DatedElement), cancellationToken) is not byte[] imageBts)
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
        string? tempFile = null;
        long numTilesProcessed = 0;
        long numTilesDownload = 0;
        var processor = new ParallelProcessor<TileDataset<T>>(NormalizeParallelism(job.DownloadParallelism));

        using var fileLock = new FileStream(saveFile.FullName, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bool saved = false;
        try
        {
            tempFile = Path.GetTempFileName();
            using var image = new EarthImage<T>(region, job.ZoomLevel, tempFile);

            await foreach (var tds in processor.EnumerateResults(generator, cancellationToken))
                using (tds)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (tds.Dataset is not null)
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

            cancellationToken.ThrowIfCancellationRequested();
            image.Saving += (_, e) =>
            {
                e.Continue = !cancellationToken.IsCancellationRequested;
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
                CreateRasterOptions(job),
                job.TargetSpatialReference,
                NormalizeParallelism(job.SaveParallelism),
                job.ScaleFactor,
                job.OffsetX,
                job.OffsetY,
                job.ScaleFirst);
            cancellationToken.ThrowIfCancellationRequested();
            saved = true;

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
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            fileLock.Dispose();
            if (!saved && File.Exists(saveFile.FullName))
                File.Delete(saveFile.FullName);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    private static IEnumerable<TTile> EnumerateTiles<TTile, TCoordinate>(
        GeoRegion<TCoordinate> region,
        int zoomLevel,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
        where TTile : IGeoTile<TTile, TCoordinate>
        where TCoordinate : IGeoCoordinate<TCoordinate>
    {
        var totalTileCount = region.GetRectangularRegionStats<TTile>(zoomLevel).TileCount;

        progress?.Report(new DownloadProgress
        {
            Stage = DownloadStage.FindingTiles,
            Progress = 0,
            Status = "Finding Tiles Inside Region",
            TotalTiles = (long)totalTileCount
        });

        var tileProgress = new InlineProgress<double>(value =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            progress?.Report(new DownloadProgress
            {
                Stage = DownloadStage.FindingTiles,
                Progress = value,
                ProcessedTiles = (long)Math.Round(value * totalTileCount),
                TotalTiles = totalTileCount
            });
        });

        foreach (var tile in region.EnumerateTiles<TTile>(zoomLevel, tileProgress).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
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

        using var image = new TileImage(gotDataset);
        using var enlarged = new TileImage(TILE_SIZE, TILE_SIZE, image.BandCount);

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

    internal static Dataset TrimDataset<T>(Dataset image, GeoRegion<T> aoi, IGeoTile<T> tile)
        where T : IGeoCoordinate<T>
    {
        bool returnOriginal = false;
        try
        {
            using Geometry tileGeometry = tile.GetPolygon();
            using Geometry intersection = aoi.Intersect(tileGeometry);
            if (intersection.Contains(tileGeometry))
            {
                returnOriginal = true;
                return image;
            }
            var geoTransform = tile.GetGeoTransform();
            var minX = geoTransform.UpperLeft_X + geoTransform.PixelWidth / 2;
            var minY = geoTransform.UpperLeft_Y + geoTransform.PixelHeight / 2;
            using Geometry point = new(wkbGeometryType.wkbPoint);
            using var tileImage = new TileImage(image);
            for (int y = 0; y < image.RasterYSize; y++)
            {
                for (int x = 0; x < image.RasterXSize; x++)
                {
                    point.SetPoint_2D(0, minX + x * geoTransform.PixelWidth, minY + y * geoTransform.PixelHeight);
                    if (!intersection.Contains(point))
                        tileImage.SetNoData(x, y);
                }
            }
            return tileImage.ToDataset();
        }
        finally
        {
            if (!returnOriginal) image.Dispose();
        }
    }

    private static TileDataset<T> EmptyDataset<T>(IGeoTile<T> tile, string? messageOverride = null) where T : IGeoCoordinate<T> => new(tile)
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

    private static string? ResolveOptionalHttpCache(string? cacheDir)
        => cacheDir is null ? null : CachePaths.ResolveHttpCacheDir(cacheDir);

    private static async Task<T> RetryHttpAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await action().ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << (attempt - 1))), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string DateString(DateOnly date) => date.ToString("yyyy/MM/dd");

    private static DateMatchType MatchType(DownloadJob job)
        => job.ExactMatch ? DateMatchType.Exact : job.DateMatch;


    internal static RasterOptions CreateRasterOptions(DownloadJob job)
    {
        var defaults = job.OutputFormat switch
        {
            "GTiff" => RasterOptions.GTiff_Jpeg,
            "COG" => RasterOptions.COG_Jpeg,
            _ => new RasterOptions(job.OutputFormat)
        };
        var options = new RasterOptions(defaults.DriverName, defaults.Options.Select(p => (p.Key, p.Value)).ToArray());
        foreach (var pair in job.CreationOptions)
            options.Options[pair.Key] = pair.Value;
        return options;
    }

    #endregion
}
