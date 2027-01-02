using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using WorkshopVault.Core;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class LegacyDownloaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-legacy-");

    public void Dispose() => _root.Delete(recursive: true);

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void SeedMetadata(string partial, ulong publishedFileId, string url, string validator)
    {
        var bytes = File.ReadAllBytes(partial);
        var hash = Digest(new Uri(url).GetLeftPart(UriPartial.Query));
        File.WriteAllText(partial + ".meta", JsonSerializer.Serialize(new
        {
            version = 3, publishedFileId, originalUrlSha256 = hash, effectiveUrlSha256 = hash, validator,
            expectedTotalLength = (long?)null, partialLength = bytes.Length,
            partialSha256 = Convert.ToHexString(SHA256.HashData(bytes))
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadAsync_Latin1ETagRestartsWithoutSerializingIfRange(bool oldCheckpoint)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var url = $"http://{listener.LocalEndpoint}/mod.zip";
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var partial = Path.Combine(_root.FullName, ".wv-legacy-945-mod.zip.partial");

        async Task Respond(string body)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            Assert.NotNull(await reader.ReadLineAsync(ct));
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            {
                Assert.False(line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                Assert.False(line.StartsWith("If-Range:", StringComparison.OrdinalIgnoreCase));
            }
            var response = "HTTP/1.1 200 OK\r\nETag: \"\u00e9\"\r\nContent-Length: 7\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.Latin1.GetBytes(response + body), ct);
        }

        var first = Respond("OLD");
        await Assert.ThrowsAsync<WorkshopException>(() => LegacyDownloader.DownloadAsync(
            http, 945, url, _root.FullName, "mod.zip", 1024, resume: true, allowHttpForTesting: true, ct: ct));
        await first;
        Assert.Equal("OLD", File.ReadAllText(partial));
        Assert.False(File.Exists(partial + ".meta"));
        if (oldCheckpoint) SeedMetadata(partial, 945, url, "\"\u00e9\"");

        var second = Respond("NEWBODY");
        var result = await LegacyDownloader.DownloadAsync(http, 945, url, _root.FullName, "mod.zip", 1024,
            resume: true, allowHttpForTesting: true, ct: ct);
        await second;
        Assert.Equal(0, result.BytesReused);
        Assert.Equal("NEWBODY", File.ReadAllText(result.FilePath));
        Assert.False(File.Exists(partial + ".meta"));
    }

    [Fact]
    public async Task DownloadAsync_SupportsFullDownloadAndRangeResume()
    {
        var payload = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var sawIfRange = false;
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
                    else if (line.Equals("If-Range: \"v1\"", StringComparison.OrdinalIgnoreCase))
                    {
                        sawIfRange = true;
                    }
                }

                var slice = payload.AsSpan((int)start).ToArray();
                var header = start > 0
                    ? $"HTTP/1.1 206 Partial Content\r\nETag: \"v1\"\r\nContent-Range: bytes {start}-{payload.Length - 1}/{payload.Length}\r\nContent-Length: {slice.Length}\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 200 OK\r\nETag: \"v1\"\r\nContent-Length: {slice.Length}\r\nConnection: close\r\n\r\n";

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
        SeedMetadata(partialPath, 1002, url, "\"v1\"");

        var resumed = await LegacyDownloader.DownloadAsync(
            http, 1002, url, dest2, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.True(sawIfRange);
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

            // Request 2: partial already matches full remote length and validator -> 416 with matching ETag
            using (var c2 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s2 = c2.GetStream())
            using (var r2 = new StreamReader(s2, Encoding.ASCII, leaveOpen: true))
            {
                while (await r2.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                var h = $"HTTP/1.1 416 Range Not Satisfiable\r\nETag: \"new-etag\"\r\nContent-Range: bytes */{updatedPayload.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await s2.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
            }
        }, cts.Token);

        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{port}/mod.zip";

        var dest1 = Path.Combine(_root.FullName, "etag-mismatch");
        Directory.CreateDirectory(dest1);
        var partial1 = Path.Combine(dest1, ".wv-legacy-2001-mod.zip.partial");
        File.WriteAllBytes(partial1, "OLD_PART"u8.ToArray());
        SeedMetadata(partial1, 2001, url, "\"old-etag\"");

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
        SeedMetadata(partial2, 2002, url, "\"new-etag\"");

        var r2Result = await LegacyDownloader.DownloadAsync(
            http, 2002, url, dest2, "mod.zip", maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(updatedPayload.Length, r2Result.BytesReused);
        Assert.Equal(0, r2Result.BytesDownloaded);
        Assert.Equal(updatedPayload, File.ReadAllBytes(r2Result.FilePath));

        await serverTask;
    }

    [Theory]
    [InlineData(416, "bytes */3\r\nContent-Range: bytes */9")]
    [InlineData(416, "bytes * / 3")]
    [InlineData(416, "bytes  */3")]
    [InlineData(416, "bytes */+3")]
    [InlineData(416, "bytes */9223372036854775808")]
    [InlineData(206, "bytes 3-5/6\r\nContent-Range: bytes 3-5/6")]
    [InlineData(206, "bytes 3 - 5/6")]
    [InlineData(206, "bytes 3-5 / 6")]
    [InlineData(206, "bytes\t3-5/6")]
    [InlineData(206, "bytes 3-5/*")]
    public async Task Resume_RejectsMalformedOrDuplicateRawRangeWithoutRetry(int status, string range)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var url = $"http://{listener.LocalEndpoint}/mod.zip";
        File.WriteAllText(Partial, "OLD");
        SeedMetadata(Partial, 945, url, "\"a\"");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var download = LegacyDownloader.DownloadAsync(http, 945, url, _root.FullName, "mod.zip", 1024,
            resume: true, allowHttpForTesting: true, ct: ct);
        using (var client = await listener.AcceptTcpClientAsync(ct))
        {
            listener.Stop(); // A second request would fail at the transport layer.
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var ranged = false;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
                ranged |= line.Equals("Range: bytes=3-", StringComparison.OrdinalIgnoreCase);
            Assert.True(ranged);
            var body = status == 206 ? "NEW" : "";
            var response = $"HTTP/1.1 {status} Test\r\nETag: \"a\"\r\nContent-Range: {range}\r\n" +
                           $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
        }

        var error = await Assert.ThrowsAsync<WorkshopException>(() => download);
        Assert.Equal(WorkshopErrorKind.NetworkError, error.Kind);
        Assert.False(File.Exists(Destination));
        Assert.Equal("OLD", File.ReadAllText(Partial));
        Assert.True(File.Exists(Partial + ".meta"));
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, "ByTeS 03-05/06", "NEW")]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, "BYTES */03", "")]
    public async Task Resume_AcceptsAsciiCaseVariantsAndLeadingZeroes(HttpStatusCode code, string range, string body)
    {
        SeedPartial();
        var result = await Download(_ =>
        {
            var response = Response(code, body);
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", range));
            return response;
        });
        Assert.Equal(3, result.BytesReused);
        Assert.Equal("OLD" + body, File.ReadAllText(result.FilePath));
    }

    [Fact]
    public async Task Resume_Missing416RangeRetriesOnceWithoutRange()
    {
        SeedPartial();
        var calls = 0;
        var result = await Download(request =>
        {
            if (++calls == 1)
            {
                Assert.NotNull(request.Headers.Range);
                return Response(HttpStatusCode.RequestedRangeNotSatisfiable);
            }
            Assert.Null(request.Headers.Range);
            return Response(HttpStatusCode.OK, "NEW");
        });
        Assert.Equal(2, calls);
        Assert.Equal("NEW", File.ReadAllText(result.FilePath));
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
                await s1.WriteAsync("HTTP/1.1 206 Partial Content\r\nETag: \"v1\"\r\nContent-Length: 4\r\nConnection: close\r\n\r\nBAD!"u8.ToArray(), cts.Token);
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
        var url = $"http://127.0.0.1:{port}/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-2003-mod.zip.partial");
        File.WriteAllBytes(partial, "STALE"u8.ToArray());
        SeedMetadata(partial, 2003, url, "\"v1\"");

        var result = await LegacyDownloader.DownloadAsync(
            http, 2003, url, dest, "mod.zip",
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

    [Fact]
    public async Task DownloadAsync_PartialWithoutValidatorRestartsFromZeroEvenWithSameLengthChangedContent()
    {
        var stalePartial = Encoding.UTF8.GetBytes("OLD_SAME_LENGTH_CONTENT_123");
        var freshRemote = Encoding.UTF8.GetBytes("NEW_SAME_LENGTH_CONTENT_999");
        Assert.Equal(stalePartial.Length, freshRemote.Length);

        var sawRangeHeader = false;
        var requests = 0;
        using var handler = new StubRedirectHandler(req =>
        {
            requests++;
            if (req.Headers.Range != null) sawRangeHeader = true;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(freshRemote)
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"fresh-v2\"");
            return resp;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "no-validator-same-length");
        Directory.CreateDirectory(dest);
        var partial = Path.Combine(dest, ".wv-legacy-4001-mod.zip.partial");
        File.WriteAllBytes(partial, stalePartial);

        var result = await LegacyDownloader.DownloadAsync(
            http, 4001, "https://example.invalid/mod.zip", dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(1, requests);
        Assert.False(sawRangeHeader);
        Assert.Equal(0, result.BytesReused);
        Assert.Equal(freshRemote.Length, result.BytesDownloaded);
        Assert.Equal(freshRemote, File.ReadAllBytes(result.FilePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"fresh-v2\"")]
    public async Task DownloadAsync_416WithMissingOrMismatchedValidatorRestartsFromZero(string? responseEtag)
    {
        var stalePartial = Encoding.UTF8.GetBytes("OLD_SAME_LENGTH_CONTENT_123");
        var freshRemote = Encoding.UTF8.GetBytes("NEW_SAME_LENGTH_CONTENT_999");
        Assert.Equal(stalePartial.Length, freshRemote.Length);

        var requests = 0;
        var secondHadRange = false;
        using var handler = new StubRedirectHandler(req =>
        {
            requests++;
            if (requests == 1)
            {
                var r416 = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Content = new ByteArrayContent([])
                };
                r416.Content.Headers.ContentRange = new ContentRangeHeaderValue(stalePartial.Length);
                if (responseEtag != null)
                    r416.Headers.ETag = EntityTagHeaderValue.Parse(responseEtag);
                return r416;
            }

            secondHadRange = req.Headers.Range != null;
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(freshRemote)
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"fresh-v2\"");
            return ok;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "416-unverified-" + (responseEtag == null ? "none" : "mismatch"));
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-4002-mod.zip.partial");
        File.WriteAllBytes(partial, stalePartial);
        SeedMetadata(partial, 4002, url, "\"old-v1\"");

        var result = await LegacyDownloader.DownloadAsync(
            http, 4002, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(2, requests);
        Assert.False(secondHadRange);
        Assert.Equal(0, result.BytesReused);
        Assert.Equal(freshRemote.Length, result.BytesDownloaded);
        Assert.Equal(freshRemote, File.ReadAllBytes(result.FilePath));
    }

    [Fact]
    public async Task DownloadAsync_FailedFullReplacementExceedingLimit_DoesNotCorruptNextResume()
    {
        // R3-H02 regression: existing partial "OLD" + ETag "a" -> 200 OK "NEWBODY" + ETag "b" exceeding maxBytes
        // must NEVER leave "OLD" paired with ETag "b" to produce "OLDBODY" on retry.
        var newBody = Encoding.UTF8.GetBytes("NEWBODY");
        using var handler = new StubRedirectHandler(req =>
        {
            if (req.Headers.Range != null &&
                req.Headers.IfRange?.EntityTag is { IsWeak: false, Tag: "\"b\"" })
            {
                var from = (int)(req.Headers.Range.Ranges.First().From ?? 0);
                var slice = newBody[from..];
                var r206 = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                r206.Headers.ETag = new EntityTagHeaderValue("\"b\"");
                r206.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, newBody.Length - 1, newBody.Length);
                return r206;
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(newBody)
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"b\"");
            return ok;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-h02-limit");
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-6001-mod.zip.partial");
        File.WriteAllBytes(partial, "OLD"u8.ToArray());
        SeedMetadata(partial, 6001, url, "\"a\"");

        var limitEx = await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 6001, url, dest, "mod.zip",
                maxBytes: 5, resume: true, allowHttpForTesting: false));
        Assert.Equal(WorkshopErrorKind.InvalidManifest, limitEx.Kind);

        var retry = await LegacyDownloader.DownloadAsync(
            http, 6001, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(0, retry.BytesReused);
        Assert.Equal(newBody.Length, retry.BytesDownloaded);
        Assert.Equal("NEWBODY", File.ReadAllText(retry.FilePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"b\"")]
    [InlineData("W/\"a\"")]
    [InlineData("\"b\"")]
    public async Task DownloadAsync_206WithMissingWeakOrMismatchedValidator_RestartsCleanly(string? responseEtag)
    {
        // R3-H03 regression: 206 with missing, weak, or mismatched validator must restart cleanly from byte 0.
        var freshBody = Encoding.UTF8.GetBytes("NEWBODY");
        var requests = 0;
        var secondHadRange = false;

        using var handler = new StubRedirectHandler(req =>
        {
            requests++;
            if (requests == 1)
            {
                var r206 = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("BODY"u8.ToArray())
                };
                r206.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, 6, 7);
                if (responseEtag != null)
                    r206.Headers.ETag = EntityTagHeaderValue.Parse(responseEtag);
                return r206;
            }

            secondHadRange = req.Headers.Range != null;
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(freshBody)
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"fresh\"");
            return ok;
        });
        using var http = new HttpClient(handler);

        var tag = responseEtag == null ? "none" : responseEtag.Replace("\"", "").Replace("/", "_");
        var dest = Path.Combine(_root.FullName, "r3-h03-val-" + tag);
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-6002-mod.zip.partial");
        File.WriteAllBytes(partial, "OLD"u8.ToArray());
        SeedMetadata(partial, 6002, url, "\"a\"");

        var result = await LegacyDownloader.DownloadAsync(
            http, 6002, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(2, requests);
        Assert.False(secondHadRange);
        Assert.Equal(0, result.BytesReused);
        Assert.Equal("NEWBODY", File.ReadAllText(result.FilePath));
    }

    [Fact]
    public async Task DownloadAsync_206SubRangeContinuesUntilCompleteAndNeverPublishesTruncated()
    {
        // R3-H03 regression: legitimate server sub-range (bytes 3-4/7) must continue fetching bytes 5-6/7
        // rather than publishing truncated "OLD45" as complete.
        var requests = 0;
        var seenRanges = new List<long?>();

        using var handler = new StubRedirectHandler(req =>
        {
            requests++;
            seenRanges.Add(req.Headers.Range?.Ranges.FirstOrDefault()?.From);
            if (requests == 1)
            {
                var r1 = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent("45"u8.ToArray())
                };
                r1.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                r1.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, 4, 7);
                return r1;
            }

            var r2 = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent("67"u8.ToArray())
            };
            r2.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            r2.Content.Headers.ContentRange = new ContentRangeHeaderValue(5, 6, 7);
            return r2;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-h03-subrange");
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-6003-mod.zip.partial");
        File.WriteAllBytes(partial, "OLD"u8.ToArray());
        SeedMetadata(partial, 6003, url, "\"v1\"");

        var result = await LegacyDownloader.DownloadAsync(
            http, 6003, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(2, requests);
        Assert.Equal(new long?[] { 3, 5 }, seenRanges);
        Assert.Equal(3, result.BytesReused);
        Assert.Equal(4, result.BytesDownloaded);
        Assert.Equal("OLD4567", File.ReadAllText(result.FilePath));
    }

    [Fact]
    public async Task DownloadAsync_206WithTruncatedBody_FailsWithoutPublishing()
    {
        // R3-H03 regression: 206 promising bytes 3-6/7 but delivering only 2 bytes must fail and not publish.
        using var handler = new StubRedirectHandler(_ =>
        {
            var r206 = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new MemoryStream("45"u8.ToArray()))
            };
            r206.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            r206.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, 6, 7);
            return r206;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-h03-truncated-body");
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-6004-mod.zip.partial");
        File.WriteAllBytes(partial, "OLD"u8.ToArray());
        SeedMetadata(partial, 6004, url, "\"v1\"");

        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 6004, url, dest, "mod.zip",
                maxBytes: 1024, resume: true, allowHttpForTesting: false));

        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(File.Exists(Path.Combine(dest, "mod.zip")));
    }

    [Fact]
    public async Task DownloadAsync_Unsolicited206OnFullDownload_RejectsWithoutPublishing()
    {
        // R3-H03 regression: unsolicited 206 when no Range request was sent must be rejected without publishing.
        using var handler = new StubRedirectHandler(_ =>
        {
            var r206 = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent("PART"u8.ToArray())
            };
            r206.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            r206.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 7);
            return r206;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-h03-unsolicited-206");
        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 6005, "https://example.invalid/mod.zip", dest, "mod.zip",
                maxBytes: 1024, resume: true, allowHttpForTesting: false));

        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(File.Exists(Path.Combine(dest, "mod.zip")));
    }

    [Fact]
    public async Task DownloadAsync_MetadataFromDifferentUrlOrLegacyFormat_IsNotReused()
    {
        // R3-M04 regression: .meta bound to URL A or in legacy plain-text format must NOT be reused for URL B.
        var sawRange = false;
        using var handler = new StubRedirectHandler(req =>
        {
            if (req.Headers.Range != null) sawRange = true;
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("URL_B_CONTENT"u8.ToArray())
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"same-tag\"");
            return ok;
        });
        using var http = new HttpClient(handler);

        // Case 1: Structured .meta from URL A at same destination path
        var dest1 = Path.Combine(_root.FullName, "r3-m04-url-mismatch");
        Directory.CreateDirectory(dest1);
        var partial1 = Path.Combine(dest1, ".wv-legacy-7001-mod.zip.partial");
        File.WriteAllBytes(partial1, "URL_A_"u8.ToArray());
        SeedMetadata(partial1, 7001, "https://example.invalid/ugc/111/mod.zip", "\"same-tag\"");

        var res1 = await LegacyDownloader.DownloadAsync(
            http, 7001, "https://example.invalid/ugc/222/mod.zip", dest1, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);
        Assert.False(sawRange);
        Assert.Equal(0, res1.BytesReused);
        Assert.Equal("URL_B_CONTENT", File.ReadAllText(res1.FilePath));

        // Case 2: Legacy plain-text .meta without resource identity
        var dest2 = Path.Combine(_root.FullName, "r3-m04-legacy-meta");
        Directory.CreateDirectory(dest2);
        var partial2 = Path.Combine(dest2, ".wv-legacy-7002-mod.zip.partial");
        File.WriteAllBytes(partial2, "LEGACY_"u8.ToArray());
        File.WriteAllText(partial2 + ".meta", "\"same-tag\"");

        var res2 = await LegacyDownloader.DownloadAsync(
            http, 7002, "https://example.invalid/ugc/222/mod.zip", dest2, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);
        Assert.False(sawRange);
        Assert.Equal(0, res2.BytesReused);
        Assert.Equal("URL_B_CONTENT", File.ReadAllText(res2.FilePath));
    }

    [Theory]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT", true)]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT", true)]
    [InlineData("Sun Nov  6 08:49:37 1994", true)]
    [InlineData("2026-01-01", false)]
    [InlineData("2026-01-01T00:00:00Z", false)]
    [InlineData("01/01/2026", false)]
    [InlineData("", false)]
    public void TryParseStrictHttpDate_AcceptsRfc9110AndRejectsLooseDates(string input, bool expectedValid)
    {
        Assert.Equal(expectedValid, LegacyDownloader.TryParseStrictHttpDate(input, out _));
    }

    [Fact]
    public async Task DownloadAsync_LooseDateInMetadata_RestartsWithoutIfRange()
    {
        // R3-M04 regression: non-HTTP date "2026-01-01" in metadata must be rejected and never generate If-Range.
        var sawIfRange = false;
        var sawRange = false;
        using var handler = new StubRedirectHandler(req =>
        {
            if (req.Headers.IfRange != null) sawIfRange = true;
            if (req.Headers.Range != null) sawRange = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("CLEAN_BODY"u8.ToArray())
            };
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-m04-loose-date");
        Directory.CreateDirectory(dest);
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-7003-mod.zip.partial");
        File.WriteAllBytes(partial, "OLD"u8.ToArray());
        SeedMetadata(partial, 7003, url, "2026-01-01");

        var result = await LegacyDownloader.DownloadAsync(
            http, 7003, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.False(sawIfRange);
        Assert.False(sawRange);
        Assert.Equal(0, result.BytesReused);
        Assert.Equal("CLEAN_BODY", File.ReadAllText(result.FilePath));
    }

    [Theory]
    [InlineData(false, 0)] // Missing Date header -> unqualified Last-Modified
    [InlineData(true, 0)]  // Date == Last-Modified (< 1s) -> unqualified Last-Modified
    public async Task DownloadAsync_UnqualifiedLastModified_IsNotPersistedAsResumableValidator(bool includeDate, int deltaSeconds)
    {
        // R3-M04 regression: RFC 9110 §8.8.2.2 requires Date - Last-Modified >= 1s to persist Last-Modified as strong.
        var lastMod = new DateTimeOffset(2025, 10, 21, 7, 28, 0, TimeSpan.Zero);
        using var handler = new StubRedirectHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TruncatedAfterChunkStream("ABC"u8.ToArray()))
            };
            resp.Content.Headers.ContentLength = 10;
            resp.Content.Headers.LastModified = lastMod;
            if (includeDate)
                resp.Headers.Date = lastMod.AddSeconds(deltaSeconds);
            return resp;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, $"r3-m04-unqual-{includeDate}-{deltaSeconds}");
        var partial = Path.Combine(dest, ".wv-legacy-7004-mod.zip.partial");

        await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 7004, "https://example.invalid/mod.zip", dest, "mod.zip",
                maxBytes: 1024, resume: true, allowHttpForTesting: false));

        Assert.True(File.Exists(partial));
        Assert.False(File.Exists(partial + ".meta"));
    }

    [Fact]
    public async Task DownloadAsync_StrongLastModifiedWithQualifiedDate_PersistsAndResumesCleanly()
    {
        // R3-M04 regression: RFC 1123 Last-Modified with Date >= Last-Modified + 1s persists and resumes cleanly.
        var lastMod = new DateTimeOffset(2025, 10, 21, 7, 28, 0, TimeSpan.Zero);
        var respDate = lastMod.AddSeconds(5);
        var fullPayload = Encoding.UTF8.GetBytes("0123456789");
        var calls = 0;
        DateTimeOffset? sawIfRangeDate = null;

        using var handler = new StubRedirectHandler(req =>
        {
            calls++;
            if (calls == 1)
            {
                var first = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new TruncatedAfterChunkStream(fullPayload[..4]))
                };
                first.Content.Headers.ContentLength = fullPayload.Length;
                first.Content.Headers.LastModified = lastMod;
                first.Headers.Date = respDate;
                return first;
            }

            sawIfRangeDate = req.Headers.IfRange?.Date;
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(fullPayload[4..])
            };
            resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, 9, 10);
            resumed.Content.Headers.LastModified = lastMod;
            resumed.Headers.Date = respDate;
            return resumed;
        });
        using var http = new HttpClient(handler);

        var dest = Path.Combine(_root.FullName, "r3-m04-strong-lm");
        var url = "https://example.invalid/mod.zip";
        var partial = Path.Combine(dest, ".wv-legacy-7005-mod.zip.partial");

        // Attempt 1 fails mid-stream after establishing partial + strong Last-Modified metadata.
        await Assert.ThrowsAsync<WorkshopException>(() =>
            LegacyDownloader.DownloadAsync(
                http, 7005, url, dest, "mod.zip",
                maxBytes: 1024, resume: true, allowHttpForTesting: false));

        Assert.True(File.Exists(partial));
        Assert.True(File.Exists(partial + ".meta"));

        // Attempt 2 resumes with exact RFC 1123 If-Range date and completes.
        var completed = await LegacyDownloader.DownloadAsync(
            http, 7005, url, dest, "mod.zip",
            maxBytes: 1024, resume: true, allowHttpForTesting: false);

        Assert.Equal(lastMod, sawIfRangeDate?.ToUniversalTime());
        Assert.Equal(4, completed.BytesReused);
        Assert.Equal(6, completed.BytesDownloaded);
        Assert.Equal("0123456789", File.ReadAllText(completed.FilePath));
        Assert.False(File.Exists(partial + ".meta"));
    }

    [Theory]
    [InlineData(".lock", true)]
    [InlineData(".lock", false)]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData(".meta", true)]
    [InlineData(".meta", false)]
    public async Task DownloadAsync_RejectsReparsePointEntriesWithoutDeletingTarget(string suffix, bool resume)
    {
        var requests = 0;
        using var handler = new StubRedirectHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("DATA"u8.ToArray()) };
        });
        using var http = new HttpClient(handler);

        var caseDir = Path.Combine(_root.FullName, $"reparse-{suffix.TrimStart('.')}-{resume}");
        var dest = Path.Combine(caseDir, "dest");
        Directory.CreateDirectory(dest);

        var targetDir = Path.Combine(caseDir, "victim-dir");
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, "victim.txt");
        File.WriteAllText(targetFile, "DO_NOT_DELETE");

        var partialBase = Path.Combine(dest, ".wv-legacy-5001-mod.zip.partial");
        var reparsePath = partialBase + suffix;
        if (suffix == ".meta")
            File.WriteAllText(partialBase, "PARTIAL");

        var isDirJunction = CreateReparsePoint(reparsePath, targetFile, targetDir);
        try
        {
            var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
                LegacyDownloader.DownloadAsync(
                    http, 5001, "https://example.invalid/mod.zip", dest, "mod.zip",
                    maxBytes: 1024, resume: resume, allowHttpForTesting: false));

            Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
            Assert.Equal(0, requests);
            Assert.True(File.Exists(targetFile));
            Assert.Equal("DO_NOT_DELETE", File.ReadAllText(targetFile));
            Assert.True((File.GetAttributes(reparsePath) & FileAttributes.ReparsePoint) != 0);
        }
        finally
        {
            DeleteReparsePoint(reparsePath, isDirJunction);
        }
    }

    [Fact]
    public async Task DownloadAsync_RejectsDestinationFileReparsePointWithoutTouchingTarget()
    {
        // R3-H01 regression: symlink/reparse point at the destination file path must be rejected before download.
        var requests = 0;
        using var handler = new StubRedirectHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("OVERWRITE"u8.ToArray()) };
        });
        using var http = new HttpClient(handler);

        var caseDir = Path.Combine(_root.FullName, "reparse-dest-file");
        var dest = Path.Combine(caseDir, "dest");
        Directory.CreateDirectory(dest);

        var victimDir = Path.Combine(caseDir, "victim-dir");
        Directory.CreateDirectory(victimDir);
        var victimFile = Path.Combine(victimDir, "victim.txt");
        File.WriteAllText(victimFile, "KEEP_ME");

        var destFile = Path.Combine(dest, "mod.zip");
        var isDirJunction = CreateReparsePoint(destFile, victimFile, victimDir);
        try
        {
            var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
                LegacyDownloader.DownloadAsync(
                    http, 5002, "https://example.invalid/mod.zip", dest, "mod.zip",
                    maxBytes: 1024, resume: true, allowHttpForTesting: false));

            Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
            Assert.Equal(0, requests);
            Assert.Equal("KEEP_ME", File.ReadAllText(victimFile));
        }
        finally
        {
            DeleteReparsePoint(destFile, isDirJunction);
        }
    }

    [Theory]
    [InlineData(false)] // Destination directory itself is a reparse point
    [InlineData(true)]  // Ancestor directory of destination is a reparse point
    public async Task DownloadAsync_RejectsParentDirectoryReparsePointWithoutTouchingTarget(bool nestedChild)
    {
        // R3-H01 regression: destination directory or ancestor reparse point must be rejected without
        // creating child directories or files inside the target directory.
        var requests = 0;
        using var handler = new StubRedirectHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("DATA"u8.ToArray()) };
        });
        using var http = new HttpClient(handler);

        var caseDir = Path.Combine(_root.FullName, nestedChild ? "reparse-ancestor-dir" : "reparse-dest-dir");
        Directory.CreateDirectory(caseDir);

        var victimDir = Path.Combine(caseDir, "victim-dir");
        Directory.CreateDirectory(victimDir);
        var victimFile = Path.Combine(victimDir, "keep.txt");
        File.WriteAllText(victimFile, "UNTOUCHED");

        var dirLink = Path.Combine(caseDir, "dest-link");
        var isDirJunction = CreateDirectoryReparsePoint(dirLink, victimDir);
        var targetDest = nestedChild ? Path.Combine(dirLink, "nested", "sub") : dirLink;
        try
        {
            var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
                LegacyDownloader.DownloadAsync(
                    http, 5003, "https://example.invalid/mod.zip", targetDest, "mod.zip",
                    maxBytes: 1024, resume: true, allowHttpForTesting: false));

            Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
            Assert.Equal(0, requests);
            Assert.False(Directory.Exists(Path.Combine(victimDir, "nested")));
            Assert.Equal(["keep.txt"], Directory.GetFiles(victimDir).Select(static p => Path.GetFileName(p)!).ToArray());
            Assert.Equal("UNTOUCHED", File.ReadAllText(victimFile));
        }
        finally
        {
            DeleteReparsePoint(dirLink, isDirJunction);
        }
    }

    [Fact]
    public async Task DownloadAsync_ConcurrentContention_SerializesOnOnePersistentLock()
    {
        // R3-M01 regression: native exclusive lock contention must serialize all writers (max 1 active)
        // and keep the empty lock inode stable between attempts.
        var active = 0;
        var maxActive = 0;
        var payload = Encoding.UTF8.GetBytes("EXCLUSIVE_PAYLOAD_DATA");

        using var handler = new AsyncStubHandler(async (_, ct) =>
        {
            var now = Interlocked.Increment(ref active);
            int prev;
            do
            {
                prev = Volatile.Read(ref maxActive);
                if (now <= prev) break;
            }
            while (Interlocked.CompareExchange(ref maxActive, now, prev) != prev);

            try
            {
                await Task.Delay(35, ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });
        using var http = new HttpClient(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var dest = Path.Combine(_root.FullName, "r3-m01-contention");
        var tasks = Enumerable.Range(0, 6)
            .Select(_ => LegacyDownloader.DownloadAsync(
                http, 8001, "https://example.invalid/mod.zip", dest, "mod.zip",
                maxBytes: 1024, resume: true, allowHttpForTesting: false, ct: cts.Token))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, maxActive);
        foreach (var r in results)
        {
            Assert.Equal(payload.Length, r.BytesDownloaded);
        }

        Assert.Equal(2, Directory.GetFiles(dest).Length);
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(dest, "mod.zip")));
        var lockPath = Path.Combine(dest, ".wv-legacy-8001-mod.zip.partial.lock");
        using var lease = File.Open(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(0, lease.Length);
    }

    private const string Resource = "https://example.invalid/download?signature=ORIGINAL_SECRET";
    private string Partial => Path.Combine(_root.FullName, ".wv-legacy-945-mod.zip.partial");
    private string Destination => Path.Combine(_root.FullName, "mod.zip");

    private void SeedPartial()
    {
        File.WriteAllText(Partial, "OLD");
        SeedMetadata(Partial, 945, Resource, "\"a\"");
    }

    private async Task<(string FilePath, long BytesDownloaded, long BytesReused, long ElapsedMs)> Download(
        Func<HttpRequestMessage, HttpResponseMessage> respond, bool resume = true, ulong limit = 1024)
    {
        using var http = new HttpClient(new StubRedirectHandler(respond));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await LegacyDownloader.DownloadAsync(http, 945, Resource, _root.FullName, "mod.zip",
            limit, resume, ct: timeout.Token);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body = "", string? range = null,
        string? tag = "\"a\"", long? declared = null)
    {
        var result = new HttpResponseMessage(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        if (tag != null) result.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        if (range != null) result.Content.Headers.ContentRange = ContentRangeHeaderValue.Parse(range);
        if (declared != null) result.Content.Headers.ContentLength = declared;
        return result;
    }

    [Theory]
    [InlineData(null, 1024)]
    [InlineData("\"b\"", 1024)]
    [InlineData("\"b\"", 5)]
    public async Task Replacement_BlockedMetadataDeletionLeavesOriginalBytesAndValidator(string? tag, int limit)
    {
        SeedPartial();
        var before = File.ReadAllText(Partial + ".meta");
        FileStream? reader = null;
        try
        {
            var error = await Assert.ThrowsAsync<WorkshopException>(() => Download(req =>
            {
                Assert.Equal(3, req.Headers.Range!.Ranges.Single().From);
                reader = File.Open(Partial + ".meta", FileMode.Open, FileAccess.Read, FileShare.Read);
                return Response(HttpStatusCode.OK, "NEW", tag: tag, declared: 7);
            }, limit: (ulong)limit));
            Assert.NotNull(reader);
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
        }
        finally { reader?.Dispose(); }

        Assert.Equal("OLD", File.ReadAllText(Partial));
        Assert.Equal(before, File.ReadAllText(Partial + ".meta"));
        var result = await Download(req =>
        {
            Assert.Equal("\"a\"", req.Headers.IfRange!.EntityTag!.Tag);
            return Response(HttpStatusCode.PartialContent, "TAIL", "bytes 3-6/7");
        });
        Assert.Equal("OLDTAIL", File.ReadAllText(result.FilePath));
    }

    [Theory]
    [InlineData("45", true)]
    [InlineData("45678", false)]
    public async Task Subranges_RejectBodyLengthMismatchEvenWhenHeadersAgree(string body, bool canResume)
    {
        SeedPartial();
        var ex = await Assert.ThrowsAsync<WorkshopException>(() => Download(_ =>
            Response(HttpStatusCode.PartialContent, body, "bytes 3-6/7", declared: 4)));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(File.Exists(Destination));
        Assert.Equal(canResume, File.Exists(Partial + ".meta"));
        if (canResume)
        {
            var result = await Download(req =>
            {
                Assert.Equal(5, req.Headers.Range!.Ranges.Single().From);
                return Response(HttpStatusCode.PartialContent, "67", "bytes 5-6/7");
            });
            Assert.Equal("OLD4567", File.ReadAllText(result.FilePath));
        }
    }

    [Fact]
    public async Task Subranges_RejectShrinkingTotalAndRetainFirstTotalAcrossAttempts()
    {
        SeedPartial();
        var calls = 0;
        await Assert.ThrowsAsync<WorkshopException>(() => Download(req => ++calls switch
        {
            1 => Response(HttpStatusCode.PartialContent, "45", "bytes 3-4/9"),
            2 => Response(HttpStatusCode.PartialContent, "6", "bytes 5-5/6"),
            _ => throw new InvalidOperationException()
        }));
        Assert.Equal(2, calls);
        Assert.False(File.Exists(Destination));
        Assert.Equal("OLD45", File.ReadAllText(Partial));
        using var json = JsonDocument.Parse(File.ReadAllText(Partial + ".meta"));
        Assert.Equal(9, json.RootElement.GetProperty("expectedTotalLength").GetInt64());
        await Assert.ThrowsAsync<WorkshopException>(() => Download(_ =>
            Response(HttpStatusCode.RequestedRangeNotSatisfiable, range: "bytes */5")));
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("bytes */3", true)]
    [InlineData("items */3", false)]
    [InlineData("bytes 0-2/3", false)]
    public async Task UnsatisfiedRange_RequiresConsistentTotalUnitAndShape(string range, bool truncated)
    {
        if (truncated)
            await Assert.ThrowsAsync<WorkshopException>(() => Download(_ => Response(HttpStatusCode.OK, "OLD", declared: 9)));
        else
            SeedPartial();

        await Assert.ThrowsAsync<WorkshopException>(() => Download(req =>
        {
            Assert.Equal(3, req.Headers.Range!.Ranges.Single().From);
            return Response(HttpStatusCode.RequestedRangeNotSatisfiable, range: range);
        }));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task UnsatisfiedRange_ShortenedBeforeRequestIsNotReusable()
    {
        SeedPartial();
        File.WriteAllText(Partial, "O");
        await Assert.ThrowsAsync<WorkshopException>(() => Download(req =>
        {
            Assert.Null(req.Headers.Range);
            return Response(HttpStatusCode.RequestedRangeNotSatisfiable, range: "bytes */3");
        }));
        Assert.False(File.Exists(Destination));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "truncate", SetLastError = true)]
    private static extern int Truncate(string path, long size);

    [Fact]
    public async Task UnsatisfiedRange_ProtectsLiveHandleAndChecksLengthAfterResponse()
    {
        SeedPartial();
        var attempt = Download(req =>
        {
            Assert.Equal(3, req.Headers.Range!.Ranges.Single().From);
            if (OperatingSystem.IsWindows())
                Assert.Throws<IOException>(() => File.WriteAllText(Partial, "O"));
            else
                Assert.Equal(0, Truncate(Partial, 1)); // deliberately ignore the advisory lock
            return Response(HttpStatusCode.RequestedRangeNotSatisfiable, range: "bytes */3");
        });

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(3, (await attempt).BytesReused);
            Assert.Equal("OLD", File.ReadAllText(Destination));
        }
        else
        {
            Assert.Equal(WorkshopErrorKind.IoError, (await Assert.ThrowsAsync<WorkshopException>(() => attempt)).Kind);
            Assert.Equal(1, new FileInfo(Partial).Length);
            Assert.False(File.Exists(Destination));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Redirect_BindsBothDigestsAndSendsRangeOnlyToTheOriginalEffectiveTarget(bool changed)
    {
        const string v1 = "https://example.invalid/v1?signature=TARGET_SECRET";
        var interrupted = true;
        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            if (request.RequestUri!.AbsolutePath == "/download")
            {
                Assert.Null(request.Headers.Range);
                Assert.Null(request.Headers.IfRange);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = !interrupted && changed ? new Uri("/v2", UriKind.Relative) : new Uri(v1);
                return redirect;
            }
            if (interrupted) return Response(HttpStatusCode.OK, "OLD", declared: 7);
            if (changed)
            {
                Assert.Equal("/v2", request.RequestUri.AbsolutePath);
                Assert.Null(request.Headers.Range);
                Assert.Null(request.Headers.IfRange);
                return Response(HttpStatusCode.OK, "NEWBODY");
            }
            Assert.Equal(3, request.Headers.Range!.Ranges.Single().From);
            return Response(HttpStatusCode.PartialContent, "BODY", "bytes 3-6/7");
        }

        await Assert.ThrowsAsync<WorkshopException>(() => Download(Respond));
        var text = File.ReadAllText(Partial + ".meta");
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain("example.invalid", text);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(Digest(Resource), json.RootElement.GetProperty("originalUrlSha256").GetString());
        Assert.Equal(Digest(v1), json.RootElement.GetProperty("effectiveUrlSha256").GetString());
        interrupted = false;
        var result = await Download(Respond);
        Assert.Equal(changed ? 0 : 3, result.BytesReused);
        Assert.Equal(changed ? "NEWBODY" : "OLDBODY", File.ReadAllText(result.FilePath));
    }

    [Theory]
    [InlineData("W/\"a\"", "Tue, 21 Oct 2025 07:28:00 GMT")]
    [InlineData("malformed", "Tue, 21 Oct 2025 07:28:00 GMT")]
    [InlineData(null, "Tue, 21 Oct 2025 07:28:00 +0000")]
    [InlineData(null, "2025-10-21T07:28:00Z")]
    public async Task Validator_PresentIneligibleTagOrLooseDateNeverCreatesDateCheckpoint(string? tag, string lastModified)
    {
        await Assert.ThrowsAsync<WorkshopException>(() => Download(_ =>
        {
            var response = Response(HttpStatusCode.OK, "OLD", tag: null, declared: 7);
            response.Headers.Date = new DateTimeOffset(2025, 10, 21, 7, 28, 10, TimeSpan.Zero);
            if (tag != null) Assert.True(response.Headers.TryAddWithoutValidation("ETag", tag));
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Last-Modified", lastModified));
            return response;
        }));
        Assert.False(File.Exists(Partial + ".meta"));
        await Download(req =>
        {
            Assert.Null(req.Headers.Range);
            var response = Response(HttpStatusCode.OK, "NEWBODY", tag: "\"b\"");
            response.Headers.Date = new DateTimeOffset(2025, 10, 21, 7, 28, 10, TimeSpan.Zero);
            response.Content.Headers.LastModified = response.Headers.Date.Value.AddSeconds(-10);
            return response;
        });
        Assert.Equal("NEWBODY", File.ReadAllText(Destination));
    }

    [Fact]
    public async Task Validator_StrongTagDisplacesSavedDateEvenAtIdenticalTimestamp()
    {
        const string modified = "Tue, 21 Oct 2025 07:28:00 GMT";
        File.WriteAllText(Partial, "OLD");
        SeedMetadata(Partial, 945, Resource, modified);
        var calls = 0;
        await Download(req =>
        {
            if (++calls == 1)
            {
                Assert.NotNull(req.Headers.IfRange!.Date);
                var response = Response(HttpStatusCode.PartialContent, "BODY", "bytes 3-6/7", "\"b\"");
                response.Headers.Date = new DateTimeOffset(2025, 10, 21, 7, 28, 10, TimeSpan.Zero);
                response.Content.Headers.LastModified = response.Headers.Date.Value.AddSeconds(-10);
                return response;
            }
            Assert.Null(req.Headers.Range);
            return Response(HttpStatusCode.OK, "NEWBODY", tag: "\"b\"");
        });
        Assert.Equal(2, calls);
        Assert.Equal("NEWBODY", File.ReadAllText(Destination));
    }

    [Fact]
    public async Task SameLengthPartialWithDifferentBytesForcesCleanRequest()
    {
        SeedPartial();
        File.WriteAllText(Partial, "NEW");
        var result = await Download(req =>
        {
            Assert.Null(req.Headers.Range);
            return Response(HttpStatusCode.OK, "OLDTAIL");
        });
        Assert.Equal(0, result.BytesReused);
        Assert.Equal("OLDTAIL", File.ReadAllText(result.FilePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task FullDownload_RejectsOtherSuccessfulStatusesWithoutOverwriting(HttpStatusCode status)
    {
        File.WriteAllText(Destination, "KEEP");
        await Assert.ThrowsAsync<WorkshopException>(() => Download(_ => Response(status)));
        Assert.Equal("KEEP", File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData(".workshopvault-meta.json")]
    [InlineData(".WORKSHOPVAULT-META.JSON")]
    [InlineData("directory/.workshopvault-meta.json. ")]
    [InlineData(".wor\u212Ashopvault-meta.json")]
    [InlineData(".work\u017Fhopvault-meta.json")]
    [InlineData(".wor\u212Ashopvault-meta.json", true)]
    [InlineData(".work\u017Fhopvault-meta.json", true)]
    public async Task Publication_RemapsReservedSidecarAfterSanitizing(string suggested, bool fromUrl = false)
    {
        var sidecar = new WorkshopMetadataSidecar(WorkshopMetadataSidecarStore.CurrentSchemaVersion,
            42, 1, 0, 0, "existing", 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 3, 1, true);
        await WorkshopMetadataSidecarStore.WriteAsync(_root.FullName, sidecar);
        using var http = new HttpClient(new StubRedirectHandler(_ => Response(HttpStatusCode.OK, "payload")));

        var url = fromUrl ? "https://example.invalid/" + Uri.EscapeDataString(suggested) : Resource;
        var result = await LegacyDownloader.DownloadAsync(http, 945, url, _root.FullName,
            fromUrl ? null : suggested, 1024, resume: true);

        Assert.Equal(Path.Combine(_root.FullName, "item-945.bin"), result.FilePath);
        Assert.Equal("payload", File.ReadAllText(result.FilePath));
        Assert.Equal(sidecar, await WorkshopMetadataSidecarStore.ReadAsync(_root.FullName));
    }

    [Fact]
    public async Task Publication_TruncatedSurrogateCannotBreakNameNormalization()
    {
        var validAtLimit = new string('x', 99) + "\U0001F30D";
        using var http = new HttpClient(new StubRedirectHandler(_ => Response(HttpStatusCode.OK, "payload")));
        var result = await LegacyDownloader.DownloadAsync(http, 945, Resource, _root.FullName, validAtLimit, 1024, resume: true);
        Assert.Equal(Path.Combine(_root.FullName, new string('x', 99)), result.FilePath);

        // Pre-existing malformed lone surrogate in input still falls back safely instead of throwing.
        var loneSurrogate = new string('x', 10) + '\uD83C';
        var fallbackDest = Path.Combine(_root.FullName, "lone-surrogate");
        var fallbackResult = await LegacyDownloader.DownloadAsync(http, 945, Resource, fallbackDest, loneSurrogate, 1024, resume: true);
        Assert.Equal(Path.Combine(fallbackDest, "item-945.bin"), fallbackResult.FilePath);
    }

    [Fact]
    public async Task Publication_PreservesNonReservedUnicodeSpelling()
    {
        const string name = "Stra\u00dfe-\u212A-\u017F.bin";
        using var http = new HttpClient(new StubRedirectHandler(_ => Response(HttpStatusCode.OK, "payload")));
        var result = await LegacyDownloader.DownloadAsync(http, 945, Resource, _root.FullName, name, 1024, resume: true);
        Assert.Equal(Path.Combine(_root.FullName, name), result.FilePath);
    }

    [Theory]
    [InlineData(".wv-legacy-42-mod.zip.partial")]
    [InlineData(".wv-legacy-42-mod.zip.partial.meta")]
    [InlineData(".wv-legacy-42-mod.zip.partial.lock")]
    [InlineData(".wv-legacy-42-1234.tmp")]
    [InlineData(".wv-999-abc.partial")]
    [InlineData(".WV-999-abc.partial", true)]
    [InlineData(".\uFF37\uFF36-999-abc.partial", true)]
    public async Task Publication_RemapsReservedNamesWithoutReplacingOpenFiles(string name, bool fromUrl = false)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, "control");
        using var http = new HttpClient(new StubRedirectHandler(_ => Response(HttpStatusCode.OK, "payload")));
        var url = fromUrl ? "https://example.invalid/%2E" + name[1..] : Resource;

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await LegacyDownloader.DownloadAsync(http, 945, url, _root.FullName,
                fromUrl ? null : name, 1024, resume: false);

            Assert.Equal(Path.Combine(_root.FullName, "item-945.bin"), result.FilePath);
            Assert.Equal("payload", File.ReadAllText(result.FilePath));
            // A Unix rename could replace a locked file while its old handle remains open.
            Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        }
        Assert.Equal("control", File.ReadAllText(path));
    }

    [Fact]
    public async Task NonResumable_UsesUniqueExclusiveTempWithoutTouchingSharedState()
    {
        SeedPartial();
        var original = File.ReadAllText(Partial + ".meta");
        var names = new HashSet<string>();
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<WorkshopException>(() => Download(req =>
            {
                Assert.Null(req.Headers.Range);
                var path = Assert.Single(Directory.GetFiles(_root.FullName, ".wv-legacy-945-*.tmp"));
                Assert.True(names.Add(path));
                Assert.Throws<IOException>(() => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
                return Response(HttpStatusCode.OK, "BAD", declared: 10);
            }, resume: false));
            Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
            Assert.False(File.Exists(Partial + ".lock"));
            Assert.Equal("OLD", File.ReadAllText(Partial));
            Assert.Equal(original, File.ReadAllText(Partial + ".meta"));
        }
    }

    [Fact]
    public async Task Windows_PinsTargetAndAncestorsBeforeOpeningAnyFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root.FullName, "parent");
        var target = Path.Combine(parent, "downloads");
        using var http = new HttpClient(new StubRedirectHandler(_ => Response(HttpStatusCode.OK, "BODY")));
        FileStream OpenLock()
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            foreach (var path in new[] { target, parent })
            {
                var error = Assert.Throws<IOException>(() => Directory.Move(path, path + "-moved"));
                Assert.Equal(unchecked((int)0x80070020), error.HResult);
            }
            return File.Create(Path.Combine(target, "test.lock"));
        }

        var result = await LegacyDownloader.DownloadCoreAsync(http, 945, Resource, target, "mod.zip", 1024,
            resume: true, openLock: OpenLock);
        Assert.Equal("BODY", File.ReadAllText(result.FilePath));
        Directory.Move(target, target + "-moved");
        Directory.Move(parent, parent + "-moved");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task LockCreation_AccessDeniedAllowsExactlyThreeRetries(int failures)
    {
        var attempts = 0;
        var requests = 0;
        using var http = new HttpClient(new StubRedirectHandler(_ =>
        {
            requests++;
            return Response(HttpStatusCode.OK, "BODY");
        }));
        FileStream OpenLock()
        {
            if (++attempts <= failures) throw new IOException("Access denied", unchecked((int)0x80070005));
            return File.Create(Partial + ".lock");
        }

        var download = LegacyDownloader.DownloadCoreAsync(http, 945, Resource, _root.FullName, "mod.zip", 1024,
            resume: true, openLock: OpenLock);
        if (failures == 4)
        {
            var error = await Assert.ThrowsAsync<WorkshopException>(() => download);
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.Equal(0, requests);
            Assert.False(File.Exists(Partial));
        }
        else
        {
            Assert.Equal("BODY", File.ReadAllText((await download).FilePath));
            Assert.Equal(1, requests);
        }
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task LockCreation_PersistentAccessDeniedFailsBeforeNetworkAndWithoutCancellation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var rule = new System.Security.AccessControl.FileSystemAccessRule(identity.User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        System.Security.AccessControl.DirectorySecurity acl;
        try
        {
            acl = _root.GetAccessControl();
            acl.AddAccessRule(rule);
            _root.SetAccessControl(acl);
        }
        catch (UnauthorizedAccessException) { return; } // No WRITE_DAC in some sandboxes.
        try
        {
            try
            {
                using var probe = File.Create(Path.Combine(_root.FullName, "acl-probe"));
                return; // The sandbox accepted the ACL but does not enforce the deny.
            }
            catch (UnauthorizedAccessException) { }

            var error = await Assert.ThrowsAsync<WorkshopException>(() =>
                Download(_ => throw new InvalidOperationException()).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.Equal(unchecked((int)0x80070005), Assert.IsType<IOException>(error.InnerException).HResult);
            Assert.False(File.Exists(Partial + ".lock"));
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(rule);
            _root.SetAccessControl(acl);
        }
    }

    [Fact]
    public async Task Publication_RejectsDestinationLinkIntroducedDuringTransfer()
    {
        var victim = Path.Combine(_root.FullName, "victim");
        File.WriteAllText(victim, "KEEP");
        var junction = false;
        var target = Directory.CreateDirectory(Path.Combine(_root.FullName, "other"));
        try
        {
            var error = await Assert.ThrowsAsync<WorkshopException>(() => Download(_ =>
            {
                junction = CreateReparsePoint(Destination, victim, target.FullName);
                return Response(HttpStatusCode.OK, "BODY");
            }));
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.Equal("KEEP", File.ReadAllText(victim));
            Assert.True(File.GetAttributes(Destination).HasFlag(FileAttributes.ReparsePoint));
        }
        finally { DeleteReparsePoint(Destination, junction); }
    }

    [Fact]
    public async Task Publication_CannotPublishSameLengthReplacementOfOpenStage()
    {
        SeedPartial();
        var attempt = Download(_ =>
        {
            void Swap() => File.Move(Partial, Partial + ".retired");
            if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(Swap);
            else
            {
                Swap();
                File.WriteAllText(Partial, "BAD");
            }
            return Response(HttpStatusCode.RequestedRangeNotSatisfiable, range: "bytes */3");
        });
        if (OperatingSystem.IsWindows())
            Assert.Equal("OLD", File.ReadAllText((await attempt).FilePath));
        else
        {
            Assert.Equal(WorkshopErrorKind.IoError, (await Assert.ThrowsAsync<WorkshopException>(() => attempt)).Kind);
            Assert.False(File.Exists(Destination));
        }
    }

    [Fact]
    public async Task Publication_ParentSwapCannotRedirectOutput()
    {
        var parent = Path.Combine(_root.FullName, "parent");
        var dest = Path.Combine(parent, "downloads");
        var moved = parent + "-retired";
        var other = Directory.CreateDirectory(Path.Combine(_root.FullName, "other"));
        var swapped = false;
        using var http = new HttpClient(new StubRedirectHandler(_ =>
        {
            try { Directory.Move(parent, moved); }
            catch (IOException) when (OperatingSystem.IsWindows()) { }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
            if (Directory.Exists(moved))
            {
                CreateDirectoryReparsePoint(parent, other.FullName);
                swapped = true;
            }
            return Response(HttpStatusCode.OK, "BODY");
        }));
        try
        {
            var attempt = LegacyDownloader.DownloadAsync(http, 945, Resource, dest, "mod.zip", 1024, resume: true);
            if (OperatingSystem.IsWindows())
            {
                var result = await attempt;
                Assert.False(swapped);
                Assert.Equal("BODY", File.ReadAllText(result.FilePath));
            }
            else
            {
                Assert.Equal(WorkshopErrorKind.IoError, (await Assert.ThrowsAsync<WorkshopException>(() => attempt)).Kind);
                Assert.True(swapped);
                Assert.False(File.Exists(Path.Combine(moved, "downloads", "mod.zip")));
            }
            Assert.Empty(other.GetFileSystemInfos());
        }
        finally { if (swapped) DeleteReparsePoint(parent, isDirectory: true); }
    }

    [Fact]
    public async Task CheckpointWriteFailure_RejectsInterveningEntryAndDoesNotReuseNewBytes()
    {
        using var http = new HttpClient(new StubRedirectHandler(_ =>
            Response(HttpStatusCode.OK, "NEW", tag: "\"b\"", declared: 7)));
        SeedPartial();
        var progress = new InlineProgress(_ => Directory.CreateDirectory(Partial + ".meta"));
        var error = await Assert.ThrowsAsync<WorkshopException>(() => LegacyDownloader.DownloadAsync(
            http, 945, Resource, _root.FullName, "mod.zip", 1024, resume: true, progress: progress));
        Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
        Assert.False(File.Exists(Destination));
        Assert.Equal("NEW", File.ReadAllText(Partial));
        Directory.Delete(Partial + ".meta");
        await Download(req =>
        {
            Assert.Null(req.Headers.Range);
            return Response(HttpStatusCode.OK, "OLDTAIL");
        });
        Assert.Equal("OLDTAIL", File.ReadAllText(Destination));
    }

    private sealed class InlineProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulFullDownload_ReplacesExistingDestinationAndCleansStaging(bool resume)
    {
        File.WriteAllText(Destination, "EXISTING");
        var result = await Download(_ => Response(HttpStatusCode.OK, "NEW"), resume);
        Assert.Equal("NEW", File.ReadAllText(result.FilePath));
        Assert.Equal(3, result.BytesDownloaded);
        Assert.False(File.Exists(Partial));
        Assert.False(File.Exists(Partial + ".meta"));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
        Assert.Equal(resume, File.Exists(Partial + ".lock"));
    }

    [Fact]
    public void UnixInterop_HasNoDirectStatFamilyDependency()
    {
        var imports = typeof(LegacyDownloader).GetNestedTypes(System.Reflection.BindingFlags.NonPublic)
            .SelectMany(type => type.GetMethods(System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            .SelectMany(method => method.GetCustomAttributes(typeof(System.Runtime.InteropServices.DllImportAttribute), false))
            .Cast<System.Runtime.InteropServices.DllImportAttribute>();
        Assert.DoesNotContain(imports, import => import.EntryPoint?.Contains("stat", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static bool CreateReparsePoint(string linkPath, string targetFile, string targetDir)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetFile);
            return false;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            // On Windows without SeCreateSymbolicLinkPrivilege, an NTFS junction creates a genuine
            // FileAttributes.ReparsePoint entry without requiring elevation.
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            })!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
            return true;
        }
    }

    private static bool CreateDirectoryReparsePoint(string linkPath, string targetDir)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            })!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
            return true;
        }
    }

    private static void DeleteReparsePoint(string linkPath, bool isDirectory)
    {
        if (isDirectory)
        {
            if (Directory.Exists(linkPath))
                Directory.Delete(linkPath);
        }
        else if (File.Exists(linkPath))
        {
            File.Delete(linkPath);
        }
    }

    private sealed class StubRedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class TruncatedAfterChunkStream(byte[] chunk) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_sent) return 0;
            _sent = true;
            var toCopy = Math.Min(count, chunk.Length);
            Buffer.BlockCopy(chunk, 0, buffer, offset, toCopy);
            return toCopy;
        }
    }
}
