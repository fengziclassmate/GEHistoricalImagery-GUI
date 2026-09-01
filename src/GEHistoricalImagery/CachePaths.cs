namespace GEHistoricalImagery;

public static class CachePaths
{
	private const string APP_FOLDER = "GEHistoricalImagery";

	public static string Root
		=> Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), APP_FOLDER);

	public static string HttpCache
		=> Path.Combine(Root, "http-cache");

	public static string AvailabilityCache
		=> Path.Combine(Root, "availability-cache");

	public static string ResolveHttpCacheDir(string? cacheDir)
		=> ResolveCacheDir(cacheDir, HttpCache);

	public static string ResolveAvailabilityCacheDir(string? cacheDir)
		=> ResolveCacheDir(cacheDir, AvailabilityCache);

	private static string ResolveCacheDir(string? cacheDir, string defaultDir)
	{
		var resolved = string.IsNullOrWhiteSpace(cacheDir)
			? defaultDir
			: cacheDir.ReplaceUnixHomeDir();

		Directory.CreateDirectory(resolved);
		return resolved;
	}
}
