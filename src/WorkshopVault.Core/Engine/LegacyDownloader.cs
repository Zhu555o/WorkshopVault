using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace WorkshopVault.Core.Engine;

/// <summary>Downloads non-depot UGC with resource-bound If-Range resume and same-directory publication.</summary>
public static class LegacyDownloader
{
    private const int MaxRedirects = 5;
    private const int MaxSubRangeRequests = 128;
    private const int MetadataVersion = 3;
    private const int MaxMetadataBytes = 4096;
    private const int MaxControlSuffixUtf8Bytes = 5; // ".meta" and ".lock"

    private static readonly JsonSerializerOptions MetadataJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record PartialMetadata(int Version, ulong PublishedFileId,
        string OriginalUrlSha256, string EffectiveUrlSha256, string Validator,
        long? ExpectedTotalLength, long PartialLength, string PartialSha256);

    private sealed record Representation(string EffectiveUrlSha256, RangeConditionHeaderValue Validator, long? Total);
    private sealed record ByteRange(long Total, long? First = null, long? Last = null);

    public static Task<(string FilePath, long BytesDownloaded, long BytesReused, long ElapsedMs)> DownloadAsync(
        HttpClient httpClient, ulong publishedFileId, string fileUrl, string destinationDirectory,
        string? suggestedFileName, ulong maxBytes, bool resume, bool allowHttpForTesting = false,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default,
        DateTimeOffset? fallbackLastModifiedUtc = null, bool preserveTimestamps = true) =>
        DownloadCoreAsync(httpClient, publishedFileId, fileUrl, destinationDirectory, suggestedFileName,
            maxBytes, resume, openLock: null, allowHttpForTesting, progress, ct,
            fallbackLastModifiedUtc, preserveTimestamps);

    internal static async Task<(string FilePath, long BytesDownloaded, long BytesReused, long ElapsedMs)> DownloadCoreAsync(
        HttpClient httpClient,
        ulong publishedFileId,
        string fileUrl,
        string destinationDirectory,
        string? suggestedFileName,
        ulong maxBytes,
        bool resume,
        Func<FileStream>? openLock,
        bool allowHttpForTesting = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default,
        DateTimeOffset? fallbackLastModifiedUtc = null,
        bool preserveTimestamps = true)
    {
        var result = await DownloadInternalAsync(
            httpClient, publishedFileId, fileUrl, destinationDirectory, suggestedFileName,
            maxBytes, resume, openLock, allowHttpForTesting, progress, ct,
            fallbackLastModifiedUtc, preserveTimestamps).ConfigureAwait(false);
        return (result.FilePath, result.BytesDownloaded, result.BytesReused, result.ElapsedMs);
    }

    internal static async Task<(string FilePath, long BytesDownloaded, long BytesReused, long ElapsedMs, DateTimeOffset? AppliedLastModifiedUtc)> DownloadInternalAsync(
        HttpClient httpClient,
        ulong publishedFileId,
        string fileUrl,
        string destinationDirectory,
        string? suggestedFileName,
        ulong maxBytes,
        bool resume,
        Func<FileStream>? openLock,
        bool allowHttpForTesting = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default,
        DateTimeOffset? fallbackLastModifiedUtc = null,
        bool preserveTimestamps = true)
    {
        if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
            throw new WorkshopException(WorkshopErrorKind.LegacyNoUrl, "Legacy item has an invalid download URL.", publishedFileId: publishedFileId);
        if (!IsAllowedScheme(uri, allowHttpForTesting))
            throw NetworkError("Refusing non-HTTPS legacy Workshop download URL.");

        var fileName = ResolveFileName(suggestedFileName, uri, publishedFileId);
        var partial = BuildPartialFileName(publishedFileId, fileName);
        var stage = resume ? partial : $".wv-legacy-{publishedFileId}-{Guid.NewGuid():N}.tmp";
        var meta = partial + ".meta";
        var lockFile = partial + ".lock";
        var originalHash = UrlDigest(uri);
        var timer = Stopwatch.StartNew();
        long lastReport = -1, reused = 0, position = 0;
        DateTimeOffset? appliedLastModifiedUtc = null;

        WorkshopException NetworkError(string message) =>
            new(WorkshopErrorKind.NetworkError, message, publishedFileId: publishedFileId);

        void Report(long? total, bool complete)
        {
            var elapsed = timer.ElapsedMilliseconds;
            if (progress == null || (!complete && lastReport >= 0 && elapsed - lastReport < 200)) return;
            progress.Report(new DownloadProgress(publishedFileId, Phase: "legacy-download",
                BytesDownloaded: position - reused, TotalBytes: total ?? 0, BytesReused: reused,
                BytesRepeated: 0, ChunksCompleted: complete ? 1 : 0, TotalChunks: complete ? 1 : 0,
                ElapsedMs: elapsed, Retries: 0, Switches: 0, ConnectMs: null, CurrentFile: fileName));
            lastReport = elapsed;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            using var directory = DownloadDirectory.Open(destinationDirectory);
            directory.CheckFile(lockFile);
            using var lease = resume ? await directory.LockAsync(lockFile, openLock, ct).ConfigureAwait(false) : null;
            directory.CheckFile(fileName);
            directory.CheckFile(partial);
            directory.CheckFile(meta);

            using var local = directory.OpenFile(stage, resume ? FileMode.OpenOrCreate : FileMode.CreateNew, publishable: true);
            using var digest = resume ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var buffer = new byte[65536];
            var published = false;
            var dirty = false;
            Representation? current = null;
            DateTimeOffset? responseLastModified = null;

            void Invalidate()
            {
                dirty = false;
                current = null;
                responseLastModified = null;
                if (resume) directory.Delete(meta);
            }

            void CheckSize(long length)
            {
                if (length >= 0 && (ulong)length <= maxBytes) return;
                Invalidate();
                throw new WorkshopException(WorkshopErrorKind.InvalidManifest,
                    $"Legacy item exceeds configured limit ({maxBytes} bytes).", publishedFileId: publishedFileId);
            }

            try
            {
                if (resume)
                {
                    current = await ReadCheckpointAsync(directory, meta, publishedFileId, originalHash,
                        local, digest!, buffer, maxBytes, ct).ConfigureAwait(false);
                    if (current == null) Invalidate();
                    else reused = position = local.Position;
                }

                for (var request = 0; ; request++)
                {
                    if (request >= MaxSubRangeRequests)
                        throw NetworkError("Legacy download exceeded the range continuation limit.");

                    var (message, effectiveHash, ranged) = await SendWithSafeRedirectsAsync(httpClient, uri,
                        position, current, allowHttpForTesting, publishedFileId, ct).ConfigureAwait(false);
                    using var response = message;
                    var headers = response.Content.Headers;
                    long? total, end;
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        total = end = headers.ContentLength;
                        if (total.HasValue) CheckSize(total.Value);
                        Invalidate(); // Never change a byte until the old binding is gone.
                        responseLastModified = TryGetValidLastModified(headers);
                        local.SetLength(0);
                        local.Position = position = reused = 0;
                        if (resume && ExtractValidator(response) is { } validator)
                        {
                            digest!.GetHashAndReset();
                            current = new Representation(effectiveHash, validator, total);
                        }
                    }
                    else if (ranged && current != null && response.StatusCode is
                             HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        ByteRange? range = null;
                        if (headers.NonValidated.TryGetValues("Content-Range", out var values))
                        {
                            if (values.Count != 1)
                                throw NetworkError("Duplicate legacy Content-Range.");
                            range = ParseContentRange(values.First(), response.StatusCode)
                                ?? throw NetworkError("Invalid legacy Content-Range.");
                        }
                        if (range == null || !current.Validator.Equals(ExtractValidator(response)))
                        {
                            // One clean retry. With no checkpoint the next request cannot be ranged.
                            Invalidate();
                            continue;
                        }

                        var length = range.Total;
                        CheckSize(length);
                        if (current.Total is { } known && known != length)
                            throw NetworkError("Inconsistent legacy Content-Range total.");
                        total = length;

                        if (TryGetValidLastModified(headers) is { } rangeLastModified)
                            responseLastModified = rangeLastModified;

                        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        {
                            if (length != position)
                                throw NetworkError("Invalid unsatisfied legacy byte range.");
                            break;
                        }

                        if (range.First != position || range.Last is not long to ||
                            headers.ContentLength is long count && count != to - position + 1)
                            throw NetworkError("Invalid legacy partial response interval.");

                        end = to + 1;
                        current = current with { Total = length };
                        if (!dirty) directory.Delete(meta);
                    }
                    else
                    {
                        throw WorkshopException.FromHttpStatus(response.StatusCode, "Legacy UGC download", publishedFileId);
                    }

                    if (local.Length != position)
                        throw new IOException("Legacy partial length changed before writing.");
                    dirty = true;
                    await using var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    int read;
                    while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                    {
                        if (position > long.MaxValue - read || end.HasValue && read > end - position)
                        {
                            Invalidate();
                            throw NetworkError("Legacy response exceeded its declared length.");
                        }
                        CheckSize(position + read);
                        await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        if (current != null) digest!.AppendData(buffer, 0, read);
                        position += read;
                        Report(total, complete: false);
                    }
                    if (end.HasValue && position != end)
                        throw NetworkError("Legacy response was truncated.");
                    if (total == null || position == total) break;
                }

                ct.ThrowIfCancellationRequested();
                var effectiveLastModified = ResolveLegacyTimestamp(preserveTimestamps, responseLastModified, fallbackLastModifiedUtc);
                Invalidate();
                directory.Publish(local, stage, fileName, position, effectiveLastModified);
                appliedLastModifiedUtc = effectiveLastModified;
                published = true;
            }
            catch
            {
                // Only interrupted, validator-backed transfers need a checkpoint. A torn write
                // or an out-of-band edit cannot be reused with a different length or digest.
                if (dirty && current != null && position > 0 && local.Length == position)
                {
                    var checkpoint = new PartialMetadata(MetadataVersion, publishedFileId, originalHash,
                        current.EffectiveUrlSha256, current.Validator.ToString(), current.Total,
                        position, Convert.ToHexString(digest!.GetCurrentHash()));
                    directory.WriteCheckpoint(meta, checkpoint);
                }
                throw;
            }
            finally
            {
                if (!resume && !published)
                {
                    local.Dispose();
                    directory.Delete(stage);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "Legacy download file operation failed.", ex,
                publishedFileId: publishedFileId);
        }

        Report(position, complete: true);
        return (Path.Combine(destinationDirectory, fileName), position - reused, reused, timer.ElapsedMilliseconds, appliedLastModifiedUtc);
    }

    private static DateTimeOffset? TryGetValidLastModified(HttpContentHeaders headers)
    {
        // Read NonValidated rather than typed headers.LastModified so we never mutate the raw header
        // representation before ExtractValidator checks strict RFC 9110 HTTP-date formatting.
        var raw = SingleHeader(headers, "Last-Modified");
        return TryParseStrictHttpDate(raw, out var lm) && lm > DateTimeOffset.UnixEpoch
            ? lm.ToUniversalTime()
            : null;
    }

    internal static DateTimeOffset? ResolveLegacyTimestamp(
        bool preserveTimestamps,
        DateTimeOffset? responseLastModifiedUtc,
        DateTimeOffset? fallbackLastModifiedUtc)
    {
        if (!preserveTimestamps)
            return null;
        if (responseLastModifiedUtc is { } resp && resp > DateTimeOffset.UnixEpoch)
            return resp.ToUniversalTime();
        if (fallbackLastModifiedUtc is { } fallback && fallback > DateTimeOffset.UnixEpoch)
            return fallback.ToUniversalTime();
        return null;
    }

    private static string UrlDigest(Uri uri) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.GetLeftPart(UriPartial.Query))));

    private static bool IsAllowedScheme(Uri uri, bool allowHttpForTesting) =>
        uri.Scheme == Uri.UriSchemeHttps || allowHttpForTesting && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;

    private static async Task<(HttpResponseMessage Response, string EffectiveHash, bool Ranged)> SendWithSafeRedirectsAsync(
        HttpClient client, Uri uri, long position, Representation? saved, bool allowHttpForTesting,
        ulong publishedFileId, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var hash = UrlDigest(uri);
            if (saved != null && saved.EffectiveUrlSha256 == hash)
            {
                request.Headers.Range = new RangeHeaderValue(position, null);
                request.Headers.IfRange = saved.Validator;
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } actual && UrlDigest(actual) != hash)
            {
                response.Dispose();
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy downloads require manual redirects.",
                    publishedFileId: publishedFileId);
            }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return (response, hash, request.Headers.Range != null);

            var location = response.Headers.Location;
            response.Dispose();
            if (location == null || !Uri.TryCreate(uri, location, out var next) ||
                !IsAllowedScheme(next, allowHttpForTesting) || uri.Scheme == Uri.UriSchemeHttps && next.Scheme != uri.Scheme)
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Unsafe or missing legacy redirect target.",
                    publishedFileId: publishedFileId);
            uri = next;
        }
        throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy download exceeded the redirect limit.",
            publishedFileId: publishedFileId);
    }

    // RFC 9110 §14.4. The typed header parser tolerates whitespace inside the range.
    private static ByteRange? ParseContentRange(ReadOnlySpan<char> raw, HttpStatusCode status)
    {
        static bool Number(ReadOnlySpan<char> digits, out long value) =>
            long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            !digits.ContainsAnyExceptInRange('0', '9');

        if (raw.Length < 6 || !Ascii.EqualsIgnoreCase(raw[..6], "bytes ")) return null;
        var spec = raw[6..];
        var slash = spec.IndexOf('/');
        if (slash < 0 || !Number(spec[(slash + 1)..], out var total)) return null;
        var interval = spec[..slash];
        if (status == HttpStatusCode.RequestedRangeNotSatisfiable)
            return interval.SequenceEqual("*") ? new ByteRange(total) : null;

        var dash = interval.IndexOf('-');
        return dash > 0 && Number(interval[..dash], out var first) && Number(interval[(dash + 1)..], out var last)
            && first <= last && last < total ? new ByteRange(total, first, last) : null;
    }

    private static string? SingleHeader(HttpHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 ? values.First() : null;

    private static RangeConditionHeaderValue? StrongTag(string? text)
    {
        if (!EntityTagHeaderValue.TryParse(text, out var tag) || tag.IsWeak || tag.Tag == "*") return null;
        // If-Range must round-trip through SocketsHttpHandler's ASCII request headers.
        foreach (var c in tag.Tag.AsSpan(1, tag.Tag.Length - 2))
            if (c is < '!' or '"' or > '~') return null;
        return new RangeConditionHeaderValue(tag);
    }

    private static RangeConditionHeaderValue? ExtractValidator(HttpResponseMessage response)
    {
        if (response.Headers.NonValidated.Contains("ETag"))
            return StrongTag(SingleHeader(response.Headers, "ETag"));

        return TryParseStrictHttpDate(SingleHeader(response.Content.Headers, "Last-Modified"), out var modified) &&
               TryParseStrictHttpDate(SingleHeader(response.Headers, "Date"), out var date) &&
               date - modified >= TimeSpan.FromSeconds(1)
            ? new RangeConditionHeaderValue(modified) : null;
    }

    private static readonly (string Format, int? Length)[] HttpDateFormats =
    [
        ("ddd, dd MMM yyyy HH:mm:ss 'GMT'", 29),
        ("dddd, dd-MMM-yy HH:mm:ss 'GMT'", null),
        ("ddd MMM  d HH:mm:ss yyyy", 24),
        ("ddd MMM dd HH:mm:ss yyyy", 24)
    ];

    internal static bool TryParseStrictHttpDate(string? value, out DateTimeOffset utcDate)
    {
        var raw = value?.Trim(' ', '\t');
        foreach (var (format, length) in HttpDateFormats)
        {
            if (length != null && length != raw?.Length) continue;
            if (DateTimeOffset.TryParseExact(raw, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utcDate) &&
                utcDate.ToString(format, CultureInfo.InvariantCulture) == raw)
                return true;
        }
        utcDate = default;
        return false;
    }

    private static async Task<Representation?> ReadCheckpointAsync(DownloadDirectory directory, string name, ulong id,
        string originalHash, FileStream partial, IncrementalHash digest, byte[] buffer, ulong maxBytes, CancellationToken ct)
    {
        var size = partial.Length;
        if (size <= 0 || (ulong)size > maxBytes || !directory.CheckFile(name)) return null;

        PartialMetadata? meta;
        using (var file = directory.OpenFile(name, FileMode.Open))
        {
            if (file.Length is <= 0 or > MaxMetadataBytes) return null;
            var json = new byte[file.Length];
            file.ReadExactly(json);
            try { meta = JsonSerializer.Deserialize<PartialMetadata>(json, MetadataJson); }
            catch (JsonException) { return null; }
        }

        if (meta == null || meta.Version != MetadataVersion || meta.PublishedFileId != id ||
            meta.OriginalUrlSha256 != originalHash || meta.EffectiveUrlSha256.Length != 64 ||
            !meta.EffectiveUrlSha256.All(Uri.IsHexDigit) || size != meta.PartialLength ||
            meta.ExpectedTotalLength is long total && (size > total || (ulong)total > maxBytes))
            return null;

        var validator = StrongTag(meta.Validator);
        if (validator == null && TryParseStrictHttpDate(meta.Validator, out var modified))
            validator = new RangeConditionHeaderValue(modified);
        if (validator == null) return null;

        while (partial.Position < size)
        {
            var read = await partial.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return null;
            digest.AppendData(buffer, 0, read);
        }
        return partial.Position == size && Convert.ToHexString(digest.GetCurrentHash()) == meta.PartialSha256
            ? new Representation(meta.EffectiveUrlSha256, validator, meta.ExpectedTotalLength) : null;
    }

    internal static string BuildPartialFileName(ulong publishedFileId, string fileName)
    {
        var natural = $".wv-legacy-{publishedFileId}-{fileName}.partial";
        if (Encoding.UTF8.GetByteCount(natural) + MaxControlSuffixUtf8Bytes <= OutputNaming.MaxSegmentUtf8Bytes)
            return natural;

        // Distinct "-h-" namespace prevents collisions with natural names while bounding
        // .partial / .partial.meta / .partial.lock well below the 255 UTF-8 byte ext4 limit.
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)));
        return $".wv-legacy-h-{publishedFileId}-{digest}.partial";
    }

    internal static string ResolveFileName(string? suggested, Uri uri, ulong publishedFileId)
    {
        var candidate = suggested;
        if (!string.IsNullOrWhiteSpace(candidate))
            candidate = Path.GetFileName(candidate.Replace('\\', '/'));

        if (string.IsNullOrWhiteSpace(candidate))
        {
            var segment = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(segment))
                candidate = Uri.UnescapeDataString(segment);
        }

        var fallback = $"item-{publishedFileId}.bin";
        var name = OutputNaming.SanitizeSegment(candidate, fallback, maxLength: 100);
        return OutputNaming.IsReservedInternalFileName(name) ? fallback : name;
    }

    private static readonly (string Alias, string Target)[] AndroidSystemAliases =
    [
        ("/data/data", "/data/user/0"),
        ("/sdcard", "/storage/emulated/0")
    ];

    internal static string CanonicalizePlatformPath(
        string fullPath,
        bool isMacOs,
        bool isAndroid,
        Func<string, string?>? readLinkTarget = null)
    {
        if (isMacOs)
        {
            foreach (var alias in new[] { "/var", "/tmp", "/etc" })
            {
                if ((fullPath == alias || fullPath.StartsWith(alias + "/", StringComparison.Ordinal)) &&
                    (readLinkTarget != null ? readLinkTarget(alias) : new DirectoryInfo(alias).LinkTarget) is { } target &&
                    (target == "private" + alias || target == "/private" + alias))
                    return "/private" + fullPath;
            }
        }
        else if (isAndroid)
        {
            foreach (var (alias, target) in AndroidSystemAliases)
            {
                if (fullPath == alias)
                    return target;
                if (fullPath.StartsWith(alias + "/", StringComparison.Ordinal))
                    return target + fullPath[alias.Length..];
            }
        }

        return fullPath;
    }

    internal static int GetUnixBaseOpenFlags(bool isMacOs, Architecture architecture, bool is64BitProcess)
    {
        if (isMacOs)
            return 0x1000000 | 4 | 0x100; // O_CLOEXEC | O_NONBLOCK | O_NOFOLLOW

        var armFlags = architecture is Architecture.Arm or Architecture.Arm64 or Architecture.Ppc64le;
        var oNoFollow = armFlags ? 0x8000 : 0x20000;
        var oLargeFile = is64BitProcess ? 0 : (armFlags ? 0x20000 : 0x8000);
        return 0x80000 | 0x800 | oNoFollow | oLargeFile;
    }

    internal static int GetUnixDirectoryOpenFlags(bool isMacOs, Architecture architecture, bool is64BitProcess, bool useOPath)
    {
        var baseFlags = GetUnixBaseOpenFlags(isMacOs, architecture, is64BitProcess);
        if (isMacOs)
            return baseFlags | 0x100000; // O_DIRECTORY

        var armFlags = architecture is Architecture.Arm or Architecture.Arm64 or Architecture.Ppc64le;
        var oDirectory = armFlags ? 0x4000 : 0x10000;
        const int oPath = 0x200000;
        return baseFlags | oDirectory | (useOPath ? oPath : 0);
    }

    internal static bool AreBoundFdPathsMatching(string? parentFdTarget, string? fileFdTarget, string leaf)
    {
        if (string.IsNullOrEmpty(parentFdTarget) || string.IsNullOrEmpty(fileFdTarget) || string.IsNullOrEmpty(leaf))
            return false;
        if (leaf.IndexOfAny(['/', '\\', '\0']) >= 0 || leaf is "." or "..")
            return false;
        if (!parentFdTarget.StartsWith('/') || !fileFdTarget.StartsWith('/'))
            return false;
        if (parentFdTarget.EndsWith(" (deleted)", StringComparison.Ordinal) ||
            fileFdTarget.EndsWith(" (deleted)", StringComparison.Ordinal))
            return false;

        var normalizedParent = parentFdTarget.Length > 1
            ? parentFdTarget.TrimEnd('/')
            : parentFdTarget;
        if (normalizedParent.Length == 0)
            normalizedParent = "/";

        var expected = normalizedParent == "/"
            ? "/" + leaf
            : normalizedParent + "/" + leaf;
        return string.Equals(fileFdTarget, expected, StringComparison.Ordinal);
    }

    internal static List<THandle> OpenUnixDirectoryChain<THandle>(
        string fullPath,
        bool isAndroid,
        Func<THandle?, string, bool, (THandle? Handle, int Error)> openDirectory,
        Action<THandle> disposeHandle)
        where THandle : class
    {
        const int eperm = 1;
        const int eacces = 13;

        var normalized = fullPath.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
            throw new IOException("Expected an absolute Unix download directory path.");

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var anchorCount = 0;

        while (true)
        {
            var handles = new List<THandle>(parts.Length - anchorCount + 1);
            try
            {
                var anchorPath = anchorCount == 0
                    ? "/"
                    : "/" + string.Join('/', parts, 0, anchorCount);
                var anchorIsIntermediate = anchorCount < parts.Length;
                var (anchorHandle, anchorError) = openDirectory(null, anchorPath, anchorIsIntermediate);
                if (anchorHandle == null)
                {
                    if (isAndroid && anchorCount < parts.Length && anchorError is eacces or eperm)
                    {
                        anchorCount++;
                        continue;
                    }
                    throw new IOException($"Legacy download file operation failed (OS error {anchorError}).");
                }

                handles.Add(anchorHandle);
                var blockedAt = -1;
                for (var i = anchorCount; i < parts.Length; i++)
                {
                    var isIntermediate = i < parts.Length - 1;
                    var (childHandle, childError) = openDirectory(handles[^1], parts[i], isIntermediate);
                    if (childHandle == null)
                    {
                        if (isAndroid && isIntermediate && childError is eacces or eperm)
                        {
                            blockedAt = i;
                            break;
                        }
                        throw new IOException($"Legacy download file operation failed (OS error {childError}).");
                    }
                    handles.Add(childHandle);
                }

                if (blockedAt >= 0)
                {
                    for (var j = handles.Count - 1; j >= 0; j--) disposeHandle(handles[j]);
                    anchorCount = blockedAt + 1;
                    continue;
                }

                return handles;
            }
            catch
            {
                for (var j = handles.Count - 1; j >= 0; j--) disposeHandle(handles[j]);
                throw;
            }
        }
    }

    // Keep the directory and staging file open for the entire attempt. On Windows pin
    // each ancestor against rename. On Unix resolve one component at a time with openat.
    private sealed class DownloadDirectory(string path) : IDisposable
    {
        private readonly List<SafeFileHandle> _parents = [];
        private SafeFileHandle Parent => _parents[^1];
        private string Full(string leaf) => Path.Combine(path, leaf);

        public static DownloadDirectory Open(string destination)
        {
            if (string.IsNullOrWhiteSpace(destination)) throw new IOException("Missing download directory.");
            var full = CanonicalizePlatformPath(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)),
                OperatingSystem.IsMacOS(),
                OperatingSystem.IsAndroid());
            var dir = new DownloadDirectory(full);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var root = Path.GetPathRoot(full)!;
                    var current = root;
                    dir._parents.Add(Windows.OpenDirectory(root));

                    foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                    {
                        current = Path.Combine(current, part);
                        if (!Directory.Exists(current)) Directory.CreateDirectory(current);
                        dir._parents.Add(Windows.OpenDirectory(current));
                    }
                }
                else
                {
                    var handles = OpenUnixDirectoryChain<SafeFileHandle>(
                        full,
                        OperatingSystem.IsAndroid(),
                        static (parent, name, useOPath) => Unix.TryOpenDirectory(parent, name, useOPath),
                        static handle => handle.Dispose());
                    dir._parents.AddRange(handles);
                }
                return dir;
            }
            catch
            {
                dir.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (var i = _parents.Count - 1; i >= 0; i--) _parents[i].Dispose();
        }

        public bool CheckFile(string leaf)
        {
            try
            {
                if ((File.GetAttributes(Full(leaf)) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Refusing a directory or link at a legacy download file path.");
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        public FileStream OpenFile(string leaf, FileMode mode, bool publishable = false)
        {
            var handle = OperatingSystem.IsWindows()
                ? Windows.OpenFile(Full(leaf), mode, publishable)
                : Unix.OpenFile(Parent, leaf, mode);
            try
            {
                if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Invalid legacy download file handle.");
                var stream = new FileStream(handle, mode == FileMode.Open ? FileAccess.Read : FileAccess.ReadWrite, 1);
                if (!stream.CanSeek)
                {
                    stream.Dispose();
                    throw new IOException("Legacy download files must be seekable.");
                }
                return stream;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        // Never unlink the lock: a waiter must not acquire a retired inode. Allow a
        // short grace period for Windows delete-pending and bound sharing waits too.
        public async Task<FileStream> LockAsync(string leaf, Func<FileStream>? openLock, CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { return openLock == null ? OpenFile(leaf, FileMode.OpenOrCreate) : openLock(); }
                catch (IOException ex) when (ex.HResult == SharingViolation && attempt < 100 ||
                                             ex.HResult == Windows.AccessDenied && attempt < 3)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }

        public void Delete(string leaf)
        {
            if (!CheckFile(leaf)) return;
            if (OperatingSystem.IsWindows()) File.Delete(Full(leaf));
            else
            {
                // An exclusive flock also catches cooperating readers on filesystems
                // where an open descriptor alone would not prevent unlink.
                using var held = OpenFile(leaf, FileMode.Open);
                Unix.VerifyBinding(Parent, held.SafeFileHandle, Full(leaf), leaf);
                if (Unix.UnlinkAt(Parent, leaf, 0) != 0) throw NativeError();
            }
            if (CheckFile(leaf)) throw new IOException("Legacy download file could not be removed.");
        }

        public void WriteCheckpoint(string leaf, PartialMetadata checkpoint)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint, MetadataJson);
            if (bytes.Length > MaxMetadataBytes) return;
            try
            {
                using var stream = OpenFile(leaf, FileMode.CreateNew);
                stream.Write(bytes);
                stream.Flush();
            }
            catch
            {
                Delete(leaf);
                throw;
            }
        }

        public void Publish(FileStream stream, string stage, string destination, long expectedLength, DateTimeOffset? lastWriteTimeUtc = null)
        {
            stream.Flush();
            CheckFile(destination);
            if (!OperatingSystem.IsWindows())
            {
                if (!CheckFile(stage)) throw new IOException("Missing legacy staging file.");
                Unix.VerifyBinding(Parent, stream.SafeFileHandle, Full(stage), stage);
            }
            if (stream.Length != expectedLength) throw new IOException("Legacy file length changed before publication.");
            if (lastWriteTimeUtc is { } ts && ts > DateTimeOffset.UnixEpoch)
                FileMaterializer.TrySetFileLastWriteTimeUtc(stream.SafeFileHandle, ts);
            if (OperatingSystem.IsWindows()) Windows.Rename(stream.SafeFileHandle, Full(destination));
            else
            {
                if (Unix.RenameAt(Parent, stage, Parent, destination) != 0) throw NativeError();
                Unix.Unlock(stream.SafeFileHandle);
            }
        }
    }

    private static IOException NativeError() =>
        new($"Legacy download file operation failed (OS error {Marshal.GetLastPInvokeError()}).");

    private const int SharingViolation = unchecked((int)0x80070020);

    private static class Windows
    {
        public const int AccessDenied = unchecked((int)0x80070005);
        private const int OpenReparsePoint = 0x00200000;
        private const int BackupSemantics = 0x02000000;
        private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x10000;

        public static SafeFileHandle OpenDirectory(string path)
        {
            // Attribute-only opens do not enforce the deny-delete share mode against renames.
            const uint listAndReadAttributes = 0x81; // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES
            var handle = Open(path, listAndReadAttributes, FileShare.ReadWrite, FileMode.Open, BackupSemantics);
            try
            {
                if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException("Refusing a reparse point or non-directory in the download path.");
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        public static SafeFileHandle OpenFile(string path, FileMode mode, bool publishable) =>
            mode == FileMode.Open
                ? Open(path, GenericRead, FileShare.Read, mode)
                : Open(path, GenericRead | GenericWrite | (publishable ? Delete : 0), FileShare.None, mode);

        private static SafeFileHandle Open(string path, uint access, FileShare share, FileMode mode, int flags = 0)
        {
            var handle = CreateFileW(path, access, share, 0, mode, OpenReparsePoint | flags, 0);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"Cannot open legacy download path (Win32 error {error}).", unchecked((int)0x80070000) | error);
        }

        public static void Rename(SafeFileHandle handle, string destination)
        {
            // FILE_RENAME_INFO: replace flag, aligned null root HANDLE, byte count, UTF-16 name.
            const int FileRenameInfo = 3;
            var lengthOffset = IntPtr.Size * 2;
            var nameOffset = lengthOffset + sizeof(int);
            var info = new byte[nameOffset + Encoding.Unicode.GetByteCount(destination) + sizeof(char)];
            info[0] = 1;
            var length = Encoding.Unicode.GetBytes(destination, info.AsSpan(nameOffset));
            BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), length);
            if (!SetFileInformationByHandle(handle, FileRenameInfo, info, info.Length)) throw NativeError();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            nint security, FileMode creation, int flags, nint template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, byte[] info, int length);
    }

    private static class Unix
    {
        private static bool Mac => OperatingSystem.IsMacOS();
        private static int Flags => GetUnixBaseOpenFlags(Mac, RuntimeInformation.ProcessArchitecture, Environment.Is64BitProcess);

        public static (SafeFileHandle? Handle, int Error) TryOpenDirectory(SafeFileHandle? parent, string part, bool useOPath)
        {
            var flags = GetUnixDirectoryOpenFlags(Mac, RuntimeInformation.ProcessArchitecture, Environment.Is64BitProcess, useOPath);
            var fd = OpenAt(parent, part, flags, 0);
            if (fd < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2 && parent != null) // ENOENT
                {
                    if (MkdirAt(parent, part, 0x1ff) != 0)
                    {
                        var mkdirError = Marshal.GetLastPInvokeError();
                        if (mkdirError != 17) // EEXIST
                            return (null, mkdirError);
                    }
                    fd = OpenAt(parent, part, flags, 0);
                    if (fd < 0)
                        return (null, Marshal.GetLastPInvokeError());
                }
                else
                {
                    return (null, error);
                }
            }
            return (new SafeFileHandle(fd, ownsHandle: true), 0);
        }

        public static SafeFileHandle OpenFile(SafeFileHandle parent, string leaf, FileMode mode)
        {
            var flags = Flags;
            if (mode != FileMode.Open) flags |= 2 | (Mac ? 0x200 : 0x40); // O_RDWR | O_CREAT
            if (mode == FileMode.CreateNew) flags |= Mac ? 0x800 : 0x80; // O_EXCL
            var fd = OpenAt(parent, leaf, flags, 0x180); // 0600
            if (fd < 0) throw NativeError();
            var handle = new SafeFileHandle(fd, ownsHandle: true);
            if (Flock(handle, 2 | 4) == 0) return handle; // LOCK_EX | LOCK_NB
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error == (Mac ? 35 : 11)) throw new IOException("Legacy file is busy.", SharingViolation);
            throw new IOException($"Cannot lock legacy file (errno {error}).");
        }

        public static void Unlock(SafeFileHandle handle)
        {
            // LOCK_UN = 8 on Linux, macOS, and Android. Explicitly unlocking the shared kernel
            // open-file description immediately prevents a concurrent fork() in another thread
            // from keeping LOCK_EX held past close(fd) until the child calls execve().
            _ = Flock(handle, 8);
        }

        // A descriptor-relative rename still names its source. Detect a moved/replaced
        // stage before renameat. The final check and rename are not a single Unix syscall.
        public static void VerifyBinding(SafeFileHandle parent, SafeFileHandle handle, string expected, string leaf)
        {
            var fd = handle.DangerousGetHandle();
            if (Mac)
            {
                var path = new byte[1024];
                const int GetPath = 50; // F_GETPATH
                var rc = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? FcntlArm64(fd, GetPath, 0, 0, 0, 0, 0, 0, path) : Fcntl(fd, GetPath, path);
                GC.KeepAlive(handle);
                if (rc != 0) throw NativeError();
                var length = Array.IndexOf(path, (byte)0);
                if (length < 1) throw new IOException("Could not resolve the legacy download handle.");
                var actual = Encoding.UTF8.GetString(path, 0, length).Normalize();
                if (!string.Equals(expected.Normalize(), actual, StringComparison.Ordinal))
                    throw new IOException("Legacy download file was moved or replaced.");
                return;
            }

            var parentFd = parent.DangerousGetHandle();
            var parentActual = new DirectoryInfo($"/proc/self/fd/{parentFd}").LinkTarget;
            var fileActual = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
            GC.KeepAlive(parent);
            GC.KeepAlive(handle);
            if (!AreBoundFdPathsMatching(parentActual, fileActual, leaf))
                throw new IOException("Legacy download file was moved or replaced.");
        }

        private static int OpenAt(SafeFileHandle? parent, string name, int flags, int mode)
        {
            var fd = parent?.DangerousGetHandle() ?? -1; // absolute root ignores dirfd
            var result = Mac && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? OpenAtArm64(fd, name, flags, 0, 0, 0, 0, 0, mode) : OpenAtNative(fd, name, flags, mode);
            GC.KeepAlive(parent);
            return result;
        }

        // Darwin arm64 puts variadic arguments on the stack after the eight argument registers.
        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int OpenAtArm64(nint parent, string name, int flags, nint a, nint b, nint c, nint d, nint e, int mode);
        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int OpenAtNative(nint parent, string name, int flags, int mode);
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int FcntlArm64(nint fd, int command, nint a, nint b, nint c, nint d, nint e, nint f, [Out] byte[] path);
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int Fcntl(nint fd, int command, [Out] byte[] path);
        [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        private static extern int MkdirAt(SafeFileHandle parent, string name, int mode);
        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(SafeFileHandle handle, int operation);
        [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
        public static extern int UnlinkAt(SafeFileHandle parent, string name, int flags);
        [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
        public static extern int RenameAt(SafeFileHandle source, string name, SafeFileHandle target, string destination);
    }
}
