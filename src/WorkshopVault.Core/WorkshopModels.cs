namespace WorkshopVault.Core;

public enum WorkshopVisibility
{
    Public = 0,
    FriendsOnly = 1,
    Private = 2,
    Unlisted = 3
}

public sealed record WorkshopItemDetails(
    ulong PublishedFileId,
    uint ConsumerAppId,
    uint CreatorAppId,
    string Title,
    string Description,
    ulong CreatorSteamId,
    ulong FileSize,
    DateTimeOffset TimeCreated,
    DateTimeOffset TimeUpdated,
    WorkshopVisibility Visibility,
    bool Banned,
    uint FileType,
    IReadOnlyList<string> Tags,
    IReadOnlyList<ulong> Children,
    string PreviewUrl,
    ulong HContentFile,
    string FileUrl,
    string FileName,
    int ResultCode)
{
    public bool IsCollection => FileType == 2;
    public bool HasDepotManifest => HContentFile is not (0 or ulong.MaxValue);
    public bool IsLegacyUgc =>
        !IsCollection &&
        !string.IsNullOrWhiteSpace(FileUrl) &&
        (!HasDepotManifest || FileUrlMatchesHandle(HContentFile));

    public bool FileUrlMatchesHandle(ulong handle)
    {
        if (handle is 0 or ulong.MaxValue || string.IsNullOrWhiteSpace(FileUrl))
            return false;
        if (!Uri.TryCreate(FileUrl, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = handle.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].Equals("ugc", StringComparison.OrdinalIgnoreCase) &&
                segments[i + 1].Equals(expected, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}

public sealed record CollectionDetails(
    ulong CollectionId,
    uint ConsumerAppId,
    string Title,
    string Description,
    ulong CreatorSteamId,
    DateTimeOffset TimeCreated,
    DateTimeOffset TimeUpdated,
    WorkshopVisibility Visibility,
    string PreviewUrl,
    IReadOnlyList<ulong> Children,
    IReadOnlyList<WorkshopItemDetails> ChildItems);

public sealed record WorkshopRevision(
    ulong ManifestId,
    DateTimeOffset UpdatedAt,
    uint Timestamp,
    string RawNotes,
    string PlainNotes,
    bool IsCurrent = false)
{
    public bool HasManifest => ManifestId is not (0 or ulong.MaxValue);
}

public sealed record WorkshopHistoryPage(
    ulong PublishedFileId,
    ulong CurrentManifestId,
    DateTimeOffset CurrentUpdatedAt,
    uint Offset,
    uint? NextOffset,
    uint Total,
    IReadOnlyList<WorkshopRevision> Rows,
    DateTimeOffset FetchedAt,
    bool FromCache,
    bool Indexed,
    bool Stale);

public sealed record HistorySearchQuery(
    string? Text = null,
    string? RegexPattern = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    bool HasManifestOnly = false,
    bool SearchRawNotes = false,
    bool IgnoreCase = true,
    int Offset = 0,
    int Limit = 100);

public sealed record HistorySearchResult(
    ulong PublishedFileId,
    int TotalMatches,
    int Offset,
    IReadOnlyList<WorkshopRevision> Matches,
    DateTimeOffset? IndexFetchedAt,
    bool IndexStale);

public sealed record ManifestDelta(
    ulong PublishedFileId,
    ulong BaseManifestId,
    ulong TargetManifestId,
    int Added,
    int Modified,
    int Removed,
    long EstimatedDownloadBytes,
    IReadOnlyList<string> Paths,
    bool PathsTruncated);

public sealed record DownloadProgress(
    ulong PublishedFileId,
    string Phase,
    long BytesDownloaded,
    long TotalBytes,
    long BytesReused,
    long BytesRepeated,
    int ChunksCompleted,
    int TotalChunks,
    long ElapsedMs,
    int Retries,
    int Switches,
    long? ConnectMs,
    bool Prefetched = false,
    string? CurrentFile = null);

public sealed record DownloadRequest(
    ulong PublishedFileId,
    string OutputDirectory,
    ulong? ManifestId = null,
    string? FolderTemplate = null,
    uint? AppIdOverride = null,
    bool Resume = true,
    string? BasisFolder = null,
    bool ReuseSiblingVersions = true,
    bool WriteMetadataSidecar = true,
    bool VerifyAfterDownload = false,
    bool UseExactOutputPath = false,
    bool PreserveTimestamps = true);

public sealed record DownloadResult(
    ulong PublishedFileId,
    uint AppId,
    uint DepotId,
    ulong ManifestId,
    string Title,
    DateTimeOffset UpdatedAt,
    string OutputPath,
    string? MetadataPath,
    long TotalBytes,
    long DownloadedBytes,
    long ReusedBytes,
    long RepeatedBytes,
    int FileCount,
    int ChunkCount,
    long ElapsedMs,
    int Retries,
    int Switches,
    long? ConnectMs,
    bool IsLegacyUgc);

public sealed record FileDifference(
    string RelativePath,
    string Kind,
    string? ActualSha256,
    string? ExpectedSha1,
    long ExpectedBytes,
    long ActualBytes);

public sealed record VerifyResult(
    ulong PublishedFileId,
    ulong ManifestId,
    string FolderPath,
    int TotalFiles,
    long TotalBytes,
    long ReusedBytes,
    int DamagedOrMissingFiles,
    int ExtraFiles,
    IReadOnlyList<FileDifference> Differences)
{
    public bool IsValid => DamagedOrMissingFiles == 0 && ExtraFiles == 0 && Differences.Count == 0;
}

public sealed record WorkshopMetadataSidecar(
    int SchemaVersion,
    ulong PublishedFileId,
    uint AppId,
    uint DepotId,
    ulong ManifestId,
    string Title,
    ulong CreatorSteamId,
    DateTimeOffset UpdatedAt,
    DateTimeOffset DownloadedAt,
    long TotalBytes,
    int FileCount,
    bool IsLegacyUgc,
    string? SourceUrl = null);
