using System.Globalization;

namespace WorkshopVault.App.Cli;

public enum CliCommand
{
    Help,
    Version,
    Licenses,
    Details,
    History,
    Search,
    Download,
    Compare,
    Verify,
    Collection,
    Login,
    Logout,
    Status
}

public enum OutputMode
{
    Human,
    Json,
    Ndjson
}

public static class CliExitCodes
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int AuthRequired = 3;
    public const int NotFound = 4;
    public const int VerifyMismatch = 5;
    public const int Network = 6;
    public const int Cancelled = 130;
}

/// <summary>Parsed command line. Unset optional values stay null.</summary>
public sealed class CliOptions
{
    public CliCommand Command { get; set; } = CliCommand.Help;
    public string? HelpTopic { get; set; }
    public List<string> Positionals { get; } = [];

    // Global
    public OutputMode Output { get; set; } = OutputMode.Human;
    public bool UseAccount { get; set; }
    public bool Anonymous { get; set; }
    public string? ProxyUrl { get; set; }
    public string? DataDir { get; set; }
    public double? MaxGb { get; set; }

    // history / search
    public int? Limit { get; set; }
    public bool All { get; set; }
    public bool Refresh { get; set; }
    public int? Offset { get; set; }
    public string? Query { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }

    // download / verify / compare
    public ulong? ManifestId { get; set; }
    public int? Index { get; set; }
    public bool Latest { get; set; }
    public string? OutDir { get; set; }
    public string? Template { get; set; }
    public string? BasisDir { get; set; }
    public bool NoSidecar { get; set; }
    public bool? PreserveTimestamps { get; set; }
    public uint? AppId { get; set; }
    public ulong? BaseManifest { get; set; }
    public ulong? TargetManifest { get; set; }
    public int? MaxPaths { get; set; }
    public string? VerifyDir { get; set; }
    public bool CheckExtra { get; set; }
    public bool CollectionDownload { get; set; }

    // login
    public bool Qr { get; set; }
    public string? Username { get; set; }
    public bool Remember { get; set; }

    public bool IsMachineOutput => Output != OutputMode.Human;
}

public sealed record CliParseResult(CliOptions? Options, string? Error)
{
    public bool Success => Options != null && Error == null;
    public static CliParseResult Ok(CliOptions options) => new(options, null);
    public static CliParseResult Fail(string error) => new(null, error);
}

/// <summary>Strict, dependency-free parser for the WorkshopVault command line.</summary>
public static class CliParser
{
    private static readonly Dictionary<string, CliCommand> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["details"] = CliCommand.Details,
        ["info"] = CliCommand.Details,
        ["history"] = CliCommand.History,
        ["search"] = CliCommand.Search,
        ["download"] = CliCommand.Download,
        ["dl"] = CliCommand.Download,
        ["compare"] = CliCommand.Compare,
        ["diff"] = CliCommand.Compare,
        ["verify"] = CliCommand.Verify,
        ["collection"] = CliCommand.Collection,
        ["login"] = CliCommand.Login,
        ["logout"] = CliCommand.Logout,
        ["status"] = CliCommand.Status,
        ["help"] = CliCommand.Help,
        ["version"] = CliCommand.Version,
        ["licenses"] = CliCommand.Licenses,
        ["license"] = CliCommand.Licenses
    };

    private static readonly HashSet<string> ValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--limit", "--offset", "--from", "--to", "--manifest", "--index", "--out", "-o", "--template",
        "--basis", "--appid", "--base", "--target", "--max-paths", "--dir", "--username", "-u",
        "--proxy", "--data-dir", "--max-gb"
    };

    private static readonly HashSet<string> SwitchFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--json", "--ndjson", "--account", "--anonymous", "--all", "--refresh", "--latest",
        "--no-sidecar", "--preserve-timestamps", "--no-preserve-timestamps",
        "--check-extra", "--download", "--qr", "--remember",
        "--help", "-h", "-?", "/?", "--version", "-v", "--licenses"
    };

    public static CliParseResult Parse(IReadOnlyList<string> args)
    {
        var o = new CliOptions();
        CliCommand? command = null;
        var wantHelp = false;
        var wantVersion = false;
        var wantLicenses = false;
        var endOfFlags = false;

        for (var i = 0; i < args.Count; i++)
        {
            var raw = args[i];
            if (raw is null) continue;

            if (!endOfFlags && raw == "--")
            {
                endOfFlags = true;
                continue;
            }

            var isFlag = !endOfFlags && raw.Length > 1 && (raw[0] == '-' || raw is "/?") && !IsNegativeNumber(raw);
            if (!isFlag)
            {
                if (command == null && !endOfFlags && Commands.TryGetValue(raw, out var cmd))
                {
                    command = cmd;
                    continue;
                }
                if (command == null)
                    return CliParseResult.Fail($"Unknown command '{raw}'. Run 'WorkshopVault --help' for usage.");
                o.Positionals.Add(raw);
                continue;
            }

            string name = raw;
            string? inlineValue = null;
            var eq = raw.IndexOf('=');
            if (raw.StartsWith("--", StringComparison.Ordinal) && eq > 2)
            {
                name = raw[..eq];
                inlineValue = raw[(eq + 1)..];
            }

            if (SwitchFlags.Contains(name))
            {
                if (inlineValue != null)
                    return CliParseResult.Fail($"Option '{name}' does not take a value.");
                switch (name.ToLowerInvariant())
                {
                    case "--json": o.Output = o.Output == OutputMode.Ndjson ? Conflict() : OutputMode.Json; break;
                    case "--ndjson": o.Output = o.Output == OutputMode.Json ? Conflict() : OutputMode.Ndjson; break;
                    case "--account": o.UseAccount = true; break;
                    case "--anonymous": o.Anonymous = true; break;
                    case "--all": o.All = true; break;
                    case "--refresh": o.Refresh = true; break;
                    case "--latest": o.Latest = true; break;
                    case "--no-sidecar": o.NoSidecar = true; break;
                    case "--preserve-timestamps":
                        if (o.PreserveTimestamps == false)
                            return CliParseResult.Fail("Options '--preserve-timestamps' and '--no-preserve-timestamps' cannot be combined.");
                        o.PreserveTimestamps = true;
                        break;
                    case "--no-preserve-timestamps":
                        if (o.PreserveTimestamps == true)
                            return CliParseResult.Fail("Options '--preserve-timestamps' and '--no-preserve-timestamps' cannot be combined.");
                        o.PreserveTimestamps = false;
                        break;
                    case "--check-extra": o.CheckExtra = true; break;
                    case "--download": o.CollectionDownload = true; break;
                    case "--qr": o.Qr = true; break;
                    case "--remember": o.Remember = true; break;
                    case "--help" or "-h" or "-?" or "/?": wantHelp = true; break;
                    case "--version" or "-v": wantVersion = true; break;
                    case "--licenses": wantLicenses = true; break;
                }
                if (o.Output == (OutputMode)(-1))
                    return CliParseResult.Fail("Options '--json' and '--ndjson' cannot be combined.");
                continue;
            }

            if (ValueFlags.Contains(name))
            {
                string value;
                if (inlineValue != null)
                {
                    value = inlineValue;
                }
                else
                {
                    if (i + 1 >= args.Count)
                        return CliParseResult.Fail($"Option '{name}' requires a value.");
                    value = args[++i];
                }

                var error = ApplyValue(o, name.ToLowerInvariant(), value);
                if (error != null) return CliParseResult.Fail(error);
                continue;
            }

            return CliParseResult.Fail($"Unknown option '{raw}'. Run 'WorkshopVault --help' for usage.");
        }

        if (wantHelp)
        {
            o.Command = CliCommand.Help;
            o.HelpTopic = command is null or CliCommand.Help ? o.Positionals.FirstOrDefault() : CommandName(command.Value);
            return CliParseResult.Ok(o);
        }
        if (command == CliCommand.Help)
        {
            o.Command = CliCommand.Help;
            o.HelpTopic = o.Positionals.FirstOrDefault();
            return CliParseResult.Ok(o);
        }
        if (wantVersion && command == null)
        {
            o.Command = CliCommand.Version;
            return CliParseResult.Ok(o);
        }
        if (wantLicenses && command == null)
        {
            o.Command = CliCommand.Licenses;
            return CliParseResult.Ok(o);
        }
        if (command == null)
        {
            return o.Output != OutputMode.Human || o.UseAccount || o.Anonymous
                ? CliParseResult.Fail("Missing command. Run 'WorkshopVault --help' for usage.")
                : CliParseResult.Ok(o); // bare global flags: show help
        }

        o.Command = command.Value;
        var validation = Validate(o);
        return validation == null ? CliParseResult.Ok(o) : CliParseResult.Fail(validation);
    }

    private static OutputMode Conflict() => (OutputMode)(-1);

    private static bool IsNegativeNumber(string raw) =>
        raw.Length > 1 && raw[0] == '-' && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    public static string CommandName(CliCommand command) => command.ToString().ToLowerInvariant();

    private static string? ApplyValue(CliOptions o, string name, string value)
    {
        switch (name)
        {
            case "--limit":
                if (!TryInt(value, 0, out var limit)) return $"Invalid --limit '{value}' (expected an integer >= 0).";
                o.Limit = limit;
                return null;
            case "--offset":
                if (!TryInt(value, 0, out var offset)) return $"Invalid --offset '{value}' (expected an integer >= 0).";
                o.Offset = offset;
                return null;
            case "--index":
                if (!TryInt(value, 1, out var index)) return $"Invalid --index '{value}' (expected an integer >= 1).";
                o.Index = index;
                return null;
            case "--max-paths":
                if (!TryInt(value, 0, out var maxPaths)) return $"Invalid --max-paths '{value}' (expected an integer >= 0).";
                o.MaxPaths = maxPaths;
                return null;
            case "--from":
                if (!TryDate(value, endOfDay: false, out var from)) return $"Invalid --from date '{value}' (expected YYYY-MM-DD).";
                o.From = from;
                return null;
            case "--to":
                if (!TryDate(value, endOfDay: true, out var to)) return $"Invalid --to date '{value}' (expected YYYY-MM-DD).";
                o.To = to;
                return null;
            case "--manifest":
                if (!TryManifest(value, out var manifest)) return $"Invalid --manifest '{value}' (expected a numeric Manifest ID).";
                o.ManifestId = manifest;
                return null;
            case "--base":
                if (!TryManifest(value, out var baseManifest)) return $"Invalid --base '{value}' (expected a numeric Manifest ID).";
                o.BaseManifest = baseManifest;
                return null;
            case "--target":
                if (!TryManifest(value, out var targetManifest)) return $"Invalid --target '{value}' (expected a numeric Manifest ID).";
                o.TargetManifest = targetManifest;
                return null;
            case "--appid":
                if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
                    return $"Invalid --appid '{value}' (expected a positive integer).";
                o.AppId = appId;
                return null;
            case "--max-gb":
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) || gb <= 0 || double.IsInfinity(gb) || double.IsNaN(gb))
                    return $"Invalid --max-gb '{value}' (expected a positive number).";
                o.MaxGb = gb;
                return null;
            case "--out" or "-o":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--out' requires a directory.";
                o.OutDir = value;
                return null;
            case "--template":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--template' requires a value.";
                o.Template = value;
                return null;
            case "--basis":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--basis' requires a directory.";
                o.BasisDir = value;
                return null;
            case "--dir":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--dir' requires a directory.";
                o.VerifyDir = value;
                return null;
            case "--username" or "-u":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--username' requires a value.";
                o.Username = value.Trim();
                return null;
            case "--proxy":
                if (AppSettingsProxy.Validate(value) is { } proxyError) return proxyError;
                o.ProxyUrl = value.Trim();
                return null;
            case "--data-dir":
                if (string.IsNullOrWhiteSpace(value)) return "Option '--data-dir' requires a directory.";
                o.DataDir = value;
                return null;
        }
        return $"Unknown option '{name}'.";
    }

    private static string? Validate(CliOptions o)
    {
        if (o.UseAccount && o.Anonymous)
            return "Options '--account' and '--anonymous' cannot be combined.";

        var p = o.Positionals;
        switch (o.Command)
        {
            case CliCommand.Details:
                if (p.Count == 0) return "Usage: details <id-or-url...>";
                break;
            case CliCommand.History:
                if (p.Count != 1) return "Usage: history <id-or-url> [--limit N] [--all] [--refresh] [--offset N]";
                break;
            case CliCommand.Search:
                if (p.Count < 2) return "Usage: search <id-or-url> <query> [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--refresh]";
                o.Query = string.Join(' ', p.Skip(1));
                if (o.From.HasValue && o.To.HasValue && o.From > o.To) return "--from must not be later than --to.";
                break;
            case CliCommand.Download:
                if (p.Count == 0) return "Usage: download <id-or-url...> [--manifest <id> | --index <n> | --latest] [--out <dir>]";
                var selectors = (o.ManifestId.HasValue ? 1 : 0) + (o.Index.HasValue ? 1 : 0) + (o.Latest ? 1 : 0);
                if (selectors > 1) return "Use only one of '--manifest', '--index' or '--latest'.";
                if ((o.ManifestId.HasValue || o.Index.HasValue) && p.Count > 1)
                    return "'--manifest' and '--index' pin one item; pass a single <id-or-url>.";
                break;
            case CliCommand.Compare:
                if (p.Count != 1) return "Usage: compare <id-or-url> --base <manifest> --target <manifest> [--max-paths N]";
                if (!o.BaseManifest.HasValue || !o.TargetManifest.HasValue) return "compare requires both '--base' and '--target' Manifest IDs.";
                break;
            case CliCommand.Verify:
                if (p.Count != 1) return "Usage: verify <id-or-url> --manifest <id> --dir <path> [--check-extra]";
                if (!o.ManifestId.HasValue) return "verify requires '--manifest <id>'.";
                if (string.IsNullOrWhiteSpace(o.VerifyDir)) return "verify requires '--dir <path>'.";
                break;
            case CliCommand.Collection:
                if (p.Count != 1) return "Usage: collection <id-or-url> [--download --out <dir> --template <tpl>]";
                break;
            case CliCommand.Login:
                if (p.Count > 0) return "Usage: login [--qr | --username <user>] [--remember]";
                if (o.Qr && o.Username != null) return "Use either '--qr' or '--username', not both.";
                if (o.Anonymous) return "'login' cannot be combined with '--anonymous'.";
                if (!o.Qr && o.Username == null) o.Qr = true;
                break;
            case CliCommand.Logout:
            case CliCommand.Status:
            case CliCommand.Version:
            case CliCommand.Licenses:
                if (p.Count > 0) return $"'{CommandName(o.Command)}' does not take positional arguments.";
                break;
        }
        return null;
    }

    private static bool TryInt(string value, int min, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result >= min;

    private static bool TryManifest(string value, out ulong manifest) =>
        ulong.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out manifest) && manifest is not (0 or ulong.MaxValue);

    internal static bool TryDate(string value, bool endOfDay, out DateTimeOffset result)
    {
        result = default;
        if (!DateTime.TryParseExact(value.Trim(), ["yyyy-MM-dd", "yyyy/MM/dd", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        var dt = endOfDay ? date.Date.AddDays(1).AddTicks(-1) : date.Date;
        result = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
        return true;
    }
}

internal static class AppSettingsProxy
{
    public static string? Validate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Option '--proxy' requires a URL.";
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5" or "socks4" or "socks4a") ||
            string.IsNullOrEmpty(uri.Host))
            return $"Invalid --proxy '{value}' (expected e.g. http://127.0.0.1:7890).";
        return null;
    }
}
