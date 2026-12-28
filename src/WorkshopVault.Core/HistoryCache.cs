using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WorkshopVault.Core;

/// <summary>
/// Persistent SHA-256-sealed Workshop change-history index cache per item
/// (<c>&lt;historyDir&gt;/&lt;id&gt;/index-v1.json</c>). Supports incremental overlap refresh
/// and fast local substring/regex/date-range search across cleaned or raw changelogs.
/// </summary>
public sealed class HistoryCache
{
    public const string FileName = "index-v1.json";
    public const int SchemaVersion = 1;
    public const int DefaultPageSize = 30;
    public const int OverlapMinimum = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _baseDir;
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly long _maxIndexBytes;
    private readonly Func<DateTimeOffset> _clock;

    public HistoryCache(
        string baseDirectory,
        TimeSpan? ttl = null,
        int maxEntries = WorkshopOptions.DefaultMaxHistoryEntries,
        long maxIndexBytes = 256L << 20,
        Func<DateTimeOffset>? clock = null)
    {
        _baseDir = Path.GetFullPath(baseDirectory);
        _ttl = ttl ?? TimeSpan.FromMinutes(15);
        _maxEntries = maxEntries;
        _maxIndexBytes = maxIndexBytes > 0 ? maxIndexBytes : 256L << 20;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string GetIndexPath(ulong publishedFileId)
    {
        if (!WorkshopUrlParser.IsValidId(publishedFileId))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Invalid Workshop item ID for history cache.");
        return Path.Combine(_baseDir, publishedFileId.ToString(), FileName);
    }

    public WorkshopHistoryPage? Read(ulong publishedFileId)
    {
        var path = TrySafePath(publishedFileId);
        if (path == null) return null;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > _maxIndexBytes ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;

            var envelope = JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(path), JsonOptions);
            if (envelope is null || envelope.SchemaVersion != SchemaVersion ||
                string.IsNullOrWhiteSpace(envelope.PayloadJson) ||
                string.IsNullOrWhiteSpace(envelope.PayloadSha256))
                return null;

            var payloadBytes = System.Text.Encoding.UTF8.GetBytes(envelope.PayloadJson);
            var actualHash = Convert.ToHexString(SHA256.HashData(payloadBytes));
            if (!actualHash.Equals(envelope.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                return null;

            var data = JsonSerializer.Deserialize<IndexData>(payloadBytes, JsonOptions);
            if (data == null || !IsValidIndex(publishedFileId, data))
                return null;

            var now = _clock();
            var stale = data.FetchedAt > now || now - data.FetchedAt >= _ttl;
            var rows = data.Rows.Select(r => new WorkshopRevision(
                r.ManifestId,
                DateTimeOffset.FromUnixTimeSeconds(r.Timestamp),
                r.Timestamp,
                r.RawNotes,
                r.PlainNotes,
                r.IsCurrent)).ToArray();

            return new WorkshopHistoryPage(
                publishedFileId,
                data.CurrentManifestId,
                DateTimeOffset.FromUnixTimeSeconds(data.CurrentTimestamp),
                Offset: 0,
                NextOffset: null,
                Total: data.Total,
                Rows: rows,
                FetchedAt: data.FetchedAt,
                FromCache: true,
                Indexed: true,
                Stale: stale);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public WorkshopHistoryPage Save(
        ulong publishedFileId,
        ulong currentManifestId,
        DateTimeOffset currentUpdatedAt,
        IReadOnlyList<WorkshopRevision> rows,
        uint total)
    {
        if (!WorkshopUrlParser.IsValidId(publishedFileId))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Invalid Workshop item ID.");
        if (_maxEntries > 0 && rows.Count > _maxEntries)
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                $"History exceeds configured MaxHistoryEntries ({_maxEntries}).");

        var now = _clock();
        var normalized = new List<WorkshopRevision>(rows.Count);
        var currentMarked = false;
        foreach (var row in rows)
        {
            var isCurrent = !currentMarked && currentManifestId != 0 && row.ManifestId == currentManifestId;
            if (isCurrent) currentMarked = true;
            var plain = string.IsNullOrEmpty(row.PlainNotes) && !string.IsNullOrEmpty(row.RawNotes)
                ? BbCodeStripper.ToPlainText(row.RawNotes)
                : row.PlainNotes;
            normalized.Add(row with { PlainNotes = plain, IsCurrent = isCurrent });
        }

        var data = new IndexData(
            publishedFileId,
            currentManifestId,
            currentUpdatedAt == DateTimeOffset.MinValue ? 0u : (uint)Math.Max(0, currentUpdatedAt.ToUnixTimeSeconds()),
            total,
            now,
            normalized.Select(r => new RowData(r.ManifestId, r.Timestamp, r.RawNotes, r.PlainNotes, r.IsCurrent)).ToArray());

        var indexed = false;
        var path = TrySafePath(publishedFileId);
        if (path != null)
        {
            try
            {
                var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
                var envelope = new Envelope(
                    SchemaVersion,
                    Convert.ToHexString(SHA256.HashData(payloadBytes)),
                    System.Text.Encoding.UTF8.GetString(payloadBytes));
                var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
                if (envelopeBytes.Length <= _maxIndexBytes)
                {
                    var dir = Path.GetDirectoryName(path)!;
                    Directory.CreateDirectory(dir);
                    if (TrySafePath(publishedFileId) == path)
                    {
                        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.WriteAllBytes(temp, envelopeBytes);
                            File.Move(temp, path, overwrite: true);
                            indexed = true;
                        }
                        finally
                        {
                            try { if (File.Exists(temp)) File.Delete(temp); }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                indexed = false;
            }
        }

        return new WorkshopHistoryPage(
            publishedFileId,
            currentManifestId,
            currentUpdatedAt,
            Offset: 0,
            NextOffset: null,
            Total: total,
            Rows: normalized,
            FetchedAt: now,
            FromCache: false,
            Indexed: indexed,
            Stale: false);
    }

    /// <summary>
    /// Incrementally updates a cached history index by fetching head pages until the expected
    /// overlap matches completely (manifest ID, timestamp, raw notes). Falls back to a full
    /// rebuild on total shrink, header drift, mismatch, or large jump.
    /// </summary>
    public async Task<WorkshopHistoryPage> UpdateIncrementalAsync(
        ulong publishedFileId,
        ulong currentManifestId,
        DateTimeOffset currentUpdatedAt,
        Func<uint, uint, CancellationToken, Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)>> fetchPage,
        Func<CancellationToken, Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)>> fetchAll,
        int pageSize = DefaultPageSize,
        int maxOverlapProbe = 150,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var existing = Read(publishedFileId);
        if (existing == null || !existing.Indexed || existing.Rows.Count == 0)
        {
            var full = await fetchAll(ct);
            return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
        }

        var head = new List<WorkshopRevision>();
        uint expectedTotal = 0;
        bool totalKnown = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var offset = (uint)head.Count;
            var (rows, total) = await fetchPage(offset, (uint)pageSize, ct);
            ct.ThrowIfCancellationRequested();

            if (_maxEntries > 0 && total > (uint)_maxEntries)
                throw new WorkshopException(
                    WorkshopErrorKind.InvalidArgument,
                    $"Item history has {total} entries, exceeding configured MaxHistoryEntries ({_maxEntries}).",
                    publishedFileId: publishedFileId);

            if (!totalKnown)
            {
                expectedTotal = total;
                totalKnown = true;
            }
            else if (total != expectedTotal)
            {
                var full = await fetchAll(ct);
                return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
            }

            head.AddRange(rows);
            if (head.Count == (int)expectedTotal)
                return Save(publishedFileId, currentManifestId, currentUpdatedAt, head, expectedTotal);

            if (rows.Count == 0 || head.Count > (int)expectedTotal)
            {
                var full = await fetchAll(ct);
                return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
            }

            if (expectedTotal < existing.Total)
            {
                var full = await fetchAll(ct);
                return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
            }

            var delta = (int)(expectedTotal - existing.Total);
            var overlap = head.Count - delta;
            if (overlap <= 0 || overlap < Math.Min(OverlapMinimum, existing.Rows.Count))
            {
                if (head.Count >= maxOverlapProbe)
                {
                    var full = await fetchAll(ct);
                    return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
                }
                continue;
            }

            var matched = true;
            for (var i = 0; i < overlap && i < existing.Rows.Count; i++)
            {
                var incoming = head[delta + i];
                var prior = existing.Rows[i];
                if (incoming.ManifestId != prior.ManifestId ||
                    incoming.Timestamp != prior.Timestamp ||
                    incoming.RawNotes != prior.RawNotes)
                {
                    matched = false;
                    break;
                }
            }

            if (!matched)
            {
                var full = await fetchAll(ct);
                return Save(publishedFileId, currentManifestId, currentUpdatedAt, full.Rows, full.Total);
            }

            var merged = new List<WorkshopRevision>(head.Count + Math.Max(0, existing.Rows.Count - overlap));
            merged.AddRange(head);
            for (var i = overlap; i < existing.Rows.Count; i++)
                merged.Add(existing.Rows[i]);
            return Save(publishedFileId, currentManifestId, currentUpdatedAt, merged, expectedTotal);
        }
    }

    public HistorySearchResult Search(ulong publishedFileId, HistorySearchQuery query)
    {
        var cached = Read(publishedFileId);
        if (cached == null)
            return new HistorySearchResult(publishedFileId, 0, query.Offset, [], null, IndexStale: false);

        var results = FilterRows(cached.Rows, query);
        var offset = Math.Max(0, query.Offset);
        var limit = query.Limit <= 0 ? results.Count : query.Limit;
        var page = offset >= results.Count ? [] : results.Skip(offset).Take(limit).ToArray();
        return new HistorySearchResult(publishedFileId, results.Count, offset, page, cached.FetchedAt, cached.Stale);
    }

    public static IReadOnlyList<WorkshopRevision> FilterRows(IReadOnlyList<WorkshopRevision> rows, HistorySearchQuery query)
    {
        Regex? regex = null;
        if (!string.IsNullOrEmpty(query.RegexPattern))
        {
            var options = RegexOptions.CultureInvariant | (query.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            try
            {
                regex = new Regex(query.RegexPattern, options, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument, $"Invalid regex pattern: {ex.Message}", ex);
            }
        }

        var comparison = query.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hasText = !string.IsNullOrWhiteSpace(query.Text);
        var needle = hasText ? query.Text!.Trim() : "";

        var matches = new List<WorkshopRevision>();
        foreach (var row in rows)
        {
            if (query.HasManifestOnly && !row.HasManifest) continue;
            if (query.From.HasValue && row.UpdatedAt < query.From.Value) continue;
            if (query.To.HasValue && row.UpdatedAt > query.To.Value) continue;

            if (hasText || regex != null)
            {
                var textTarget = query.SearchRawNotes ? row.RawNotes : row.PlainNotes;
                var manifestText = row.ManifestId == 0 ? "" : row.ManifestId.ToString();

                var okText = !hasText ||
                             manifestText.Contains(needle, comparison) ||
                             textTarget.Contains(needle, comparison) ||
                             (!query.SearchRawNotes && row.RawNotes.Contains(needle, comparison));
                if (!okText) continue;

                if (regex != null)
                {
                    try
                    {
                        var okRegex = regex.IsMatch(textTarget) || regex.IsMatch(manifestText);
                        if (!okRegex) continue;
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        throw new WorkshopException(WorkshopErrorKind.Timeout, "History search regex timed out.");
                    }
                }
            }

            matches.Add(row);
        }
        return matches;
    }

    public static WorkshopHistoryPage SlicePage(WorkshopHistoryPage index, uint offset, uint count = DefaultPageSize)
    {
        if (offset > index.Total)
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                $"History offset {offset} exceeds total entry count {index.Total}.",
                publishedFileId: index.PublishedFileId);

        var start = (int)offset;
        var end = Math.Min(start + (int)count, index.Rows.Count);
        var slice = start >= index.Rows.Count ? [] : index.Rows.Skip(start).Take(end - start).ToArray();
        uint? next = end < index.Total && end < index.Rows.Count ? (uint)end : null;
        return index with { Offset = offset, NextOffset = next, Rows = slice };
    }

    public bool Delete(ulong publishedFileId)
    {
        var path = TrySafePath(publishedFileId);
        if (path == null || !File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    private string? TrySafePath(ulong publishedFileId)
    {
        if (!WorkshopUrlParser.IsValidId(publishedFileId)) return null;
        var dir = Path.Combine(_baseDir, publishedFileId.ToString());
        var path = Path.Combine(dir, FileName);
        if (IsReparsePoint(_baseDir) || IsReparsePoint(dir) || IsReparsePoint(path)) return null;
        return path;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.Exists(path) || Directory.Exists(path)) &&
                   (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsValidIndex(ulong id, IndexData data)
    {
        if (data.PublishedFileId != id) return false;
        if (data.Rows == null || data.Rows.Length != (int)data.Total) return false;
        if (_maxEntries > 0 && data.Total > (uint)_maxEntries) return false;
        return true;
    }

    private sealed record Envelope(int SchemaVersion, string PayloadSha256, string PayloadJson);
    private sealed record RowData(ulong ManifestId, uint Timestamp, string RawNotes, string PlainNotes, bool IsCurrent);
    private sealed record IndexData(
        ulong PublishedFileId,
        ulong CurrentManifestId,
        uint CurrentTimestamp,
        uint Total,
        DateTimeOffset FetchedAt,
        RowData[] Rows);
}
