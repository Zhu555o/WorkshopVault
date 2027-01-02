namespace WorkshopVault.App.Cli;

internal static class CliHelp
{
    private static string Main(bool headless)
    {
        var usage = headless
            ? "  WorkshopVault.Cli <command> [options]      Run CLI command"
            : """
                WorkshopVault                              Launch desktop GUI
                WorkshopVault --gui | -g                   Launch desktop GUI
                WorkshopVault <command> [options]          Run CLI command
              """;
        return $"""
            WorkshopVault — Steam Workshop version history, diff, download & verification tool

            Usage:
            {usage}

            Commands:
              details <id-or-url...>                     Show item/collection metadata
              history <id-or-url>                        List change history revisions
              search  <id-or-url> <query>                Search cached full change history
              download <id-or-url...>                    Download latest or pinned manifest revision(s)
              compare <id-or-url> --base M --target M    Compare two manifests (Added/Modified/Removed)
              verify  <id-or-url> --manifest M --dir D   Verify local directory against a manifest
              collection <id-or-url>                     List (or --download) all items in a collection
              login [--qr | --username U] [--remember]   Sign in to Steam (QR or credentials + Steam Guard)
              logout                                     Clear saved login from OS credential store and disconnect
              status                                     Show saved login & local configuration

            Global options:
              --json                 Single JSON envelope on stdout
              --ndjson               Streaming NDJSON events on stdout
              --account              Force using saved Steam login
              --anonymous            Force anonymous Steam session
              --proxy <url>          HTTP/HTTPS/SOCKS proxy (e.g. http://127.0.0.1:7890)
              --data-dir <dir>       Override cache/history/credential directory
              --max-gb <n>           Override safety limit per download (default 64)
              --licenses             Print MITNC-1.1, upstream MIT, and LGPL 2.1 notices
              --version              Print version
              --help                 Show help (try: {(headless ? "WorkshopVault.Cli" : "WorkshopVault")} --help download)

            Exit codes:
              0 ok | 1 error | 2 usage | 3 auth/access | 4 not found | 5 verify mismatch | 6 network | 130 cancelled

            Repository:
              https://github.com/Zhu555o/WorkshopVault
            """;
    }

    public static string For(string? topic, bool headless)
    {
        var command = headless ? "WorkshopVault.Cli" : "WorkshopVault";
        var usage = topic?.Trim().ToLowerInvariant() switch
        {
            "details" or "info" => "details <id-or-url...> [global options]\nAccepts numeric IDs, Workshop URLs, steam:// URIs, or ws:<id>.",
            "history" => "history <id-or-url> [--limit N] [--offset N] [--all] [--refresh]\n--all caches the entire history locally; --refresh bypasses the cache TTL.",
            "search" => "search <id-or-url> <query> [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--limit N] [--offset N] [--refresh]",
            "download" or "dl" => "download <id-or-url...> [--manifest <id> | --index <n> | --latest] [--out <dir>] [--template <tpl>] [--basis <dir>] [--no-sidecar] [--preserve-timestamps | --no-preserve-timestamps] [--appid <id>]\nTemplate tokens: {id}, {title}, {manifest}, {date}, {appid} (supports '/' subfolders).",
            "compare" or "diff" => "compare <id-or-url> --base <manifest> --target <manifest> [--max-paths N] [--appid <id>]",
            "verify" => "verify <id-or-url> --manifest <id> --dir <path> [--check-extra] [--appid <id>]",
            "collection" => "collection <id-or-url> [--download --out <dir> --template <tpl> --basis <dir> --no-sidecar --preserve-timestamps|--no-preserve-timestamps --appid <id>]",
            "login" => "login [--qr | --username <user>] [--remember]\n--remember saves the Steam refresh token in the OS credential store (Windows DPAPI / Linux Secret Service / macOS Keychain).",
            _ => null
        };
        return usage == null ? Main(headless) : $"Usage: {command} {usage}";
    }
}
