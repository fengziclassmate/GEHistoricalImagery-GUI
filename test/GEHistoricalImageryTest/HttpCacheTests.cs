using LibMapCommon;
using System.Net;
using System.Text;

namespace GEHistoricalImageryTest;

[TestClass]
public sealed class HttpCacheTests
{
    private DirectoryInfo _directory = null!;
    private const string Url = "https://test.invalid/metadata";

    [TestInitialize]
    public void Initialize() => _directory = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, "http-fixture-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefreshWritesThroughForSubsequentDownloads(bool post)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response((++calls).ToString()))));
        var normal = new CachedHttpClient(_directory, httpClient: http);
        var refresh = new CachedHttpClient(_directory, refreshCache: true, httpClient: http);
        Assert.AreEqual("1", await Read(normal));
        Assert.AreEqual("1", await Read(normal));
        Assert.AreEqual("2", await Read(refresh));
        Assert.AreEqual("2", await Read(normal));
        Assert.AreEqual(2, calls);
        Assert.HasCount(0, _directory.GetFiles("*.tmp"));

        async Task<string> Read(CachedHttpClient client)
        {
            using var content = new StringContent("same query");
            var bytes = post ? await client.PostByteArrayAsync(Url, content) : await client.GetByteArrayAsync(Url);
            return Encoding.UTF8.GetString(bytes);
        }
    }

    [TestMethod]
    public async Task FailedPostIsNotCached()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(
            ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response("ok"))));
        var client = new CachedHttpClient(_directory, httpClient: http);
        using var content1 = new StringContent("query");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostByteArrayAsync(Url, content1));
        using var content2 = new StringContent("query");
        Assert.AreEqual("ok", Encoding.UTF8.GetString(await client.PostByteArrayAsync(Url, content2)));
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task CancelledRequestReleasesCacheLockWithoutReplacingPreviousResult()
    {
        using var initialHttp = new HttpClient(new Handler((_, _) => Task.FromResult(Response("old"))));
        var cached = new CachedHttpClient(_directory, httpClient: initialHttp);
        await cached.GetByteArrayAsync(Url);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Response("never");
        }));
        var client = new CachedHttpClient(_directory, refreshCache: true, cancellationToken: cts.Token, httpClient: http);
        var pending = client.GetByteArrayAsync(Url);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual("old", Encoding.UTF8.GetString(await cached.GetByteArrayAsync(Url).WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.HasCount(0, _directory.GetFiles("*.tmp"));
    }

    [TestMethod]
    public async Task CancellingLockWaiterDoesNotReleaseActiveOwner()
    {
        int calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Response("owner");
        }));
        var owner = new CachedHttpClient(_directory, httpClient: http);
        using var cts = new CancellationTokenSource();
        var waiter = new CachedHttpClient(_directory, cancellationToken: cts.Token, httpClient: http);
        var first = owner.GetByteArrayAsync(Url);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = waiter.GetByteArrayAsync(Url);
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(1, calls);
            Assert.IsFalse(first.IsCompleted);
        }
        finally { release.TrySetResult(); await first.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [TestMethod]
    public async Task ConcurrentRequestsCoalesceThroughCache()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(50, token);
            return Response("shared");
        }));
        var client = new CachedHttpClient(_directory, httpClient: http);
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => client.GetByteArrayAsync(Url)))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, calls);
        Assert.IsTrue(results.All(result => Encoding.UTF8.GetString(result) == "shared"));
    }

    [TestMethod]
    public async Task ConditionalRequestCanReuseNotModifiedResponse()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            if (calls == 2)
            {
                Assert.IsNotNull(request.Headers.IfModifiedSince);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }
            Assert.IsNull(request.Headers.IfModifiedSince);
            var response = Response(calls.ToString());
            response.Content.Headers.LastModified = DateTimeOffset.UtcNow.AddDays(-1);
            return Task.FromResult(response);
        }));
        var client = new CachedHttpClient(_directory, httpClient: http);
        Assert.AreEqual("1", Encoding.UTF8.GetString(await client.GetBytesIfNewer(Url)));
        Assert.AreEqual("1", Encoding.UTF8.GetString(await client.GetBytesIfNewer(Url)));
        var refresh = new CachedHttpClient(_directory, refreshCache: true, httpClient: http);
        Assert.AreEqual("3", Encoding.UTF8.GetString(await refresh.GetBytesIfNewer(Url)));
    }

    private static HttpResponseMessage Response(string value)
        => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
