using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkshopVault.Core;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class LegacyDownloaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-legacy-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task DownloadAsync_SupportsFullDownloadAndRangeResume()
    {
        var payload = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            for (var reqIdx = 0; reqIdx < 2; reqIdx++)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

                long start = 0;
                while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 } line)
                {
                    if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["Range: bytes=".Length..].Trim().TrimEnd('-');
                        start = long.Parse(val);
                    }
                }

                var slice = payload.AsSpan((int)start).ToArray();
                var header = start > 0
                    ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {start}-{payload.Length - 1}/{payload.Length}\r\nContent-Length: {slice.Length}\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nContent-Length: {slice.Length}\r\nConnection: close\r\n\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cts.Token);
                await stream.WriteAsync(slice, cts.Token);
            }
        }, cts.Token);

        using var http = new HttpClient();
        var dest1 = Path.Combine(_root.FullName, "full");
        var url = $"http://127.0.0.1:{port}/mod.zip";
        var full = await LegacyDownloader.DownloadAsync(
            http, 1001, url, dest1, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(payload.Length, full.BytesDownloaded);
        Assert.Equal(0, full.BytesReused);
        Assert.Equal(payload, File.ReadAllBytes(full.FilePath));

        var dest2 = Path.Combine(_root.FullName, "resumed");
        Directory.CreateDirectory(dest2);
        var partialPath = Path.Combine(dest2, ".wv-legacy-1002-mod.zip.partial");
        File.WriteAllBytes(partialPath, payload[..10]);

        var resumed = await LegacyDownloader.DownloadAsync(
            http, 1002, url, dest2, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(10, resumed.BytesReused);
        Assert.Equal(payload.Length - 10, resumed.BytesDownloaded);
        Assert.Equal(payload, File.ReadAllBytes(resumed.FilePath));

        await serverTask;
    }

    [Fact]
    public async Task DownloadAsync_IfRangeMismatchRestartsAnd416FinalizesOrRetries()
    {
        var updatedPayload = Encoding.UTF8.GetBytes("NEW_VERSION_CONTENT_123456");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var sawIfRange = false;
        var serverTask = Task.Run(async () =>
        {
            // Request 1: stale ETag -> server sends 200 OK full updated body
            using (var c1 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s1 = c1.GetStream())
            using (var r1 = new StreamReader(s1, Encoding.ASCII, leaveOpen: true))
            {
                while (await r1.ReadLineAsync(cts.Token) is { Length: > 0 } line)
                    if (line.StartsWith("If-Range: \"old-etag\"", StringComparison.OrdinalIgnoreCase))
                        sawIfRange = true;
                var h = $"HTTP/1.1 200 OK\r\nETag: \"new-etag\"\r\nContent-Length: {updatedPayload.Length}\r\nConnection: close\r\n\r\n";
                await s1.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
                await s1.WriteAsync(updatedPayload, cts.Token);
            }

            // Request 2: partial already matches full remote length -> 416 with Content-Range: bytes */len
            using (var c2 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s2 = c2.GetStream())
            using (var r2 = new StreamReader(s2, Encoding.ASCII, leaveOpen: true))
            {
                while (await r2.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                var h = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{updatedPayload.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await s2.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
            }
        }, cts.Token);

        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{port}/mod.zip";

        var dest1 = Path.Combine(_root.FullName, "etag-mismatch");
        Directory.CreateDirectory(dest1);
        var partial1 = Path.Combine(dest1, ".wv-legacy-2001-mod.zip.partial");
        File.WriteAllBytes(partial1, "OLD_PART"u8.ToArray());
        File.WriteAllText(partial1 + ".meta", "\"old-etag\"");

        var r1Result = await LegacyDownloader.DownloadAsync(
            http, 2001, url, dest1, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.True(sawIfRange);
        Assert.Equal(0, r1Result.BytesReused);
        Assert.Equal(updatedPayload, File.ReadAllBytes(r1Result.FilePath));
        Assert.False(File.Exists(partial1 + ".meta"));

        var dest2 = Path.Combine(_root.FullName, "already-complete-416");
        Directory.CreateDirectory(dest2);
        var partial2 = Path.Combine(dest2, ".wv-legacy-2002-mod.zip.partial");
        File.WriteAllBytes(partial2, updatedPayload);

        var r2Result = await LegacyDownloader.DownloadAsync(
            http, 2002, url, dest2, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(updatedPayload.Length, r2Result.BytesReused);
        Assert.Equal(0, r2Result.BytesDownloaded);
        Assert.Equal(updatedPayload, File.ReadAllBytes(r2Result.FilePath));

        await serverTask;
    }

    [Fact]
    public async Task DownloadAsync_206WithoutContentRangeRestartsCleanly()
    {
        var fullPayload = Encoding.UTF8.GetBytes("FULL_BODY_WITHOUT_RANGE_HEADER");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            // Attempt 1: bogus 206 with missing Content-Range -> downloader must discard & retry from 0.
            using (var c1 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s1 = c1.GetStream())
            using (var r1 = new StreamReader(s1, Encoding.ASCII, leaveOpen: true))
            {
                while (await r1.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                await s1.WriteAsync("HTTP/1.1 206 Partial Content\r\nContent-Length: 4\r\nConnection: close\r\n\r\nBAD!"u8.ToArray(), cts.Token);
            }

            // Attempt 2: clean 200 OK full body.
            using (var c2 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s2 = c2.GetStream())
            using (var r2 = new StreamReader(s2, Encoding.ASCII, leaveOpen: true))
            {
                while (await r2.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                var h = $"HTTP/1.1 200 OK\r\nContent-Length: {fullPayload.Length}\r\nConnection: close\r\n\r\n";
                await s2.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
                await s2.WriteAsync(fullPayload, cts.Token);
            }
        }, cts.Token);

        using var http = new HttpClient();
        var dest = Path.Combine(_root.FullName, "missing-content-range");
        Directory.CreateDirectory(dest);
        var partial = Path.Combine(dest, ".wv-legacy-2003-mod.zip.partial");
        File.WriteAllBytes(partial, "STALE"u8.ToArray());

        var result = await LegacyDownloader.DownloadAsync(
            http, 2003, $"http://127.0.0.1:{port}/mod.zip", dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);

        Assert.Equal(0, result.BytesReused);
        Assert.Equal(fullPayload, File.ReadAllBytes(result.FilePath));
        await serverTask;
    }

    [Fact]
    public async Task DownloadAsync_RejectsHttpWhenNotAllowed()
    {
        using var http = new HttpClient();
        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 1003, "http://example.invalid/file.zip",
                Path.Combine(_root.FullName, "blocked"), "file.zip",
                maxBytes: 1024, resume: false, allowHttpForTesting: false));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
    }

    [Fact]
    public async Task DownloadAsync_RejectsHttpsToHttpDowngradeRedirectAndFollowsHttpsRedirect()
    {
        var payload = "REDIRECT_OK"u8.ToArray();
        using var handler = new StubRedirectHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://example.invalid/downgrade.zip")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://example.invalid/plain.zip");
                return r;
            }
            if (req.RequestUri.AbsoluteUri == "https://example.invalid/start.zip")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://example.invalid/final.zip");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        });
        using var http = new HttpClient(handler);

        var downgradeEx = await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 3001, "https://example.invalid/downgrade.zip",
                Path.Combine(_root.FullName, "redir-bad"), "file.zip",
                maxBytes: 1024, resume: false, allowHttpForTesting: false));
        Assert.Equal(WorkshopErrorKind.NetworkError, downgradeEx.Kind);

        var ok = await LegacyDownloader.DownloadAsync(
            http, 3002, "https://example.invalid/start.zip",
            Path.Combine(_root.FullName, "redir-ok"), "file.zip",
            maxBytes: 1024, resume: false, allowHttpForTesting: false);
        Assert.Equal(payload, File.ReadAllBytes(ok.FilePath));
    }

    private sealed class StubRedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
