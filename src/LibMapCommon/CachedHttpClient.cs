using LibMapCommon.IO;
using System.Net;
using System.Text;

namespace LibMapCommon;

public class CachedHttpClient
{
    // Share connection pools across short-lived queries and download jobs.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    });
    private readonly HttpClient HttpClient;
    private readonly bool RefreshCache;
    public DirectoryInfo? CacheDir { get; }
    public CancellationToken CancellationToken { get; }

    public CachedHttpClient(DirectoryInfo? cacheDir, bool refreshCache = false,
        CancellationToken cancellationToken = default, HttpClient? httpClient = null)
    {
        CacheDir = cacheDir;
        RefreshCache = refreshCache;
        CancellationToken = cancellationToken;
        HttpClient = httpClient ?? SharedHttpClient;
    }

    public Task<Stream> GetStreamAsync(string url)
        => HttpClient.GetStreamAsync(url, CancellationToken);

    public async Task<byte[]> GetBytesIfNewer(string url)
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (CacheDir?.Exists is not true)
            return await HttpClient.GetByteArrayAsync(url, CancellationToken);

        var path = Path.Combine(CacheDir.FullName, await UrlToFileNameAsync(url));
        await using var mutex = await AcquireCacheLockAsync(path);
        var cached = RefreshCache ? null : await ReadCacheAsync(path);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cached is not null)
            request.Headers.IfModifiedSince = File.GetLastWriteTimeUtc(path);
        using var response = await HttpClient.SendAsync(request, CancellationToken);
        if (cached is not null && response.StatusCode == HttpStatusCode.NotModified)
            return cached;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(CancellationToken);
        await WriteCacheAsync(path, bytes, response.Content.Headers.LastModified);
        return bytes;
    }

    public Task<byte[]> GetByteArrayAsync(string url, Action<Span<byte>>? postDownloadAction = null)
        => GetCachedAsync(url, null, async () =>
        {
            var data = await HttpClient.GetByteArrayAsync(url, CancellationToken);
            postDownloadAction?.Invoke(data);
            return data;
        });

    public Task<byte[]> PostByteArrayAsync(string url, HttpContent content, Action<Span<byte>>? postDownloadAction = null)
        => GetCachedAsync(url, content, async () =>
        {
            using var response = await HttpClient.PostAsync(url, content, CancellationToken);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadAsByteArrayAsync(CancellationToken);
            postDownloadAction?.Invoke(data);
            return data;
        });

    private async Task<byte[]> GetCachedAsync(string url, HttpContent? content, Func<Task<byte[]>> download)
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (CacheDir?.Exists is not true)
            return await download();

        var path = Path.Combine(CacheDir.FullName, await UrlToFileNameAsync(url, content));
        await using var mutex = await AcquireCacheLockAsync(path);
        if (!RefreshCache && await ReadCacheAsync(path) is { } cached)
            return cached;

        var data = await download();
        // Refresh skips reads, but writes through so a following download sees the new metadata.
        await WriteCacheAsync(path, data);
        return data;
    }

    public async Task DeleteCachedPageAsync(string url, HttpContent? content = null)
    {
        if (CacheDir is null) return;
        var path = Path.Combine(CacheDir.FullName, await UrlToFileNameAsync(url, content));
        await using var mutex = await AcquireCacheLockAsync(path);
        File.Delete(path);
    }

    private ValueTask<IAsyncDisposable> AcquireCacheLockAsync(string path)
        => AsyncMutex.AcquireAsync("Global\\" + HashString(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path), CancellationToken);

    private async Task<byte[]?> ReadCacheAsync(string path)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, CancellationToken);
            return bytes.Length > 0 ? bytes : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private async Task WriteCacheAsync(string path, byte[] bytes, DateTimeOffset? lastModified = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, CancellationToken);
            CancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            if (lastModified is { } timestamp)
                File.SetLastWriteTimeUtc(path, timestamp.UtcDateTime);
        }
        catch (IOException ex) { Console.Error.WriteLine($"Failed to cache {path}: {ex.Message}"); }
        catch (UnauthorizedAccessException ex) { Console.Error.WriteLine($"Failed to cache {path}: {ex.Message}"); }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<string> UrlToFileNameAsync(string url, HttpContent? content = null)
        => HashString(content is null ? url : url + await content.ReadAsStringAsync(CancellationToken));

    private static string HashString(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(value)));
}
