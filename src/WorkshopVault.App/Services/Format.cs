using System.Globalization;
using WorkshopVault.Core;

namespace WorkshopVault.App.Services;

/// <summary>Shared human-readable formatting for CLI and GUI.</summary>
public static class Format
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes} B"
            : value.ToString(value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string Bytes(ulong bytes) => Bytes(bytes > long.MaxValue ? long.MaxValue : (long)bytes);

    public static string Speed(long bytes, long elapsedMs)
    {
        if (elapsedMs <= 0 || bytes <= 0) return "0 B/s";
        var perSecond = bytes * 1000.0 / elapsedMs;
        return Bytes((long)perSecond) + "/s";
    }

    public static string Date(DateTimeOffset value) =>
        value == DateTimeOffset.MinValue || value.ToUnixTimeSeconds() <= 0
            ? "—"
            : value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string DateOnly(DateTimeOffset value) =>
        value == DateTimeOffset.MinValue || value.ToUnixTimeSeconds() <= 0
            ? "—"
            : value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Manifest(ulong manifestId) =>
        manifestId is 0 or ulong.MaxValue ? "—" : manifestId.ToString(CultureInfo.InvariantCulture);

    public static string Visibility(WorkshopVisibility visibility) => visibility switch
    {
        WorkshopVisibility.Public => "公开",
        WorkshopVisibility.FriendsOnly => "仅好友",
        WorkshopVisibility.Private => "私密",
        WorkshopVisibility.Unlisted => "不公开列出",
        _ => visibility.ToString()
    };

    public static string VisibilityEnglish(WorkshopVisibility visibility) => visibility switch
    {
        WorkshopVisibility.FriendsOnly => "friends-only",
        WorkshopVisibility.Private => "private",
        WorkshopVisibility.Unlisted => "unlisted",
        _ => "public"
    };

    public static string WorkshopUrl(ulong id) =>
        "https://steamcommunity.com/sharedfiles/filedetails/?id=" + id.ToString(CultureInfo.InvariantCulture);

    /// <summary>Overall completion ratio in [0, 1] for a download progress snapshot.</summary>
    public static double ProgressRatio(DownloadProgress p)
    {
        if (p.Phase is "complete" or "verified") return 1;
        if (p.TotalBytes > 0)
            return Math.Clamp((p.BytesDownloaded + p.BytesReused) / (double)p.TotalBytes, 0, 1);
        if (p.TotalChunks > 0)
            return Math.Clamp(p.ChunksCompleted / (double)p.TotalChunks, 0, 1);
        return 0;
    }

    public static string PhaseLabel(string phase) => phase switch
    {
        "queued" => "排队中",
        "connect" or "connecting" => "连接中",
        "manifest" => "获取 Manifest",
        "chunks" => "下载中",
        "legacy" or "legacy-download" or "download" => "下载中",
        "verify" => "校验中",
        "verified" => "校验完成",
        "complete" => "已完成",
        _ => phase
    };
}

/// <summary>
/// Resolves folder templates that contain sub-directories (e.g. <c>{appid}/{id}-{title}-{manifest}</c>).
/// Every segment except the last is rendered and sanitized here; the last segment is passed to
/// Core as the folder template so sibling-version reuse keeps working inside the parent folder.
/// </summary>
public static class OutputPathPlanner
{
    public static (string OutputDirectory, string LeafTemplate) Plan(
        string baseDirectory,
        string? template,
        ulong publishedFileId,
        uint appId,
        ulong manifestId,
        string? title,
        DateTimeOffset updatedAt)
    {
        var effective = string.IsNullOrWhiteSpace(template) ? AppDefaults.FolderTemplate : template.Trim();
        var segments = effective.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0) return (Path.GetFullPath(baseDirectory), AppDefaults.FolderTemplate);

        var dir = Path.GetFullPath(baseDirectory);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var part = OutputNaming.FormatFolderName(segments[i], publishedFileId, appId, manifestId, title, updatedAt);
            dir = Path.Combine(dir, part);
        }

        return (dir, segments[^1]);
    }

    /// <summary>Full output path preview (base + all rendered segments).</summary>
    public static string Preview(
        string baseDirectory,
        string? template,
        ulong publishedFileId,
        uint appId,
        ulong manifestId,
        string? title,
        DateTimeOffset updatedAt)
    {
        var (dir, leaf) = Plan(baseDirectory, template, publishedFileId, appId, manifestId, title, updatedAt);
        return Path.Combine(dir, OutputNaming.FormatFolderName(leaf, publishedFileId, appId, manifestId, title, updatedAt));
    }
}

public static class AppDefaults
{
    public const string FolderTemplate = "{id}-{manifest}-{date}";
}
