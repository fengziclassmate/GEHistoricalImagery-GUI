using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;
using OSGeo.OSR;
using System.Globalization;
using System.IO.Compression;

namespace GEHistoricalImagery;

public sealed record RegionFileOption(
    string Name,
    GeoRegion<Wgs1984> Region,
    double AreaSquareMeters,
    IReadOnlyDictionary<string, string>? Attributes = null);

public static class RegionFileLoader
{
    public static IReadOnlyList<RegionFileOption> LoadOptions(string path)
    {
        var regionFile = path.ReplaceUnixHomeDir();
        var extension = Path.GetExtension(regionFile).ToLowerInvariant();

        return extension switch
        {
            ".shp" => LoadVectorFile(regionFile),
            ".zip" => LoadZippedShapeFile(regionFile),
            ".kml" or ".kmz" => LoadKeyholeFile(regionFile),
            _ => throw new InvalidDataException("Region file must be a kmz, kml, shp, or zipped shapefile.")
        };
    }

    private static IReadOnlyList<RegionFileOption> LoadKeyholeFile(string regionFile)
    {
        if (!File.Exists(regionFile))
            throw new FileNotFoundException("Region file not found.", regionFile);

        GdalLib.Register();
        using var keyhole = KmlFile.Parse(regionFile)
            ?? throw new InvalidDataException("Invalid KML/KMZ region file.");

        var options = keyhole.Placemarks
            .Where(placemark => placemark.GeodesicArea > 0)
            .Select((placemark, index) => CreateOption(placemark, index, Path.GetFileNameWithoutExtension(regionFile)))
            .ToArray();

        return options.Length > 0
            ? options
            : throw new InvalidDataException("KML/KMZ file does not contain polygon geometry.");
    }

    private static IReadOnlyList<RegionFileOption> LoadVectorFile(string regionFile)
    {
        if (!File.Exists(regionFile))
            throw new FileNotFoundException("Region file not found.", regionFile);

        var missingSidecars = new[] { ".shx", ".dbf" }
            .Select(extension => Path.ChangeExtension(regionFile, extension))
            .Where(sidecar => !File.Exists(sidecar))
            .ToArray();
        if (missingSidecars.Length > 0)
            throw new FileNotFoundException("Shapefile sidecar missing: " + string.Join(", ", missingSidecars));

        GdalLib.Register();
        using var dataset = Gdal.OpenEx(regionFile, (uint)(GDAL_OF.VECTOR | GDAL_OF.READONLY), null, null, null)
            ?? throw new InvalidDataException($"Invalid shapefile: {regionFile}");
        var fallbackName = Path.GetFileNameWithoutExtension(regionFile);
        var options = new List<RegionFileOption>();

        try
        {
            for (int layerIndex = 0; layerIndex < dataset.GetLayerCount(); layerIndex++)
            {
                using var layer = dataset.GetLayer(layerIndex);
                using var layerSrs = layer.GetSpatialRef();
                if (layerSrs is null)
                    throw new InvalidDataException("Shapefile coordinate reference system is missing or invalid. Include its original .prj file; coordinates will not be guessed.");
                Feature? feature;
                while ((feature = layer.GetNextFeature()) is not null)
                {
                    using (feature)
                    using (var placemark = Placemark.CreatePolygon(feature))
                    {
                        if (placemark is not null && placemark.GeodesicArea != 0)
                            options.Add(CreateOption(placemark, options.Count, fallbackName));
                    }
                }
            }

            if (options.Count == 0)
                throw new InvalidDataException("Shapefile does not contain polygon geometry.");
            if (options.Count > 1)
            {
                using var multi = new Geometry(wkbGeometryType.wkbMultiPolygon);
                using var sr = new SpatialReference(null);
                sr.Import<Wgs1984>();
                multi.AssignSpatialReference(sr);
                foreach (var option in options)
                {
                    using var geometry = option.Region.GetMultiPolygon();
                    for (int i = 0; i < geometry.GetGeometryCount(); i++)
                    {
                        using var polygon = geometry.GetGeometryRef(i);
                        multi.AddGeometry(polygon);
                    }
                }
                using var union = multi.UnionCascaded()
                    ?? throw new InvalidDataException("Unable to combine shapefile polygons.");
                options.Insert(0, new RegionFileOption(fallbackName + " (all features)", GeoRegion<Wgs1984>.Create(union), union.GeodesicArea()));
            }
            return options;
        }
        catch
        {
            foreach (var option in options) option.Region.Dispose();
            throw;
        }
    }

    private static RegionFileOption CreateOption(Placemark placemark, int index, string fallbackName)
    {
        using var wgs84Geometry = TransformToWgs84(placemark.Geometry);
        var region = GeoRegion<Wgs1984>.Create(wgs84Geometry);
        var attributes = placemark.Fields.ToDictionary(
            field => field.Key,
            field => Convert.ToString(field.Value, CultureInfo.InvariantCulture) ?? string.Empty,
            StringComparer.OrdinalIgnoreCase);
        var name = string.IsNullOrWhiteSpace(placemark.Name)
            ? index == 0 ? fallbackName : $"{fallbackName} #{index + 1}"
            : placemark.Name;

        return new RegionFileOption(name, region, wgs84Geometry.GeodesicArea(), attributes);
    }

    private static Geometry TransformToWgs84(Geometry sourceGeometry)
    {
        var geometry = sourceGeometry.Clone();
        try
        {
            geometry.FlattenTo2D();
            using var destination = new SpatialReference(null);
            destination.Import<Wgs1984>();
            using var source = geometry.GetSpatialReference();
            if (source is null)
                throw new InvalidDataException("Region coordinate reference system is missing.");
            source.ApplyAxisMap();
            if (source.IsSame(destination, []) == 0)
            {
                using var transform = new CoordinateTransformation(source, destination);
                if (geometry.Transform(transform) != 0)
                    throw new InvalidDataException("Failed to transform region coordinates to WGS84.");
            }
            geometry.AssignSpatialReference(destination);
            if (!geometry.IsValid())
                throw new InvalidDataException("Region contains invalid polygon geometry. Repair it in your GIS before importing.");
            using var envelope = new Envelope();
            geometry.GetEnvelope(envelope);
            if (!double.IsFinite(envelope.MinY) || !double.IsFinite(envelope.MaxY) ||
                !double.IsFinite(envelope.MinX) || !double.IsFinite(envelope.MaxX) ||
                envelope.MinY < -85.05 || envelope.MaxY > 85.05)
                throw new InvalidDataException("Region is outside the supported imagery latitude range [-85.05, 85.05].");
            return geometry;
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    private static IReadOnlyList<RegionFileOption> LoadZippedShapeFile(string zipFile)
    {
        if (!File.Exists(zipFile))
            throw new FileNotFoundException("Region file not found.", zipFile);

        var tempRoot = Path.Combine(Path.GetTempPath(), "gehistoricalimagery-region-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            using var archive = ZipFile.OpenRead(zipFile);
            var shapeEntries = archive.Entries
                .Where(entry => entry.Name.Length > 0 && Path.GetExtension(entry.Name).Equals(".shp", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (shapeEntries.Length != 1)
                throw new InvalidDataException("Zip file must contain exactly one shapefile.");

            string? extractedShapeFile = null;
            foreach (var entry in archive.Entries.Where(entry => entry.Name.Length > 0))
            {
                var destinationPath = GetSafeExtractPath(tempRoot, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                entry.ExtractToFile(destinationPath, overwrite: true);
                if (ReferenceEquals(entry, shapeEntries[0]))
                    extractedShapeFile = destinationPath;
            }

            if (extractedShapeFile is null)
                throw new InvalidDataException("Zip file does not contain a readable shapefile.");

            return LoadVectorFile(extractedShapeFile)
                .Select(option => option with { Name = $"{Path.GetFileNameWithoutExtension(zipFile)}:{option.Name}" })
                .ToArray();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static string GetSafeExtractPath(string rootDirectory, string entryName)
    {
        var normalizedEntryName = entryName.Replace('\\', '/').TrimStart('/');
        if (normalizedEntryName.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Zip file contains an unsafe path.");

        var rootPath = Path.GetFullPath(rootDirectory);
        var destinationPath = Path.GetFullPath(Path.Combine(rootPath, normalizedEntryName.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;

        if (!destinationPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Zip file contains an unsafe path.");

        return destinationPath;
    }
}
