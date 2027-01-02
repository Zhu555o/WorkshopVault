using System.Text;
using SteamKit2;
using SteamKit2.Internal;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// Reads Steam Workshop change history pages and enforces strict manifest pinning:
/// never silently substitutes the latest manifest when a caller requests a specific manifest ID.
/// </summary>
public static class VersionResolver
{
    public const int DefaultMaxNotesLength = 8192;
    public const uint MaxPageCount = 50;

    public static string SanitizeNotes(string? raw, int maxLength = DefaultMaxNotesLength)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder();
        foreach (var rune in raw.EnumerateRunes())
        {
            if (sb.Length + rune.Utf16SequenceLength > maxLength) break;
            if (!Rune.IsControl(rune) || rune.Value == '\n') sb.Append(rune);
        }
        return sb.ToString().Trim();
    }

    public static Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)> ReadPageAsync(
        PublishedFile service,
        ulong publishedFileId,
        uint startIndex,
        uint count,
        TimeSpan timeout,
        bool isAnonymous,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(service);
        return ReadPageAsync(() => service, publishedFileId, startIndex, count, timeout, isAnonymous, ct);
    }

    public static async Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)> ReadPageAsync(
        Func<PublishedFile> getService,
        ulong publishedFileId,
        uint startIndex,
        uint count,
        TimeSpan timeout,
        bool isAnonymous,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(getService);
        ct.ThrowIfCancellationRequested();
        var service = getService();
        var boundedCount = Math.Clamp(count, 1u, MaxPageCount);
        var response = await service.GetChangeHistory(new CPublishedFile_GetChangeHistory_Request
        {
            publishedfileid = publishedFileId,
            startindex = startIndex,
            count = boundedCount
        }).ToTask().WaitAsync(timeout, ct);

        if (response.Result != EResult.OK)
        {
            throw WorkshopException.FromSteamResult(
                response.Result,
                "Workshop change history",
                publishedFileId: publishedFileId,
                isAnonymous: isAnonymous);
        }

        var changes = response.Body.changes;
        if (changes.Count > boundedCount || (changes.Count == 0 && startIndex < response.Body.total))
        {
            throw new WorkshopException(
                WorkshopErrorKind.InvalidManifest,
                $"Steam returned an inconsistent change-history page for item {publishedFileId} at offset {startIndex}.",
                publishedFileId: publishedFileId);
        }

        var rows = changes.Select(c =>
        {
            var rawNotes = SanitizeNotes(c.change_description);
            return new WorkshopRevision(
                c.manifest_id,
                DateTimeOffset.FromUnixTimeSeconds(c.timestamp),
                c.timestamp,
                rawNotes,
                BbCodeStripper.ToPlainText(rawNotes));
        }).ToArray();

        return (rows, response.Body.total);
    }

    public static async Task<WorkshopRevision> ResolvePinnedAsync(
        ulong publishedFileId,
        ulong requestedManifestId,
        WorkshopRevision currentRevision,
        Func<uint, CancellationToken, Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)>> readPage,
        int maxEntries = WorkshopOptions.DefaultMaxHistoryEntries,
        IProgress<uint>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!WorkshopUrlParser.IsValidId(requestedManifestId))
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                "A valid non-zero manifest ID is required for pinned resolution.",
                publishedFileId: publishedFileId,
                manifestId: requestedManifestId);

        if (requestedManifestId == currentRevision.ManifestId)
            return currentRevision with { IsCurrent = true };

        uint offset = 0;
        uint? expectedTotal = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, total) = await readPage(offset, ct);
            ct.ThrowIfCancellationRequested();

            if (!expectedTotal.HasValue) expectedTotal = total;
            var match = rows.FirstOrDefault(r => r.ManifestId == requestedManifestId);
            if (match != null)
                return match with { IsCurrent = match.ManifestId == currentRevision.ManifestId };

            if (rows.Count == 0)
                break;

            offset = checked(offset + (uint)rows.Count);
            if (offset >= total)
                break;
            if (maxEntries > 0 && offset >= (uint)maxEntries)
                throw new WorkshopException(
                    WorkshopErrorKind.PurgedOrUnavailableManifest,
                    $"Manifest {requestedManifestId} was not found within the configured MaxHistoryEntries limit ({maxEntries}) for item {publishedFileId}.",
                    publishedFileId: publishedFileId,
                    manifestId: requestedManifestId);

            progress?.Report(offset);
        }

        throw new WorkshopException(
            WorkshopErrorKind.PurgedOrUnavailableManifest,
            $"Manifest {requestedManifestId} is not listed in the change history of item {publishedFileId} and will not be substituted with latest.",
            publishedFileId: publishedFileId,
            manifestId: requestedManifestId);
    }

    public static async Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)> FetchAllAsync(
        ulong publishedFileId,
        Func<uint, uint, CancellationToken, Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)>> readPage,
        uint pageSize = MaxPageCount,
        int maxEntries = WorkshopOptions.DefaultMaxHistoryEntries,
        IProgress<(uint Fetched, uint Total)>? progress = null,
        CancellationToken ct = default)
    {
        var all = new List<WorkshopRevision>();
        uint offset = 0;
        uint? expectedTotal = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, total) = await readPage(offset, pageSize, ct);
            ct.ThrowIfCancellationRequested();

            if (maxEntries > 0 && total > (uint)maxEntries)
                throw new WorkshopException(
                    WorkshopErrorKind.InvalidArgument,
                    $"Item {publishedFileId} has {total} history entries, exceeding configured MaxHistoryEntries ({maxEntries}).",
                    publishedFileId: publishedFileId);

            if (!expectedTotal.HasValue)
            {
                expectedTotal = total;
            }
            else if (expectedTotal.Value != total)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.NetworkError,
                    $"Change history for item {publishedFileId} changed while paging (expected {expectedTotal.Value}, got {total}). Retry refresh.",
                    publishedFileId: publishedFileId);
            }

            all.AddRange(rows);
            offset = checked(offset + (uint)rows.Count);
            progress?.Report((offset, total));

            if (offset >= total || rows.Count == 0)
                return (all, total);
        }
    }
}
