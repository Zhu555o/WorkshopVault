using System.Buffers;
using System.Globalization;
using System.Text;

namespace WorkshopVault.Core;

/// <summary>
/// Renders download folder templates (<c>{id}</c>, <c>{title}</c>, <c>{manifest}</c>,
/// <c>{date}</c>, <c>{appid}</c>) with strict Windows-safe filename sanitization.
/// </summary>
public static class OutputNaming
{
    internal const int MaxSegmentUtf8Bytes = 255;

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
        {
            var limit = char.IsHighSurrogate(cleaned[maxLength - 1]) ? maxLength - 1 : maxLength;
            cleaned = cleaned[..limit].TrimEnd('.', ' ', '_');
        }
        if (cleaned.Length == 0 || cleaned is "." or "..") return fallback;

        if (IsReservedDeviceName(cleaned))
            cleaned = "_" + cleaned;

        if (Encoding.UTF8.GetByteCount(cleaned) > MaxSegmentUtf8Bytes)
        {
            cleaned = TruncateUtf8(cleaned, MaxSegmentUtf8Bytes).TrimEnd('.', ' ', '_');
            if (cleaned.Length == 0 || cleaned is "." or "..") return fallback;
            if (IsReservedDeviceName(cleaned))
                cleaned = "_" + TruncateUtf8(cleaned, MaxSegmentUtf8Bytes - 1).TrimEnd('.', ' ', '_');
        }

        return cleaned;
    }

    internal static bool IsReservedInternalFileName(string name)
    {
        // Only the comparison key is compatibility/ignorable folded. Preserve the output spelling.
        string key;
        try { key = UnicodeCaseFolding.FoldForReservedNameComparison(name); }
        catch (ArgumentException) { return true; } // Invalid UTF-16, including a split surrogate at the limit.

        var trimmed = key.TrimStart(' ').TrimEnd('.', ' ');
        return trimmed.Length == 0 ||
               trimmed is "." or ".." ||
               trimmed == WorkshopMetadataSidecarStore.FileName ||
               trimmed.StartsWith(".wv-", StringComparison.Ordinal);
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        var usedBytes = 0;
        var charIndex = 0;
        while (charIndex < value.Length)
        {
            int charCount;
            int byteCount;
            if (Rune.DecodeFromUtf16(value.AsSpan(charIndex), out var rune, out charCount) == OperationStatus.Done)
            {
                byteCount = rune.Utf8SequenceLength;
            }
            else
            {
                charCount = 1;
                byteCount = 3; // U+FFFD replacement sequence in UTF-8.
            }

            if (usedBytes + byteCount > maxBytes)
                break;

            usedBytes += byteCount;
            charIndex += charCount;
        }

        return value[..charIndex];
    }

    public static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd();
        return ReservedNames.Contains(stem);
    }
}
