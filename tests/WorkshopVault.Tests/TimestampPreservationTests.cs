using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;
using WorkshopVault.Core;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class TimestampPreservationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-ts-");

    public void Dispose()
    {
        try
        {
            if (_root.Exists)
                _root.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private static readonly byte[] SampleBytes = "<ModMetaData><name>TimestampMod</name></ModMetaData>"u8.ToArray();

    private static DepotManifest.FileData MakeFile(string name, byte[]? content = null)
    {
        var bytes = content ?? SampleBytes;
        var f = new DepotManifest.FileData(
            name,
            new byte[20],
            0,
            (ulong)bytes.Length,
            SHA1.HashData(bytes),
            "",
            false,
            1);
        if (bytes.Length > 0)
            f.Chunks.Add(new DepotManifest.ChunkData(SHA1.HashData(bytes), 0, 0, 0, (uint)bytes.Length));
        return f;
    }

    private static Task<int> ServeBytes(byte[] bytes, DepotManifest.ChunkData chunk, byte[] buffer)
    {
        Array.Copy(bytes, (int)chunk.Offset, buffer, 0, buffer.Length);
        return Task.FromResult(buffer.Length);
    }

    private static void AssertTimestampMatchesUtc(DateTimeOffset expectedUtc, DateTime actualUtc)
    {
        var diff = Math.Abs((actualUtc - expectedUtc.UtcDateTime).TotalSeconds);
        Assert.True(diff <= 2.0, $"Expected UTC timestamp {expectedUtc:O}, got {actualUtc:O} (diff {diff:0.###}s).");
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void SeedLegacyMetadata(string partial, ulong publishedFileId, string url, string validator)
    {
        var bytes = File.ReadAllBytes(partial);
        var hash = Digest(new Uri(url).GetLeftPart(UriPartial.Query));
        File.WriteAllText(partial + ".meta", System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 3,
            publishedFileId,
            originalUrlSha256 = hash,
            effectiveUrlSha256 = hash,
            validator,
            expectedTotalLength = (long?)null,
            partialLength = bytes.Length,
            partialSha256 = Convert.ToHexString(SHA256.HashData(bytes))
        }));
    }

    [Fact]
    public async Task DepotMaterializePublishAndSidecar_PreservesExactRevisionTimestamp_AndPassesVerify()
    {
        var targetUtc = new DateTimeOffset(2023, 8, 19, 14, 25, 36, TimeSpan.Zero);
        var dest = Path.Combine(_root.FullName, "depot-published", "42-1001");
        var aboutFile = MakeFile("About/About.xml");
        var nestedFile = MakeFile("Defs/Deep/Sub/Thing.xml");
        var emptySentinel = new DepotManifest.FileData("empty.lock", new byte[20], 0, 0, new byte[20], "", false, 0);
        DepotManifest.FileData[] manifestFiles = [aboutFile, nestedFile, emptySentinel];

        using (var partial = new PartialStore(dest, 42, resume: true))
        {
            await FileMaterializer.MaterializeAsync(
                partial.OutputPath,
                manifestFiles,
                (chunk, buf) => ServeBytes(SampleBytes, chunk, buf),
                _ => { },
                CancellationToken.None,
                lastWriteTimeUtc: targetUtc);

            partial.Publish(overwriteExisting: false);
        }

        var sidecar = new WorkshopMetadataSidecar(
            WorkshopMetadataSidecarStore.CurrentSchemaVersion,
            42, 294100, 294100, 1001, "TimestampMod", 12345, targetUtc, DateTimeOffset.UtcNow,
            SampleBytes.Length * 2, 3, IsLegacyUgc: false);
        var sidecarPath = await WorkshopMetadataSidecarStore.WriteAsync(dest, sidecar, CancellationToken.None, targetUtc);
        FileMaterializer.TrySetDirectoryLastWriteTimeUtc(dest, targetUtc);

        // Files (including empty sentinel and sidecar) retain exact revision UTC timestamp.
        AssertTimestampMatchesUtc(targetUtc, File.GetLastWriteTimeUtc(Path.Combine(dest, "About", "About.xml")));
        AssertTimestampMatchesUtc(targetUtc, File.GetLastWriteTimeUtc(Path.Combine(dest, "Defs", "Deep", "Sub", "Thing.xml")));
        AssertTimestampMatchesUtc(targetUtc, File.GetLastWriteTimeUtc(Path.Combine(dest, "empty.lock")));
        AssertTimestampMatchesUtc(targetUtc, File.GetLastWriteTimeUtc(sidecarPath));

        // Nested subdirectories and published root directory retain exact revision UTC timestamp.
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(Path.Combine(dest, "Defs", "Deep", "Sub")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(Path.Combine(dest, "Defs", "Deep")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(Path.Combine(dest, "Defs")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(Path.Combine(dest, "About")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(dest));

        // Integrity verification still passes with 0 damaged/missing and 0 extra files.
        var inspect = await FileMaterializer.InspectAsync(
            Path.Combine(_root.FullName, "verify-virtual"),
            manifestFiles,
            dest,
            checkExtraFiles: true);
        Assert.Equal(0, inspect.DamagedOrMissing);
        Assert.Equal(0, inspect.ExtraFiles);
        Assert.Empty(inspect.Differences);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("min")]
    [InlineData("epoch")]
    public async Task DepotMaterialize_DisabledOrInvalidTimestamp_KeepsCurrentWallClockTime(string mode)
    {
        DateTimeOffset? requested = mode switch
        {
            "null" => null,
            "min" => DateTimeOffset.MinValue,
            "epoch" => DateTimeOffset.UnixEpoch,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        var beforeUtc = DateTime.UtcNow.AddSeconds(-2);
        var dest = Path.Combine(_root.FullName, "depot-now-" + mode);
        var file = MakeFile("Defs/Current.xml");

        await FileMaterializer.MaterializeAsync(
            dest,
            [file],
            (chunk, buf) => ServeBytes(SampleBytes, chunk, buf),
            _ => { },
            CancellationToken.None,
            lastWriteTimeUtc: requested);

        var fileMtime = File.GetLastWriteTimeUtc(Path.Combine(dest, "Defs", "Current.xml"));
        var dirMtime = Directory.GetLastWriteTimeUtc(dest);
        Assert.True(fileMtime >= beforeUtc, $"Expected wall-clock file mtime >= {beforeUtc:O}, got {fileMtime:O}");
        Assert.True(dirMtime >= beforeUtc, $"Expected wall-clock dir mtime >= {beforeUtc:O}, got {dirMtime:O}");
    }

    [Fact]
    public async Task DepotMaterialize_BasisReusedChunks_ReceiveTargetRevisionTimestamp_AndPassesVerify()
    {
        var basisUtc = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var targetUtc = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);

        var basisDir = Path.Combine(_root.FullName, "basis-old");
        var basisFile = Path.Combine(basisDir, "Defs", "Reused.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(basisFile)!);
        File.WriteAllBytes(basisFile, SampleBytes);
        File.SetLastWriteTimeUtc(basisFile, basisUtc.UtcDateTime);
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(basisFile)!, basisUtc.UtcDateTime);
        Directory.SetLastWriteTimeUtc(basisDir, basisUtc.UtcDateTime);

        var targetDir = Path.Combine(_root.FullName, "target-reused");
        var manifestFile = MakeFile("Defs/Reused.xml");
        var networkCalls = 0;
        var reusedBytes = 0;

        await FileMaterializer.MaterializeAsync(
            targetDir,
            [manifestFile],
            (_, _) =>
            {
                Interlocked.Increment(ref networkCalls);
                throw new InvalidOperationException("Expected 100% chunk reuse from basis.");
            },
            _ => { },
            CancellationToken.None,
            reuseFolders: [basisDir],
            onBytesReused: n => Interlocked.Add(ref reusedBytes, n),
            lastWriteTimeUtc: targetUtc);

        Assert.Equal(0, networkCalls);
        Assert.Equal(SampleBytes.Length, reusedBytes);
        AssertTimestampMatchesUtc(targetUtc, File.GetLastWriteTimeUtc(Path.Combine(targetDir, "Defs", "Reused.xml")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(Path.Combine(targetDir, "Defs")));
        AssertTimestampMatchesUtc(targetUtc, Directory.GetLastWriteTimeUtc(targetDir));

        var inspect = await FileMaterializer.InspectAsync(
            Path.Combine(_root.FullName, "verify-reused"),
            [manifestFile],
            targetDir,
            checkExtraFiles: true);
        Assert.Equal(0, inspect.DamagedOrMissing);
        Assert.Equal(0, inspect.ExtraFiles);
    }

    [Fact]
    public void ResolveDepotTimestamp_PrefersRevisionUpdatedAt_FallsBackToManifestCreationTime_RespectsOptOut()
    {
        var rev = new DateTimeOffset(2025, 3, 10, 11, 12, 13, TimeSpan.Zero);
        var manifestTime = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        Assert.Equal(rev, WorkshopVaultClient.ResolveDepotTimestamp(true, rev, manifestTime));
        Assert.Equal(new DateTimeOffset(manifestTime), WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.MinValue, manifestTime));
        Assert.Equal(new DateTimeOffset(manifestTime), WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.UnixEpoch, manifestTime));
        Assert.Null(WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.UnixEpoch, DateTime.UnixEpoch));
        Assert.Null(WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.MinValue, DateTime.MinValue));
        Assert.Null(WorkshopVaultClient.ResolveDepotTimestamp(false, rev, manifestTime));

        // Local DateTime must be normalized to UTC before comparing against DateTime.UnixEpoch.
        Assert.Null(WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.MinValue, DateTime.UnixEpoch.ToLocalTime()));
        Assert.Null(WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.MinValue, DateTime.UnixEpoch.AddHours(-1).ToLocalTime()));
        Assert.Equal(
            new DateTimeOffset(1970, 1, 1, 1, 0, 0, TimeSpan.Zero),
            WorkshopVaultClient.ResolveDepotTimestamp(true, DateTimeOffset.MinValue, DateTime.UnixEpoch.AddHours(1).ToLocalTime()));
    }

    [Fact]
    public void TrySetFileAndDirectoryLastWriteTimeUtc_FailSafeAndRejectsInvalidOrDisposedHandles()
    {
        var dir = Path.Combine(_root.FullName, "failsafe-ts");
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "sample.bin");
        File.WriteAllBytes(filePath, SampleBytes);

        var validUtc = new DateTimeOffset(2023, 6, 7, 8, 9, 10, TimeSpan.Zero);
        var originalMtime = File.GetLastWriteTimeUtc(filePath);

        // 1. <= UnixEpoch rejected cleanly for both files and directories.
        using (var rw = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(FileMaterializer.TrySetFileLastWriteTimeUtc(rw, DateTimeOffset.MinValue));
            Assert.False(FileMaterializer.TrySetFileLastWriteTimeUtc(rw, DateTimeOffset.UnixEpoch));
            Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(filePath));

            Assert.True(FileMaterializer.TrySetFileLastWriteTimeUtc(rw, validUtc));
        }
        AssertTimestampMatchesUtc(validUtc, File.GetLastWriteTimeUtc(filePath));

        // 2. Restricted handle (read-only on Windows lacks FILE_WRITE_ATTRIBUTES -> UnauthorizedAccessException) stays fail-safe.
        if (OperatingSystem.IsWindows())
        {
            using var ro = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Assert.False(FileMaterializer.TrySetFileLastWriteTimeUtc(ro, new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)));
            AssertTimestampMatchesUtc(validUtc, File.GetLastWriteTimeUtc(filePath));
        }

        // 3. ObjectDisposedException must NEVER be swallowed (programmer/lifetime bug must surface).
        var disposed = File.OpenHandle(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        disposed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => FileMaterializer.TrySetFileLastWriteTimeUtc(disposed, validUtc));

        // 4. Directory helper rejects <= UnixEpoch, missing paths, and files, and stamps ordinary directories.
        Assert.False(FileMaterializer.TrySetDirectoryLastWriteTimeUtc(dir, DateTimeOffset.MinValue));
        Assert.False(FileMaterializer.TrySetDirectoryLastWriteTimeUtc(dir, DateTimeOffset.UnixEpoch));
        Assert.False(FileMaterializer.TrySetDirectoryLastWriteTimeUtc(Path.Combine(dir, "does-not-exist"), validUtc));
        Assert.False(FileMaterializer.TrySetDirectoryLastWriteTimeUtc(filePath, validUtc));
        Assert.True(FileMaterializer.TrySetDirectoryLastWriteTimeUtc(dir, validUtc));
        AssertTimestampMatchesUtc(validUtc, Directory.GetLastWriteTimeUtc(dir));
    }

    [Fact]
    public void ApplyDirectoryTimestampsBottomUp_NeverFollowsOrStampsReparsePointTargets()
    {
        var externalTarget = Path.Combine(_root.FullName, "external-target");
        Directory.CreateDirectory(externalTarget);
        var sentinelUtc = new DateTimeOffset(2021, 2, 3, 4, 5, 6, TimeSpan.Zero);
        Directory.SetLastWriteTimeUtc(externalTarget, sentinelUtc.UtcDateTime);

        var modRoot = Path.Combine(_root.FullName, "mod-with-link");
        var ordinarySubdir = Path.Combine(modRoot, "Ordinary");
        Directory.CreateDirectory(ordinarySubdir);
        var linkPath = Path.Combine(modRoot, "LinkedOutside");

        var createdLink = TryCreateDirectoryLink(linkPath, externalTarget);
        if (!createdLink)
            return; // Restricted environment without symlink/junction creation capability.

        var desiredUtc = new DateTimeOffset(2024, 11, 12, 13, 14, 15, TimeSpan.Zero);
        FileMaterializer.ApplyDirectoryTimestampsBottomUp(modRoot, desiredUtc);

        AssertTimestampMatchesUtc(desiredUtc, Directory.GetLastWriteTimeUtc(ordinarySubdir));
        AssertTimestampMatchesUtc(desiredUtc, Directory.GetLastWriteTimeUtc(modRoot));
        // The external directory targeted by the symlink/junction must remain untouched!
        AssertTimestampMatchesUtc(sentinelUtc, Directory.GetLastWriteTimeUtc(externalTarget));
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch
        {
            if (!OperatingSystem.IsWindows())
                return false;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public async Task LegacyDownloader_HttpLastModified_Fresh200_SetsExactTimestampOverFallback()
    {
        var httpLastModified = new DateTimeOffset(2015, 10, 21, 7, 28, 0, TimeSpan.Zero);
        var fallbackUpdated = new DateTimeOffset(2023, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var payload = "LEGACY_200_PAYLOAD"u8.ToArray();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }

            var header =
                $"HTTP/1.1 200 OK\r\n" +
                $"Last-Modified: {httpLastModified:R}\r\n" +
                $"Content-Length: {payload.Length}\r\n" +
                $"Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cts.Token);
            await stream.WriteAsync(payload, cts.Token);
        }, cts.Token);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var dest = Path.Combine(_root.FullName, "legacy-200");
        var url = $"http://{listener.LocalEndpoint}/mod.zip";
        var result = await LegacyDownloader.DownloadAsync(
            http, 5001, url, dest, "mod.zip", maxBytes: 1024, resume: true,
            allowHttpForTesting: true, ct: cts.Token,
            fallbackLastModifiedUtc: fallbackUpdated, preserveTimestamps: true);

        await serverTask;
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath));
        AssertTimestampMatchesUtc(httpLastModified, File.GetLastWriteTimeUtc(result.FilePath));
    }

    [Fact]
    public async Task LegacyDownloader_HttpLastModified_Resumed206And416_SetsExactTimestamp()
    {
        var payload = "0123456789ABCDEFGHIJ"u8.ToArray();
        var lm206 = new DateTimeOffset(2019, 3, 14, 12, 34, 56, TimeSpan.Zero);
        var lm416 = new DateTimeOffset(2018, 2, 2, 3, 4, 5, TimeSpan.Zero);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            // Request 1: 206 Partial Content
            using (var c1 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s1 = c1.GetStream())
            using (var r1 = new StreamReader(s1, Encoding.ASCII, leaveOpen: true))
            {
                while (await r1.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                var tail = payload[10..];
                var h =
                    $"HTTP/1.1 206 Partial Content\r\n" +
                    $"ETag: \"v1\"\r\n" +
                    $"Last-Modified: {lm206:R}\r\n" +
                    $"Content-Range: bytes 10-{payload.Length - 1}/{payload.Length}\r\n" +
                    $"Content-Length: {tail.Length}\r\n" +
                    $"Connection: close\r\n\r\n";
                await s1.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
                await s1.WriteAsync(tail, cts.Token);
            }

            // Request 2: 416 Range Not Satisfiable (already complete)
            using (var c2 = await listener.AcceptTcpClientAsync(cts.Token))
            using (var s2 = c2.GetStream())
            using (var r2 = new StreamReader(s2, Encoding.ASCII, leaveOpen: true))
            {
                while (await r2.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                var h =
                    $"HTTP/1.1 416 Range Not Satisfiable\r\n" +
                    $"ETag: \"v1\"\r\n" +
                    $"Last-Modified: {lm416:R}\r\n" +
                    $"Content-Range: bytes */{payload.Length}\r\n" +
                    $"Content-Length: 0\r\n" +
                    $"Connection: close\r\n\r\n";
                await s2.WriteAsync(Encoding.ASCII.GetBytes(h), cts.Token);
            }
        }, cts.Token);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var url = $"http://{listener.LocalEndpoint}/mod.zip";

        // 206 resume
        var dest206 = Path.Combine(_root.FullName, "legacy-206");
        Directory.CreateDirectory(dest206);
        var partial206 = Path.Combine(dest206, ".wv-legacy-5002-mod.zip.partial");
        File.WriteAllBytes(partial206, payload[..10]);
        SeedLegacyMetadata(partial206, 5002, url, "\"v1\"");

        var res206 = await LegacyDownloader.DownloadAsync(
            http, 5002, url, dest206, "mod.zip", maxBytes: 1024, resume: true,
            allowHttpForTesting: true, ct: cts.Token,
            fallbackLastModifiedUtc: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            preserveTimestamps: true);
        Assert.Equal(10, res206.BytesReused);
        Assert.Equal(payload, File.ReadAllBytes(res206.FilePath));
        AssertTimestampMatchesUtc(lm206, File.GetLastWriteTimeUtc(res206.FilePath));

        // 416 already-complete resume
        var dest416 = Path.Combine(_root.FullName, "legacy-416");
        Directory.CreateDirectory(dest416);
        var partial416 = Path.Combine(dest416, ".wv-legacy-5003-mod.zip.partial");
        File.WriteAllBytes(partial416, payload);
        SeedLegacyMetadata(partial416, 5003, url, "\"v1\"");

        var res416 = await LegacyDownloader.DownloadAsync(
            http, 5003, url, dest416, "mod.zip", maxBytes: 1024, resume: true,
            allowHttpForTesting: true, ct: cts.Token,
            fallbackLastModifiedUtc: new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            preserveTimestamps: true);
        Assert.Equal(payload.Length, res416.BytesReused);
        Assert.Equal(0, res416.BytesDownloaded);
        Assert.Equal(payload, File.ReadAllBytes(res416.FilePath));
        AssertTimestampMatchesUtc(lm416, File.GetLastWriteTimeUtc(res416.FilePath));

        await serverTask;
    }

    [Fact]
    public async Task LegacyDownloader_MissingHttpLastModified_FallsBackToDetailsTimeUpdated()
    {
        var fallbackUpdated = new DateTimeOffset(2022, 7, 8, 9, 10, 11, TimeSpan.Zero);
        var payload = "NO_LAST_MODIFIED_HEADER"u8.ToArray();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }

            var header = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cts.Token);
            await stream.WriteAsync(payload, cts.Token);
        }, cts.Token);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var dest = Path.Combine(_root.FullName, "legacy-fallback");
        var url = $"http://{listener.LocalEndpoint}/mod.zip";
        var result = await LegacyDownloader.DownloadAsync(
            http, 5004, url, dest, "mod.zip", maxBytes: 1024, resume: false,
            allowHttpForTesting: true, ct: cts.Token,
            fallbackLastModifiedUtc: fallbackUpdated, preserveTimestamps: true);

        await serverTask;
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath));
        AssertTimestampMatchesUtc(fallbackUpdated, File.GetLastWriteTimeUtc(result.FilePath));
    }

    [Fact]
    public async Task LegacyDownloader_PreserveTimestampsFalse_KeepsCurrentWallClockTime()
    {
        var httpLastModified = new DateTimeOffset(2015, 10, 21, 7, 28, 0, TimeSpan.Zero);
        var fallbackUpdated = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var payload = "OPT_OUT_TIMESTAMPS"u8.ToArray();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }

            var header =
                $"HTTP/1.1 200 OK\r\n" +
                $"Last-Modified: {httpLastModified:R}\r\n" +
                $"Content-Length: {payload.Length}\r\n" +
                $"Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cts.Token);
            await stream.WriteAsync(payload, cts.Token);
        }, cts.Token);

        var beforeUtc = DateTime.UtcNow.AddSeconds(-2);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var dest = Path.Combine(_root.FullName, "legacy-opt-out");
        var url = $"http://{listener.LocalEndpoint}/mod.zip";
        var result = await LegacyDownloader.DownloadAsync(
            http, 5005, url, dest, "mod.zip", maxBytes: 1024, resume: true,
            allowHttpForTesting: true, ct: cts.Token,
            fallbackLastModifiedUtc: fallbackUpdated, preserveTimestamps: false);

        await serverTask;
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath));
        var actualMtime = File.GetLastWriteTimeUtc(result.FilePath);
        Assert.True(actualMtime >= beforeUtc, $"Expected wall-clock file mtime >= {beforeUtc:O}, got {actualMtime:O}");
    }
}
