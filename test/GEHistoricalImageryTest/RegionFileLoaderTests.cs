using GEHistoricalImagery;
using System.IO.Compression;

namespace GEHistoricalImageryTest;

[TestClass]
public sealed class RegionFileLoaderTests
{
	[TestMethod]
	public void ZippedShapefileRequiresShapeEntry()
	{
		var zipPath = CreateZip("region.dbf", "placeholder");
		try
		{
			var ex = Assert.Throws<InvalidDataException>(() => RegionFileLoader.LoadOptions(zipPath));
			StringAssert.Contains(ex.Message, "does not contain a shapefile");
		}
		finally
		{
			File.Delete(zipPath);
		}
	}

	[TestMethod]
	public void ZippedShapefileRejectsUnsafePaths()
	{
		var zipPath = CreateZip("../region.shp", "placeholder");
		try
		{
			var ex = Assert.Throws<InvalidDataException>(() => RegionFileLoader.LoadOptions(zipPath));
			StringAssert.Contains(ex.Message, "unsafe path");
		}
		finally
		{
			File.Delete(zipPath);
		}
	}

	private static string CreateZip(string entryName, string contents)
	{
		var zipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
		using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
		var entry = archive.CreateEntry(entryName);
		using var writer = new StreamWriter(entry.Open());
		writer.Write(contents);
		return zipPath;
	}
}
