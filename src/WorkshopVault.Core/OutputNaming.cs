using System.Globalization;
using System.Text;

namespace WorkshopVault.Core;

/// <summary>
/// Renders download folder templates (<c>{id}</c>, <c>{title}</c>, <c>{manifest}</c>,
/// <c>{date}</c>, <c>{appid}</c>) with strict Windows-safe filename sanitization.
/// </summary>
public static class OutputNaming
{
    private static readonly char[] ExtraInvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³"
    };

    public static string FormatFolderName(
        string? template,
        ulong publishedFileId,
        uint appId,
        ulong manifestId,
        string? title,
        DateTimeOffset updatedAt,
        int maxLength = 120)
    {
        var effectiveTemplate = string.IsNullOrWhiteSpace(template) ? "{id}-{manifest}" : template.Trim();
        var safeTitle = SanitizeSegment(title, fallback: $"item-{publishedFileId}", maxLength: 64);
        var dateText = updatedAt == DateTimeOffset.MinValue
            ? "unknown-date"
            : updatedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var rendered = effectiveTemplate
            .Replace("{id}", publishedFileId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{appid}", appId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{manifest}", manifestId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", dateText, StringComparison.OrdinalIgnoreCase)
            .Replace("{title}", safeTitle, StringComparison.OrdinalIgnoreCase);

        return SanitizeSegment(rendered, fallback: $"{publishedFileId}-{manifestId}", maxLength: maxLength);
    }

    public static string SanitizeSegment(string? raw, string fallback = "item", int maxLength = 120)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        var prevSpaceOrDash = false;
        foreach (var ch in raw)
        {
            var isBad = char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 || Array.IndexOf(ExtraInvalidChars, ch) >= 0;
            if (isBad)
            {
                if (!prevSpaceOrDash && sb.Length > 0)
                {
                    sb.Append('_');
                    prevSpaceOrDash = true;
                }
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpaceOrDash && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpaceOrDash = true;
                }
                continue;
            }
            sb.Append(ch);
            prevSpaceOrDash = ch == '_';
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ', '_');
        if (cleaned.Length == 0 || cleaned is "." or "..") return fallback;

        if (maxLength > 0 && cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].TrimEnd('.', ' ', '_');
        if (cleaned.Length == 0) return fallback;

        if (IsReservedDeviceName(cleaned))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    public static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd();
        return ReservedNames.Contains(stem);
    }
}
