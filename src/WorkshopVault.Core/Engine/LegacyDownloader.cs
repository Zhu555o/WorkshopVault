using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// Downloads legacy non-depot Workshop UGC items (where <c>hcontent_file == 0</c> and
/// <c>file_url</c> is provided) with validator-guarded HTTP Range resume (<c>If-Range</c>),
/// 416 recovery, size limits, progress reporting, and atomic move into the destination directory.
/// </summary>
public static class LegacyDownloader
{
    private const int MaxRedirects = 5;

    public static async Task<(string FilePath, long BytesDownloaded, long BytesReused, long ElapsedMs)> DownloadAsync(
        HttpClient httpClient,
        ulong publishedFileId,
        string fileUrl,
        string destinationDirectory,
        string? suggestedFileName,
        ulong maxBytes,
        bool resume,
        bool allowHttpForTesting = false,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
            throw new WorkshopException(WorkshopErrorKind.LegacyNoUrl, "Legacy item has an invalid download URL.", publishedFileId: publishedFileId);

        if (!IsAllowedScheme(uri, allowHttpForTesting))
            throw new WorkshopException(WorkshopErrorKind.NetworkError, "Refusing non-HTTPS legacy Workshop download URL.", publishedFileId: publishedFileId);

        var fileName = SanitizeFileName(suggestedFileName, uri, publishedFileId);
        Directory.CreateDirectory(destinationDirectory);
        var finalPath = Path.Combine(destinationDirectory, fileName);
        var partialPath = Path.Combine(destinationDirectory, $".wv-legacy-{publishedFileId}-{fileName}.partial");
        var metaPath = partialPath + ".meta";
        var stopwatch = Stopwatch.StartNew();

        long existingBytes = 0;
        string? savedValidator = null;
        if (File.Exists(partialPath))
        {
            var info = new FileInfo(partialPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.IoError,
                    "Refusing to access a reparse-point partial download file.",
                    publishedFileId: publishedFileId);
            }

            if (resume && info.Length > 0 && (ulong)info.Length <= maxBytes)
            {
                existingBytes = info.Length;
                savedValidator = ReadValidator(metaPath);
            }
            else if (!resume)
            {
                TryDelete(partialPath);
                TryDelete(metaPath);
            }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await SendWithSafeRedirectsAsync(
                httpClient,
                uri,
                existingBytes,
                savedValidator,
                allowHttpForTesting,
                publishedFileId,
                ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
            {
                var remoteLength = response.Content.Headers.ContentRange?.Length;
                if (remoteLength.HasValue && remoteLength.Value == existingBytes)
                {
                    File.Move(partialPath, finalPath, overwrite: true);
                    TryDelete(metaPath);
                    ReportComplete(progress, publishedFileId, fileName, 0, existingBytes, existingBytes, stopwatch.ElapsedMilliseconds);
                    return (finalPath, 0, existingBytes, stopwatch.ElapsedMilliseconds);
                }

                // Partial file is stale/oversized: discard and retry once cleanly from byte 0.
                TryDelete(partialPath);
                TryDelete(metaPath);
                existingBytes = 0;
                savedValidator = null;
                if (attempt == 0) continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw WorkshopException.FromHttpStatus(response.StatusCode, "Legacy UGC download", publishedFileId: publishedFileId);
            }

            var isResuming = existingBytes > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (isResuming && response.Content.Headers.ContentRange?.From != existingBytes)
            {
                // Missing or mismatched Content-Range on 206: restart cleanly rather than splicing.
                TryDelete(partialPath);
                TryDelete(metaPath);
                existingBytes = 0;
                savedValidator = null;
                if (attempt == 0) continue;
                isResuming = false;
            }

            if (!isResuming) existingBytes = 0;

            var responseValidator = ExtractValidator(response);
            if (!string.IsNullOrEmpty(responseValidator))
                TryWriteValidator(metaPath, responseValidator);
            else if (!isResuming)
                TryDelete(metaPath);

            var contentLength = response.Content.Headers.ContentLength;
            long totalExpected = 0;
            if (contentLength.HasValue)
            {
                if (contentLength.Value < 0 || existingBytes > long.MaxValue - contentLength.Value)
                    throw new WorkshopException(
                        WorkshopErrorKind.InvalidManifest,
                        $"Legacy item size exceeds configured limit ({maxBytes} bytes).",
                        publishedFileId: publishedFileId);
                totalExpected = existingBytes + contentLength.Value;
            }
            if (totalExpected > 0 && (ulong)totalExpected > maxBytes)
                throw new WorkshopException(
                    WorkshopErrorKind.InvalidManifest,
                    $"Legacy item size ({totalExpected} bytes) exceeds configured limit ({maxBytes} bytes).",
                    publishedFileId: publishedFileId);

            long writtenThisRun = 0;
            long lastReportMs = -1;
            await using (var remote = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var local = new FileStream(
                partialPath,
                isResuming ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                var buffer = new byte[65536];
                while (true)
                {
                    var read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;

                    writtenThisRun += read;
                    if ((ulong)existingBytes + (ulong)writtenThisRun > maxBytes)
                        throw new WorkshopException(
                            WorkshopErrorKind.InvalidManifest,
                            $"Legacy download exceeded configured size limit ({maxBytes} bytes).",
                            publishedFileId: publishedFileId);

                    await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    var elapsed = stopwatch.ElapsedMilliseconds;
                    if (progress != null && (lastReportMs < 0 || elapsed - lastReportMs >= 200))
                    {
                        progress.Report(new DownloadProgress(
                            publishedFileId,
                            Phase: "legacy-download",
                            BytesDownloaded: writtenThisRun,
                            TotalBytes: totalExpected,
                            BytesReused: existingBytes,
                            BytesRepeated: 0,
                            ChunksCompleted: 0,
                            TotalChunks: 0,
                            ElapsedMs: elapsed,
                            Retries: 0,
                            Switches: 0,
                            ConnectMs: null,
                            CurrentFile: fileName));
                        lastReportMs = elapsed;
                    }
                }
            }

            var finalSize = existingBytes + writtenThisRun;
            File.Move(partialPath, finalPath, overwrite: true);
            TryDelete(metaPath);

            ReportComplete(progress, publishedFileId, fileName, writtenThisRun, existingBytes, finalSize, stopwatch.ElapsedMilliseconds);
            return (finalPath, writtenThisRun, existingBytes, stopwatch.ElapsedMilliseconds);
        }

        throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy UGC download failed after retry.", publishedFileId: publishedFileId);
    }

    private static bool IsAllowedScheme(Uri uri, bool allowHttpForTesting) =>
        uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
        (allowHttpForTesting && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback);

    private static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient httpClient,
        Uri initialUri,
        long existingBytes,
        string? savedValidator,
        bool allowHttpForTesting,
        ulong publishedFileId,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var hops = 0; hops <= MaxRedirects; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (existingBytes > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                if (TryBuildIfRange(savedValidator, out var ifRange))
                    request.Headers.IfRange = ifRange;
            }

            var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is not (
                HttpStatusCode.MovedPermanently or
                HttpStatusCode.Found or
                HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location == null)
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy Workshop redirect response omitted Location header.", publishedFileId: publishedFileId);

            if (hops == MaxRedirects)
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy Workshop download exceeded maximum redirect count.", publishedFileId: publishedFileId);

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!IsAllowedScheme(nextUri, allowHttpForTesting))
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Refusing insecure HTTP redirect during legacy Workshop download.", publishedFileId: publishedFileId);

            currentUri = nextUri;
        }

        throw new WorkshopException(WorkshopErrorKind.NetworkError, "Legacy Workshop download exceeded maximum redirect count.", publishedFileId: publishedFileId);
    }

    private static void ReportComplete(
        IProgress<DownloadProgress>? progress,
        ulong publishedFileId,
        string fileName,
        long downloaded,
        long reused,
        long totalSize,
        long elapsedMs)
    {
        progress?.Report(new DownloadProgress(
            publishedFileId,
            Phase: "legacy-download",
            BytesDownloaded: downloaded,
            TotalBytes: totalSize,
            BytesReused: reused,
            BytesRepeated: 0,
            ChunksCompleted: 1,
            TotalChunks: 1,
            ElapsedMs: elapsedMs,
            Retries: 0,
            Switches: 0,
            ConnectMs: null,
            CurrentFile: fileName));
    }

    private static string? ExtractValidator(HttpResponseMessage response)
    {
        if (response.Headers.ETag != null)
            return response.Headers.ETag.ToString();
        if (response.Content.Headers.LastModified is { } lastMod)
            return lastMod.ToString("R");
        return null;
    }

    private static bool TryBuildIfRange(string? validator, out RangeConditionHeaderValue? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(validator)) return false;
        if (EntityTagHeaderValue.TryParse(validator, out var etag))
        {
            value = new RangeConditionHeaderValue(etag);
            return true;
        }
        if (DateTimeOffset.TryParse(validator, out var date))
        {
            value = new RangeConditionHeaderValue(date);
            return true;
        }
        return false;
    }

    private static string? ReadValidator(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            var text = File.ReadAllText(metaPath).Trim();
            return text.Length is > 0 and <= 512 ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWriteValidator(string metaPath, string validator)
    {
        try { File.WriteAllText(metaPath, validator); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string SanitizeFileName(string? suggested, Uri uri, ulong publishedFileId)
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

        if (string.IsNullOrWhiteSpace(candidate))
            return $"item-{publishedFileId}.bin";

        return OutputNaming.SanitizeSegment(candidate, fallback: $"item-{publishedFileId}.bin", maxLength: 100);
    }
}
