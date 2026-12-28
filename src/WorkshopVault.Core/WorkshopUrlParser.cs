using System.Globalization;
using System.Text.RegularExpressions;

namespace WorkshopVault.Core;

public enum WorkshopRefKind
{
    ItemOrUnknown = 0,
    CollectionHint = 1
}

public sealed record ParsedWorkshopRef(ulong Id, WorkshopRefKind Kind, string RawInput);

/// <summary>
/// Parses raw numeric IDs, Steam Workshop item/collection URLs, steam:// URIs, ws:&lt;id&gt;,
/// and mixed batch lists separated by whitespace, commas, or semicolons.
/// </summary>
public static partial class WorkshopUrlParser
{
    [GeneratedRegex(@"(?:^|[/?&#\s])(?:id=)(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryIdRegex();

    [GeneratedRegex(@"^steam://(?:url/CommunityFilePage/|openurl/https?://steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?id=)(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamProtocolRegex();

    [GeneratedRegex(@"^ws:(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortPrefixRegex();

    [GeneratedRegex(@"^\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsOnlyRegex();

    public static bool TryParse(string? input, out ParsedWorkshopRef? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim().Trim('<', '>', '"', '\'');
        if (trimmed.Length == 0) return false;

        if (DigitsOnlyRegex().IsMatch(trimmed))
        {
            return TryBuild(trimmed, WorkshopRefKind.ItemOrUnknown, trimmed, out result);
        }

        var wsMatch = ShortPrefixRegex().Match(trimmed);
        if (wsMatch.Success)
        {
            return TryBuild(wsMatch.Groups[1].Value, WorkshopRefKind.ItemOrUnknown, trimmed, out result);
        }

        var protoMatch = SteamProtocolRegex().Match(trimmed);
        if (protoMatch.Success)
        {
            return TryBuild(protoMatch.Groups[1].Value, WorkshopRefKind.ItemOrUnknown, trimmed, out result);
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) &&
            IsSteamCommunityHost(uri.Host))
        {
            var idValue = ExtractQueryParam(uri.Query, "id");
            if (idValue != null)
            {
                var kind = uri.AbsolutePath.Contains("collection", StringComparison.OrdinalIgnoreCase)
                    ? WorkshopRefKind.CollectionHint
                    : WorkshopRefKind.ItemOrUnknown;
                return TryBuild(idValue, kind, trimmed, out result);
            }
        }

        // Allow fragment-less partial URLs such as "steamcommunity.com/sharedfiles/filedetails/?id=12345"
        if (trimmed.StartsWith("steamcommunity.com/", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.steamcommunity.com/", StringComparison.OrdinalIgnoreCase))
        {
            var match = QueryIdRegex().Match(trimmed);
            if (match.Success)
            {
                var kind = trimmed.Contains("collection", StringComparison.OrdinalIgnoreCase)
                    ? WorkshopRefKind.CollectionHint
                    : WorkshopRefKind.ItemOrUnknown;
                return TryBuild(match.Groups[1].Value, kind, trimmed, out result);
            }
        }

        return false;
    }

    public static bool TryParseId(string? input, out ulong id)
    {
        if (TryParse(input, out var parsed) && parsed != null)
        {
            id = parsed.Id;
            return true;
        }
        id = 0;
        return false;
    }

    public static ParsedWorkshopRef Parse(string input)
    {
        if (TryParse(input, out var parsed) && parsed != null) return parsed;
        throw new WorkshopException(
            WorkshopErrorKind.InvalidArgument,
            $"Could not parse a valid Steam Workshop ID or URL from '{Truncate(input)}'.");
    }

    public static ulong ParseId(string input) => Parse(input).Id;

    /// <summary>
    /// Parses a batch of Workshop IDs or URLs separated by newlines, spaces, commas, or semicolons.
    /// Deduplicates by ID while preserving first-seen order.
    /// </summary>
    public static IReadOnlyList<ParsedWorkshopRef> ParseBatch(string input, bool throwOnInvalid = true)
    {
        if (string.IsNullOrWhiteSpace(input)) return [];
        var tokens = input.Split(['\r', '\n', ' ', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<ulong>();
        var list = new List<ParsedWorkshopRef>();
        foreach (var token in tokens)
        {
            if (token.StartsWith('#')) continue;
            if (!TryParse(token, out var parsed) || parsed == null)
            {
                if (throwOnInvalid)
                    throw new WorkshopException(
                        WorkshopErrorKind.InvalidArgument,
                        $"Invalid Workshop ID or URL entry in batch: '{Truncate(token)}'.");
                continue;
            }
            if (seen.Add(parsed.Id)) list.Add(parsed);
        }
        return list;
    }

    public static IReadOnlyList<ParsedWorkshopRef> ParseBatch(IEnumerable<string> inputs, bool throwOnInvalid = true)
    {
        var seen = new HashSet<ulong>();
        var list = new List<ParsedWorkshopRef>();
        foreach (var input in inputs)
        {
            foreach (var parsed in ParseBatch(input, throwOnInvalid))
            {
                if (seen.Add(parsed.Id)) list.Add(parsed);
            }
        }
        return list;
    }

    internal static bool IsValidId(ulong id) => id is not (0 or ulong.MaxValue);

    private static bool TryBuild(string digits, WorkshopRefKind kind, string raw, out ParsedWorkshopRef? result)
    {
        result = null;
        if (!ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !IsValidId(id))
            return false;
        result = new ParsedWorkshopRef(id, kind, raw);
        return true;
    }

    private static bool IsSteamCommunityHost(string host) =>
        host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("www.steamcommunity.com", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var span = query.AsSpan();
        if (span.StartsWith("?")) span = span[1..];
        foreach (var part in span.ToString().Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (part[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                var value = Uri.UnescapeDataString(part[(eq + 1)..]);
                return DigitsOnlyRegex().IsMatch(value) ? value : null;
            }
        }
        return null;
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var clean = value.Trim();
        return clean.Length <= 80 ? clean : clean[..80] + "…";
    }
}
