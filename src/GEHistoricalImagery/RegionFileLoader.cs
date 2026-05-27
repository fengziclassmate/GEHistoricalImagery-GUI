using GEHistoricalImagery.Kml;
using LibMapCommon;
using LibMapCommon.Geometry;
using OSGeo.GDAL;
using OSGeo.OGR;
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
		var regionFile = PathHelper.ReplaceUnixHomeDir(path);
		var extension = Path.GetExtension(regionFile).ToLowerInvariant();

		return extension switch
		{
			".shp" => LoadShapeFile(regionFile),
			".zip" => LoadZippedShapeFile(regionFile),
			".kml" or ".kmz" => LoadKeyholeFile(regionFile),
			_ => throw new InvalidDataException("Region file must be a kmz, kml, shp, or zipped shapefile.")
		};
	}

	private static IReadOnlyList<RegionFileOption> LoadKeyholeFile(string regionFile)
	{
		var placemarks = Placemark.LoadFromKeyhole(regionFile)?
			.Where(p => p.Type is PlacemarkType.LineString or PlacemarkType.Polygon)
			.ToArray();

		if (placemarks is null)
			throw new InvalidDataException("Invalid region file.");

		return placemarks
			.Select(p => new RegionFileOption(p.Name, GeoRegion<Wgs1984>.Create(p.Coordinates), p.GetArea()))
			.Where(p => p.AreaSquareMeters > 0)
			.ToArray();
	}

	private static IReadOnlyList<RegionFileOption> LoadShapeFile(string regionFile)
	{
		if (!File.Exists(regionFile))
			throw new FileNotFoundException("Region file not found.", regionFile);

		var missingSidecars = new[] { ".shx", ".dbf" }
			.Select(extension => Path.ChangeExtension(regionFile, extension))
			.Where(path => !File.Exists(path))
			.ToArray();
		if (missingSidecars.Length > 0)
			throw new FileNotFoundException("Shapefile sidecar missing: " + string.Join(", ", missingSidecars));

		if (!File.Exists(Path.ChangeExtension(regionFile, ".prj")))
			Console.Error.WriteLine("Warning: shapefile .prj file is missing. Coordinates will be treated as WGS84 longitude/latitude.");

		GdalLib.Register();

		using var dataSource = Ogr.Open(regionFile, 0);
		if (dataSource is null)
			throw new InvalidDataException($"Invalid shapefile: {regionFile}");

		var shapePolygons = dataSource.GetPolygons().ToArray();
		if (shapePolygons.Length == 0)
			throw new InvalidDataException("Shapefile does not contain polygon geometry.");

		var region = GeoRegion<Wgs1984>.Create(shapePolygons.Select(p => p.Polygon).ToArray());
		return
		[
			new RegionFileOption(
				Path.GetFileNameWithoutExtension(regionFile),
				region,
				GetApproximateArea(region),
			null)
		];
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

			if (shapeEntries.Length == 0)
				throw new InvalidDataException("Zip file does not contain a shapefile.");
			if (shapeEntries.Length > 1)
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

			return LoadShapeFile(extractedShapeFile)
				.Select(option => option with
				{
					Name = $"{Path.GetFileNameWithoutExtension(zipFile)}:{option.Name}"
				})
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

	private static double GetApproximateArea(GeoRegion<Wgs1984> region)
	{
		double area = 0;
		foreach (var polygon in region.Polygons)
			area += GetApproximateArea(polygon);

		return area;
	}

	private static double GetApproximateArea(GeoPolygon<Wgs1984> polygon)
	{
		double sphericalExcess = 0;
		foreach (var triangle in polygon.TriangulatePolygon())
		{
			var v1 = triangle.Edges[0].Origin;
			var v2 = triangle.Edges[1].Origin;
			var v3 = triangle.Edges[2].Origin;

			var A = new Wgs1984(v1.Y, v1.X).ToRectangular();
			var B = new Wgs1984(v2.Y, v2.X).ToRectangular();
			var C = new Wgs1984(v3.Y, v3.X).ToRectangular();

			var a = Vector3.GetAngle(A, B, C);
			var b = Vector3.GetAngle(B, C, A);
			var c = Vector3.GetAngle(C, A, B);

			sphericalExcess += a + b + c - Math.PI;
		}

		return sphericalExcess * Math.Pow(WebMercator.Equator / 2 / Math.PI, 2);
	}
}
