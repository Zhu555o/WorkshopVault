using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkshopVault.Core;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class LegacyHardeningRegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-legacy-hardening-");

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }

        public LoopbackServer(Func<string, Dictionary<string, string>, (int Status, string Reason, string ExtraHeaders, byte[] Body, bool Truncate)> responder)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }

                    using (client)
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
                    {
                        var requestLine = await reader.ReadLineAsync(_cts.Token);
                        if (string.IsNullOrEmpty(requestLine)) continue;
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        while (await reader.ReadLineAsync(_cts.Token) is { Length: > 0 } line)
                        {
                            var colon = line.IndexOf(':');
                            if (colon > 0)
                                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                        }

                        var (status, reason, extraHeaders, body, truncate) = responder(requestLine, headers);
                        var contentLength = truncate ? body.Length + 10 : body.Length;
                        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Length: {contentLength}\r\n{extraHeaders}Connection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
                        if (body.Length > 0)
                            await stream.WriteAsync(body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                }
            });
        }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    private static HttpClient CreateLoopbackHttpClient() =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });

    // -------------------------------------------------------------------------
    // R5F-H02: HFS+ / Default_Ignorable / Format / Control reserved-name bypass
    // -------------------------------------------------------------------------

    [Theory]
    // Apple HFS+ UCStringCompareData.h / FastUnicodeCompare ignorable code points
    [InlineData(0x200C)]
    [InlineData(0x200D)]
    [InlineData(0x200E)]
    [InlineData(0x200F)]
    [InlineData(0x202A)]
    [InlineData(0x202B)]
    [InlineData(0x202C)]
    [InlineData(0x202D)]
    [InlineData(0x202E)]
    [InlineData(0x206A)]
    [InlineData(0x206B)]
    [InlineData(0x206C)]
    [InlineData(0x206D)]
    [InlineData(0x206E)]
    [InlineData(0x206F)]
    [InlineData(0xFEFF)]
    // C0 / C1 controls
    [InlineData(0x0000)]
    [InlineData(0x001F)]
    [InlineData(0x007F)]
    [InlineData(0x0085)]
    [InlineData(0x009F)]
    // Unicode Default_Ignorable_Code_Point & UnicodeCategory.Format
    [InlineData(0x00AD)]
    [InlineData(0x034F)]
    [InlineData(0x061C)]
    [InlineData(0x115F)]
    [InlineData(0x1160)]
    [InlineData(0x17B4)]
    [InlineData(0x17B5)]
    [InlineData(0x180B)]
    [InlineData(0x180E)]
    [InlineData(0x180F)]
    [InlineData(0x200B)]
    [InlineData(0x2060)]
    [InlineData(0x2066)]
    [InlineData(0x2069)]
    [InlineData(0x3164)]
    [InlineData(0xFE00)]
    [InlineData(0xFE0F)]
    [InlineData(0xFFA0)]
    [InlineData(0xFFF0)]
    [InlineData(0xFFF8)]
    [InlineData(0x1BCA0)]
    [InlineData(0x1D173)]
    [InlineData(0xE0001)]
    [InlineData(0xE0100)]
    [InlineData(0xE01EF)]
    public void IsIgnorable_CoversHfsPlusAndUnicodeDefaultIgnorableRanges(int scalar)
    {
        Assert.True(UnicodeCaseFolding.IsIgnorable(new Rune(scalar)));
    }

    [Theory]
    [InlineData('a')]
    [InlineData('Z')]
    [InlineData('0')]
    [InlineData('.')]
    [InlineData('-')]
    [InlineData('_')]
    [InlineData(0x00DF)] // ß
    [InlineData(0x212A)] // Kelvin K
    [InlineData(0x017F)] // Long ſ
    [InlineData(0x6C49)] // 汉
    [InlineData(0xD55C)] // 한
    [InlineData(0x1F30D)] // 🌍
    public void IsIgnorable_DoesNotFlagVisibleCharacters(int scalar)
    {
        Assert.False(UnicodeCaseFolding.IsIgnorable(new Rune(scalar)));
    }

    [Fact]
    public void UnicodeCaseFolding_DefaultFoldRemainsUnchangedForCredentialKeyCompatibility()
    {
        // PlatformCredentialStores relies on UnicodeCaseFolding.Fold preserving non-case-folded code points.
        Assert.Equal("a\u200Cb", UnicodeCaseFolding.Fold("A\u200Cb"));
        Assert.Equal("ab", UnicodeCaseFolding.FoldForReservedNameComparison("A\u200Cb"));
    }

    [Theory]
    [InlineData(".workshopvault-meta.j\u200Cson", false, false)]
    [InlineData(".workshopvault-meta.j\u200Cson", false, true)]
    [InlineData(".workshopvault-meta.j\u200Cson", true, false)]
    [InlineData(".workshopvault-meta.j\u200Cson", true, true)]
    [InlineData(".workshopvault-meta.j\u200Dson", false, false)]
    [InlineData(".workshopvault-meta.j\u200Eson", false, false)]
    [InlineData(".workshopvault-meta.j\u200Fson", false, false)]
    [InlineData("\uFEFF.workshopvault-meta.json", false, false)]
    [InlineData("\uFEFF.workshopvault-meta.json", true, false)]
    [InlineData(".workshopvault-meta.j\u00ADson", false, false)]
    [InlineData(".workshopvault-meta.j\u00ADson", true, false)]
    [InlineData(".workshopvault-meta.j\u034Fson", false, false)]
    [InlineData(".workshopvault-meta.j\u202Eson", false, false)]
    [InlineData(".workshopvault-meta.j\u2060son", false, false)]
    [InlineData(".workshopvault-meta.j\u206Ason", false, false)]
    [InlineData(".workshopvault-meta.j\uFE00son", false, false)]
    [InlineData(".workshopvault-meta.j\uFE00son", true, false)]
    [InlineData(".workshopvault-meta.j\U000E0100son", false, false)]
    [InlineData(".workshopvault-meta.j\U000E0100son", true, false)]
    [InlineData(".workshopvault-meta.json.\u200C", false, false)]
    [InlineData("\u200C", false, false)]
    [InlineData(".\u200C", false, false)]
    [InlineData(".\u200C.\u200C", false, false)]
    public async Task LoopbackDownload_RemapsIgnorableSidecarAliasesWithoutOverwritingSidecar(
        string maliciousName, bool fromUrl, bool resume)
    {
        var dest = Path.Combine(_root.FullName, "sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dest);

        var sidecar = new WorkshopMetadataSidecar(
            WorkshopMetadataSidecarStore.CurrentSchemaVersion,
            945, 620, 123, 456, "existing-sidecar", 10,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, true);
        await WorkshopMetadataSidecarStore.WriteAsync(dest, sidecar);

        await using var server = new LoopbackServer((_, _) =>
            (200, "OK", "ETag: \"v1\"\r\n", Encoding.UTF8.GetBytes("payload-body"), false));
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var urlPath = fromUrl ? "/ugc/" + Uri.EscapeDataString(maliciousName) : "/ugc/fallback.bin";
        var result = await LegacyDownloader.DownloadAsync(
            http, 945, server.Url(urlPath), dest,
            suggestedFileName: fromUrl ? null : maliciousName,
            maxBytes: 1024, resume: resume, allowHttpForTesting: true, ct: cts.Token);

        Assert.Equal(Path.Combine(dest, "item-945.bin"), result.FilePath);
        Assert.Equal("payload-body", File.ReadAllText(result.FilePath));
        Assert.Equal(sidecar, await WorkshopMetadataSidecarStore.ReadAsync(dest));
    }

    [Theory]
    [InlineData(".w\u200Cv-legacy-42", false, false)]
    [InlineData(".w\u200Cv-legacy-42", true, false)]
    [InlineData(".w\u200Cv-legacy-42", false, true)]
    [InlineData(".w\u200Cv-legacy-42", true, true)]
    [InlineData("\uFEFF.wv-legacy-42", false, false)]
    [InlineData("\uFEFF.wv-legacy-42", true, false)]
    [InlineData(".w\u00ADv-legacy-42", false, false)]
    [InlineData(".w\u034Fv-legacy-42", false, false)]
    [InlineData(".w\u2060v-legacy-42", false, false)]
    [InlineData(".w\u206Av-legacy-42", false, false)]
    [InlineData(".w\uFE0Fv-legacy-42", false, false)]
    [InlineData(".w\U000E0100v-legacy-42", false, false)]
    [InlineData(".w\U000E0100v-legacy-42", true, false)]
    [InlineData(".\uFF37\u200C\uFF36-legacy-42", true, false)]
    [InlineData(".\u200Cwv-legacy-42-mod.zip.partial.lock", false, false)]
    public async Task LoopbackDownload_RemapsIgnorableControlAliasesWithoutReplacingActiveControlFile(
        string maliciousName, bool fromUrl, bool resume)
    {
        var dest = Path.Combine(_root.FullName, "control-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dest);

        var activeControl = Path.Combine(dest, ".wv-legacy-42");
        File.WriteAllText(activeControl, "active-control-content");

        await using var server = new LoopbackServer((_, _) =>
            (200, "OK", "ETag: \"v1\"\r\n", Encoding.UTF8.GetBytes("payload-body"), false));
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var urlPath = fromUrl ? "/ugc/" + Uri.EscapeDataString(maliciousName) : "/ugc/fallback.bin";

        using (File.Open(activeControl, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await LegacyDownloader.DownloadAsync(
                http, 945, server.Url(urlPath), dest,
                suggestedFileName: fromUrl ? null : maliciousName,
                maxBytes: 1024, resume: resume, allowHttpForTesting: true, ct: cts.Token);

            Assert.Equal(Path.Combine(dest, "item-945.bin"), result.FilePath);
            Assert.Equal("payload-body", File.ReadAllText(result.FilePath));
            Assert.Throws<IOException>(() =>
                File.Open(activeControl, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        }

        Assert.Equal("active-control-content", File.ReadAllText(activeControl));
    }

    [Fact]
    public async Task LoopbackDownload_ExplicitPercentEncodedZwnjInUrlIsRemapped()
    {
        var dest = Path.Combine(_root.FullName, "pct-zwnj");
        Directory.CreateDirectory(dest);

        var sidecar = new WorkshopMetadataSidecar(
            WorkshopMetadataSidecarStore.CurrentSchemaVersion,
            945, 620, 1, 2, "keep", 0,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, true);
        await WorkshopMetadataSidecarStore.WriteAsync(dest, sidecar);

        await using var server = new LoopbackServer((_, _) =>
            (200, "OK", "", Encoding.UTF8.GetBytes("safe"), false));
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var sidecarResult = await LegacyDownloader.DownloadAsync(
            http, 945, server.Url("/ugc/.workshopvault-meta.j%E2%80%8Cson"), dest,
            suggestedFileName: null, maxBytes: 1024, resume: false, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(Path.Combine(dest, "item-945.bin"), sidecarResult.FilePath);
        Assert.Equal(sidecar, await WorkshopMetadataSidecarStore.ReadAsync(dest));

        var controlResult = await LegacyDownloader.DownloadAsync(
            http, 946, server.Url("/ugc/%2Ew%E2%80%8Cv-legacy-42"), dest,
            suggestedFileName: null, maxBytes: 1024, resume: false, allowHttpForTesting: true, ct: cts.Token);
        Assert.Equal(Path.Combine(dest, "item-946.bin"), controlResult.FilePath);
    }

    [Theory]
    [InlineData("normal-mod.zip")]
    [InlineData("Stra\u00dfe-\u212A-\u017F.bin")]
    [InlineData("mod\u200C-v1.zip")]
    [InlineData(".workshopvault-meta.json.bak")]
    public async Task LoopbackDownload_PreservesNormalNonReservedFileNamesVerbatim(string fileName)
    {
        var dest = Path.Combine(_root.FullName, "normal-" + Guid.NewGuid().ToString("N"));
        await using var server = new LoopbackServer((_, _) =>
            (200, "OK", "", Encoding.UTF8.GetBytes("normal-data"), false));
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await LegacyDownloader.DownloadAsync(
            http, 945, server.Url("/ugc/file"), dest,
            suggestedFileName: fileName, maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);

        Assert.Equal(Path.Combine(dest, fileName), result.FilePath);
        Assert.Equal("normal-data", File.ReadAllText(result.FilePath));
    }

    // -------------------------------------------------------------------------
    // R5F-M02: UTF-8 byte-bounded final and derived control filenames (<= 255 B)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(76, ".zip", 232, true)]
    [InlineData(76, ".zip", 232, false)]
    [InlineData(83, ".zip", 253, true)]
    [InlineData(83, ".zip", 253, false)]
    [InlineData(84, "a.z", 255, true)]
    [InlineData(84, "a.z", 255, false)]
    public async Task LoopbackDownload_LongMultiByteUtf8FileNamePreservesFinalNameAndBoundsControlFiles(
        int cjkCount, string suffix, int expectedUtf8Bytes, bool resume)
    {
        var longName = new string('汉', cjkCount) + suffix;
        Assert.Equal(expectedUtf8Bytes, Encoding.UTF8.GetByteCount(longName));

        var dest = Path.Combine(_root.FullName, $"utf8-{cjkCount}-{resume}");
        var payload = Encoding.UTF8.GetBytes("LONG_UTF8_FILENAME_PAYLOAD");

        await using var server = new LoopbackServer((_, _) =>
            (200, "OK", "ETag: \"v1\"\r\n", payload, false));
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await LegacyDownloader.DownloadAsync(
            http, 945, server.Url("/ugc/archive.zip"), dest,
            suggestedFileName: longName, maxBytes: 1024, resume: resume, allowHttpForTesting: true, ct: cts.Token);

        Assert.Equal(Path.Combine(dest, longName), result.FilePath);
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath));

        var partial = LegacyDownloader.BuildPartialFileName(945, longName);
        var meta = partial + ".meta";
        var lockFile = partial + ".lock";

        foreach (var derived in new[] { partial, meta, lockFile })
        {
            Assert.StartsWith(".wv-", derived, StringComparison.Ordinal);
            Assert.True(Encoding.UTF8.GetByteCount(derived) <= 255,
                $"Derived control name exceeded 255 UTF-8 bytes: {derived} ({Encoding.UTF8.GetByteCount(derived)} B)");
            Assert.True(Encoding.UTF8.GetByteCount(derived) <= 120,
                $"Compact hashed control name should stay well within 120 ASCII bytes: {derived}");
        }

        var entriesOnDisk = Directory.GetFiles(dest).Select(Path.GetFileName).ToArray();
        Assert.Contains(longName, entriesOnDisk);
        Assert.All(entriesOnDisk, name =>
            Assert.True(Encoding.UTF8.GetByteCount(name!) <= 255));
        if (resume)
            Assert.Contains(lockFile, entriesOnDisk);
        else
            Assert.Single(entriesOnDisk);
    }

    [Fact]
    public async Task LoopbackDownload_LongMultiByteUtf8FileNameResumesDeterministicallyAcrossInterruption()
    {
        var longName = new string('汉', 76) + ".zip"; // 232 UTF-8 bytes -> natural .partial.lock would be 260 B
        Assert.Equal(232, Encoding.UTF8.GetByteCount(longName));

        var dest = Path.Combine(_root.FullName, "utf8-resume");
        var fullPayload = Encoding.UTF8.GetBytes("0123456789ABCDEF");
        var requestCount = 0;

        await using var server = new LoopbackServer((_, headers) =>
        {
            var n = Interlocked.Increment(ref requestCount);
            if (n == 1)
            {
                // First attempt delivers 6 bytes of a 16-byte response then closes (truncated).
                return (200, "OK", "ETag: \"v1\"\r\n", fullPayload[..6], true);
            }

            Assert.True(headers.TryGetValue("Range", out var range) && range == "bytes=6-");
            Assert.True(headers.TryGetValue("If-Range", out var ifRange) && ifRange == "\"v1\"");
            return (206, "Partial Content",
                $"ETag: \"v1\"\r\nContent-Range: bytes 6-{fullPayload.Length - 1}/{fullPayload.Length}\r\n",
                fullPayload[6..], false);
        });
        using var http = CreateLoopbackHttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<WorkshopException>(() => LegacyDownloader.DownloadAsync(
            http, 945, server.Url("/ugc/archive.zip"), dest,
            suggestedFileName: longName, maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token));

        var partial = LegacyDownloader.BuildPartialFileName(945, longName);
        Assert.True(File.Exists(Path.Combine(dest, partial)));
        Assert.True(File.Exists(Path.Combine(dest, partial + ".meta")));
        Assert.True(File.Exists(Path.Combine(dest, partial + ".lock")));

        var completed = await LegacyDownloader.DownloadAsync(
            http, 945, server.Url("/ugc/archive.zip"), dest,
            suggestedFileName: longName, maxBytes: 1024, resume: true, allowHttpForTesting: true, ct: cts.Token);

        Assert.Equal(Path.Combine(dest, longName), completed.FilePath);
        Assert.Equal(6, completed.BytesReused);
        Assert.Equal(10, completed.BytesDownloaded);
        Assert.Equal(fullPayload, File.ReadAllBytes(completed.FilePath));
        Assert.False(File.Exists(Path.Combine(dest, partial)));
        Assert.False(File.Exists(Path.Combine(dest, partial + ".meta")));
    }

    [Fact]
    public void BuildPartialFileName_DistinctLongNamesWithSharedPrefixDoNotCollideAndStayBounded()
    {
        var sharedPrefix = new string('汉', 70);
        var nameA = sharedPrefix + "甲版本一二三.zip"; // 76 CJK + .zip = 232 UTF-8 bytes
        var nameB = sharedPrefix + "乙版本一二三.zip"; // 76 CJK + .zip = 232 UTF-8 bytes
        Assert.Equal(232, Encoding.UTF8.GetByteCount(nameA));
        Assert.Equal(232, Encoding.UTF8.GetByteCount(nameB));

        var partialA = LegacyDownloader.BuildPartialFileName(945, nameA);
        var partialB = LegacyDownloader.BuildPartialFileName(945, nameB);

        Assert.NotEqual(partialA, partialB);
        Assert.Equal(partialA, LegacyDownloader.BuildPartialFileName(945, nameA)); // deterministic

        foreach (var partial in new[] { partialA, partialB })
        {
            Assert.StartsWith(".wv-", partial, StringComparison.Ordinal);
            Assert.True(Encoding.UTF8.GetByteCount(partial + ".lock") <= 255);
            Assert.True(Encoding.UTF8.GetByteCount(partial + ".meta") <= 255);
        }

        // Max ulong publishedFileId must also stay strictly <= 255 UTF-8 bytes.
        var maxIdPartial = LegacyDownloader.BuildPartialFileName(ulong.MaxValue, nameA);
        Assert.StartsWith(".wv-", maxIdPartial, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(maxIdPartial + ".lock") <= 255);
        Assert.True(Encoding.UTF8.GetByteCount(maxIdPartial + ".meta") <= 255);

        // Natural and hashed namespaces must remain disjoint even for crafted short filenames.
        var shortCrafted = "h-" + "945";
        Assert.NotEqual(partialA, LegacyDownloader.BuildPartialFileName(945, shortCrafted));
    }

    [Fact]
    public void SanitizeSegment_BoundsUtf8BytesWithoutMutatingValidNamesOrSplittingSurrogates()
    {
        // Valid names <= 255 UTF-8 bytes stay completely unchanged.
        var cjk76 = new string('汉', 76) + ".zip"; // 232 B
        Assert.Equal(cjk76, OutputNaming.SanitizeSegment(cjk76, "fallback", maxLength: 100));

        var cjk84Exact = new string('汉', 84) + "a.z"; // 255 B
        Assert.Equal(255, Encoding.UTF8.GetByteCount(cjk84Exact));
        Assert.Equal(cjk84Exact, OutputNaming.SanitizeSegment(cjk84Exact, "fallback", maxLength: 100));

        // 90 CJK chars (270 UTF-8 B) is truncated to <= 255 UTF-8 B (85 CJK = 255 B).
        var cjk90 = new string('汉', 90);
        var sanitized90 = OutputNaming.SanitizeSegment(cjk90, "fallback", maxLength: 100);
        Assert.Equal(new string('汉', 85), sanitized90);
        Assert.Equal(255, Encoding.UTF8.GetByteCount(sanitized90));

        // 84 CJK chars + 4-byte emoji = 256 UTF-8 B -> truncated on Rune boundary without split surrogate.
        var cjk84Emoji = new string('汉', 84) + "\U0001F30D";
        var sanitizedEmoji = OutputNaming.SanitizeSegment(cjk84Emoji, "fallback", maxLength: 100);
        Assert.Equal(new string('汉', 84), sanitizedEmoji);
        Assert.Equal(252, Encoding.UTF8.GetByteCount(sanitizedEmoji));
        Assert.False(char.IsHighSurrogate(sanitizedEmoji[^1]));

        // Reserved Windows device prefix must not push a 255-byte segment to 256 bytes.
        var device255 = "CON." + new string('汉', 83) + "ab"; // 4 + 249 + 2 = 255 B
        var sanitizedDevice = OutputNaming.SanitizeSegment(device255, "fallback", maxLength: 120);
        Assert.StartsWith("_CON.", sanitizedDevice, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(sanitizedDevice) <= 255);

        // FormatFolderName with > 255 UTF-8 bytes output stays <= 255 UTF-8 bytes.
        var folder = OutputNaming.FormatFolderName(
            "{title}-{title}", 945, 620, 123, new string('汉', 60), DateTimeOffset.UnixEpoch, maxLength: 120);
        Assert.True(Encoding.UTF8.GetByteCount(folder) <= 255);
    }

    [Fact]
    public void SanitizeSegment_MaxLengthSliceNeverSplitsUtf16SurrogatePair()
    {
        // "a" + 50x U+1F30D has UTF-16 length 101 and UTF-8 length 201 (<= 255),
        // so the maxLength=100 slice hits right between the 50th emoji's high and low surrogates.
        var input = "a" + string.Concat(Enumerable.Repeat("\U0001F30D", 50));
        Assert.Equal(101, input.Length);
        Assert.Equal(201, Encoding.UTF8.GetByteCount(input));

        var sanitized = OutputNaming.SanitizeSegment(input, "fallback", maxLength: 100);
        var expected = "a" + string.Concat(Enumerable.Repeat("\U0001F30D", 49));
        Assert.Equal(expected, sanitized);
        Assert.Equal(99, sanitized.Length);
        Assert.False(char.IsHighSurrogate(sanitized[^1]));

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        Assert.Equal(sanitized, strictUtf8.GetString(strictUtf8.GetBytes(sanitized)));

        // FormatFolderName truncates {title} at maxLength=64; "a" + 32x U+1F30D (len 65) must not split.
        var folderTitle = "a" + string.Concat(Enumerable.Repeat("\U0001F30D", 32));
        var folder = OutputNaming.FormatFolderName("{title}", 945, 620, 123, folderTitle, DateTimeOffset.UnixEpoch);
        Assert.Equal("a" + string.Concat(Enumerable.Repeat("\U0001F30D", 31)), folder);
        Assert.Equal(folder, strictUtf8.GetString(strictUtf8.GetBytes(folder)));

        // A single surrogate pair truncated at maxLength=1 cleanly falls back.
        Assert.Equal("fallback", OutputNaming.SanitizeSegment("\U0001F30D", "fallback", maxLength: 1));
    }
}
