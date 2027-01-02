# WorkshopVault

[English](README.md) | [Simplified Chinese](README.zh-CN.md) | [Engineering Handover](docs/HANDOVER.md) | [Known Issues](docs/KNOWN_ISSUES.md) | [Audit Log](docs/AUDIT_LOG.md)

WorkshopVault (`v0.2.0`) is a standalone Steam Workshop historical version browser, manifest diff viewer, and downloader built on `.NET 10`. It ships as a single-file dual-mode Windows executable (`WorkshopVault.exe`, pure-WPF **Material Design 3** desktop GUI + CLI), a cross-platform headless CLI (`WorkshopVault.Cli`), and a **.NET 10 MAUI Material Design 3** Android client (`WorkshopVault.Mobile`). Its download engine was extracted and generalized from the RimArcho Steam Connector (RSC).

> [!WARNING]
> **AI-Generated Content Notice**
>
> Substantial portions of this repository — including the generalized SteamKit2 engine, authentication and session state machine, WPF Material Design 3 desktop UI, cross-platform CLI, Android MAUI client, test suite, and documentation — were authored and reviewed with AI assistance (**Antigravity** and **Codex**) under human direction.
>
> - All 7 fixes from [Round 5](docs/HANDOVER.md#72-round-5), all confirmed findings from [Review Rounds 1–4](docs/HANDOVER.md#73-review-round-1), and all 5 boundary findings (`R5F-H01`–`R5F-M02`) are resolved and archived in [docs/AUDIT_LOG.md](docs/AUDIT_LOG.md).
> - Offline verification passes **687/687** tests on Windows Release (568 Core + 79 App + 7 CLI + 33 Mobile.Core) with zero warnings. Earlier validation also covered desktop layouts with synthetic data and **anonymous live end-to-end tests** against Steam Workshop (history, search, diff, delta-reuse download, verification, 100+ item collections, batch downloads, and legacy `file_url` UGC downloads).
> - **Manual verification on real hosts is still required for authenticated live end-to-end flows (real Steam accounts, Steam Guard, DPAPI persistence, and private or friends-only items), native macOS APFS/HFS+ Keychain and Linux keyring daemons, and real Android 11+ devices (Android Keystore, SAF export, and Material Design 3 rendering).**
> - Review the source code, verify release SHA-256 checksums, and use Steam credentials and downloaded artifacts at your own discretion.

## Key Features

- **Universal Steam Workshop support**: Resolves `consumer_appid` and workshop depots automatically for any Steam Workshop game, supports batch collection downloads, and handles legacy non-depot `file_url` UGC items (with `If-Range` resume bound to original and final URL digests, partial-file integrity validation, and HTTPS downgrade protection).
- **High-speed RSC download engine**: CM server caching (`DirectoryCache`), HTTPS-only CDN pool with EWMA latency scoring (`CdnPool`), lazy CDN auth tokens (`ServerAccess`), adaptive 4–24 chunk concurrency (`TransferWindow`), anonymous single-flight LRU cache (`PublicCache`), exclusive-locked `.partial` resume (`PartialStore`), delta chunk reuse from local directories, and SHA-1 integrity plus path-traversal and symlink protection (`FileMaterializer`).
- **Full change history & strict manifest pinning**: Paginated `GetChangeHistory` with a local SHA-256-sealed history cache (`<data-dir>/history`), BBCode stripping, local full-text search, JSON export, and strict `manifest_id` pinning that never silently falls back to `latest`.
- **Manifest diff**: Compare any two historical manifests with Added / Modified / Removed file counts, estimated incremental download size, and filterable paths.
- **Revision modification timestamps preserved by default**: Downloaded files, `.workshopvault-meta.json` sidecars, and item subdirectories preserve the Workshop revision timestamp (Depot: revision `UpdatedAt` with UTC `DepotManifest.CreationTime` fallback; legacy `file_url`: HTTP `Last-Modified` with `TimeUpdated` fallback) using handle-based, symlink-safe writes. Configurable via Settings or CLI `--preserve-timestamps` / `--no-preserve-timestamps`. On Android, app-private downloads preserve original revision timestamps while SAF shared-folder exports use the export time because Android's `COLUMN_LAST_MODIFIED` is read-only.
- **Windows WPF Material Design 3 desktop GUI**: Single-file dual-mode `WorkshopVault.exe` (launched with no arguments or `--gui` / `-g`) featuring a Windows 11 dark titlebar, left M3 navigation rail, top search pill, master-detail History + Changelog reader, Manifest Diff view, Collection batch view, tonal Download Queue cards, and Settings & About dialog.
- **Cross-platform headless CLI**: In addition to `WorkshopVault.exe` (`win-x64` / `win-arm64`), `WorkshopVault.Cli` (`net10.0`, no WPF dependency) targets Windows, Linux (`linux-x64` / `linux-arm64`), and macOS (`osx-arm64` / `osx-x64`) with scriptable `--json` and `--ndjson` output modes.
- **Android `.NET 10 MAUI` Material Design 3 client**: `src/WorkshopVault.Mobile/` (`WorkshopVault.Mobile.sln`, `net10.0-android`, `UseMaterial3=true`) and its pure-`net10.0` shared core `src/WorkshopVault.Mobile.Core/` deliver 5-tab Material Design 3 bottom navigation, Deep Cobalt Dark/Light themes, hardware-backed Android Keystore (AES-256-GCM) credential storage, Android 11+ Scoped Storage app-private downloads, and Storage Access Framework (SAF) shared-folder export with zero external storage permissions.
- **Anonymous & authenticated Steam sessions**: Anonymous by default; optional QR code login or username/password with Steam Guard (email, TOTP, or mobile confirmation) persisted in native OS credential stores (fail-closed if unavailable). Authenticated sessions cover all commands (`details`, `collection`, `history`, `compare`, `download`, `verify`) and never silently downgrade to anonymous on disconnect.

## Download

Prebuilt artifacts and `.sha256` checksums for all 7 release targets are published on [**GitHub Releases**](https://github.com/Zhu555o/WorkshopVault/releases):

| Platform | Target | Artifact | Notes |
| --- | --- | --- | --- |
| Windows | `win-x64` | `WorkshopVault.exe` | Single-file self-contained GUI + CLI |
| Windows | `win-arm64` | `WorkshopVault-win-arm64.exe` | Single-file self-contained GUI + CLI |
| Linux | `linux-x64` / `linux-arm64` | `workshopvault-cli-linux-{x64,arm64}.tar.gz` | Headless CLI (requires `.NET 10` runtime) |
| macOS | `osx-arm64` / `osx-x64` | `workshopvault-cli-osx-{arm64,x64}.tar.gz` | Headless CLI (requires `.NET 10` runtime) |
| Android | `net10.0-android` | `WorkshopVault-android.apk` | `.NET 10 MAUI` Material Design 3 APK |

## Desktop & Mobile Apps

### Windows Desktop GUI

Double-click `WorkshopVault.exe` or run `WorkshopVault.exe --gui`:

1. **Version History**: Paste any Workshop item URL, numeric ID, or collection link; search cached history, fetch full change history, read BBCode-stripped changelogs, batch-download checked revisions, compare two selected revisions, or verify a local directory.
2. **Manifest Diff**: Pick or paste any two Manifest IDs (with one-click swap) to inspect Added, Modified, and Removed files alongside estimated incremental download size.
3. **Collections**: Load a Workshop collection URL or ID, jump directly to any child item's history, or batch-download selected items.
4. **Download Queue**: Track phase, progress bar, transfer speed, and delta-reused bytes on individual M3 tonal cards; open output directories, retry failed transfers, or cancel active jobs.
5. **Settings & About**: Configure default output directory, folder naming templates (`{id}`, `{title}`, `{manifest}`, `{date}`, `{appid}` plus `/` subfolders) with live preview, concurrency and safety limits, delta reuse basis directory, proxy, `.workshopvault-meta.json` sidecar and timestamp-preservation toggles, cache cleanup, bundled license notices, and repository links.

### Android Mobile Client

The `.NET 10 MAUI` client (`WorkshopVault.Mobile`) mirrors the same 5-tab workflow (**History**, **Diff**, **Collections**, **Queue**, **Settings & About**) with Deep Cobalt Dark/Light Material Design 3 styling. Downloads write first to app-private storage (preserving revision timestamps) and can be streamed to any user-chosen shared folder via Android's Storage Access Framework (SAF).

## Quick Start & CLI Reference

> **Note (Windows `WinExe`)**: Because `WorkshopVault.exe` uses the Windows GUI subsystem to avoid flashing a console window on double-click, `cmd.exe` and PowerShell return immediately without waiting or updating `%ERRORLEVEL%`/`$LASTEXITCODE` unless stdout/stderr is piped or the process is waited on explicitly:
> - PowerShell: `WorkshopVault.exe status --json | Out-String` or `$p = Start-Process .\WorkshopVault.exe -ArgumentList 'verify ...' -Wait -PassThru; $p.ExitCode`
> - `cmd.exe`: `start /wait "" WorkshopVault.exe status --json > status.json` (then inspect `%ERRORLEVEL%`)
>
> For exact exit-code scripting without `WinExe` behavior, use `WorkshopVault.Cli` directly (note that `WorkshopVault.Cli` rejects `--gui` with exit code `2`).

```powershell
# Local status, version, help, and licenses (no network required)
WorkshopVault.exe status
WorkshopVault.exe status --json
WorkshopVault.exe --version
WorkshopVault.exe --licenses
WorkshopVault.exe --help download

# Sign in (optional; public Workshop items that allow anonymous access work without signing in)
WorkshopVault.exe login --qr --remember
WorkshopVault.exe login --username <user> --remember
WorkshopVault.exe logout

# Inspect metadata, fetch full history, and search cached changelogs
WorkshopVault.exe details 2009463077
WorkshopVault.exe history 2009463077 --all --json > history.json
WorkshopVault.exe search 2009463077 "1.6" --from 2025-01-01

# Download latest or pinned revisions
WorkshopVault.exe download 2009463077 --latest --out D:\Mods
WorkshopVault.exe download 2009463077 --manifest 1234567890123456789 --template "{appid}/{id}-{title}-{manifest}" --basis D:\ExistingMod
WorkshopVault.exe download 2009463077 --index 2 --no-preserve-timestamps --ndjson

# Diff manifests, verify local files, and download collections
WorkshopVault.exe compare 2009463077 --base 1111111111111111111 --target 2222222222222222222 --max-paths 200
WorkshopVault.exe verify 2009463077 --manifest 2222222222222222222 --dir D:\Mods\2009463077-2222222222222222222 --check-extra
WorkshopVault.exe collection https://steamcommunity.com/sharedfiles/filedetails/?id=123456789 --download --out D:\Collection
```

### Global Flags

`--json`, `--ndjson`, `--account`, `--anonymous`, `--proxy <url>`, `--data-dir <dir>`, `--max-gb <n>` (default `64`), `--licenses`, `--version`, `--help`.

### Exit Codes

| Code | Meaning |
| ---: | --- |
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid arguments or usage error |
| `3` | Authentication required, expired, or access denied |
| `4` | Item or manifest not found / purged |
| `5` | Verification mismatch or integrity failure |
| `6` | Network error, timeout, or rate limit |
| `130` | Cancelled |

### Data & Settings Directories

| Platform | Default directory |
| --- | --- |
| Windows | `%LOCALAPPDATA%\WorkshopVault` |
| Linux | `$XDG_DATA_HOME/WorkshopVault` if absolute, otherwise `~/.local/share/WorkshopVault` |
| macOS | `~/Library/Application Support/WorkshopVault` |
| Android | App-private `Context.FilesDir/WorkshopVault` (downloads under app-private Downloads) |

`settings.json` always stays in the platform default directory. `--data-dir` isolates the cache, history, and saved-login scope for a single invocation. Run `WorkshopVault.Cli status --json` to inspect `dataDirectory` and `settingsPath`.

## Building & Testing

### Prerequisites

- **.NET 10 SDK** on Windows, Linux, or macOS for `WorkshopVault.Core`, `WorkshopVault.Cli`, and cross-platform test suites.
- **Windows** for the WPF desktop app (`WorkshopVault.App`), `WorkshopVault.App.Tests`, and full `WorkshopVault.sln` builds.
- **`maui-android` workload + JDK 21** for Android APK builds via `WorkshopVault.Mobile.sln` (kept separate from `WorkshopVault.sln` so desktop/Linux/macOS builds never fail without Android workloads).

### One-Command Verification

Run [`scripts/verify.ps1`](scripts/verify.ps1) to clear proxy variables, build `Debug` and `Release` with warnings as errors, run all test suites, execute CLI compliance smoke tests (`--version`, `--licenses`, `--gui`), validate [`.github/workflows/ci.yml`](.github/workflows/ci.yml) for duplicate YAML keys, run `git diff --check`, and verify repository Markdown relative links and English-doc purity:

```powershell
pwsh -NoProfile -File scripts/verify.ps1
```

### Manual Build, Test & Publish

Clear `http_proxy` / `https_proxy` before running tests so loopback HTTP tests are not routed through a proxy. On Windows, the full suite runs **687/687** tests across 4 projects (**568** Core + **79** App + **7** CLI + **33** Mobile.Core):

```powershell
# Windows: zero-warning Debug & Release builds + all 687 tests
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build
```

```sh
# Linux / macOS: headless CLI build + Core, CLI, and Mobile.Core tests
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release
```

```powershell
# Publish Windows single-file self-contained executable -> dist\WorkshopVault.exe (also supports -r win-arm64)
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# Publish cross-platform headless CLI (framework-dependent; also supports linux-arm64 / osx-x64)
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false -o dist-cli
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false -o dist-cli

# Build Android .NET 10 MAUI Release APK (requires maui-android workload + JDK 21; see WorkshopVault.Mobile.sln)
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true
```

## Architecture Overview

| Path | Responsibility |
| --- | --- |
| `src/WorkshopVault.Core/` | Pure `net10.0` core library: Steam session management, CM/CDN engine, legacy UGC downloader, history cache, Unicode normalization, and cross-platform `Auth/` credential stores |
| `src/WorkshopVault.App/` | `net10.0-windows` single-file `WinExe`: WPF Material Design 3 GUI + CLI host (`Cli/`, `Services/`, and `Settings/` remain pure `net10.0` and are source-linked by `WorkshopVault.Cli` and `WorkshopVault.Mobile.Core`) |
| `src/WorkshopVault.Cli/` | Cross-platform headless `net10.0` CLI host for Windows, Linux, and macOS |
| `src/WorkshopVault.Mobile.Core/` | Pure `net10.0` mobile core (`AndroidKeystoreCredentialStore`, `SafExportService`, async ViewModels, bundled licenses); included in `WorkshopVault.sln` |
| `src/WorkshopVault.Mobile/` | Android `.NET 10 MAUI` (`net10.0-android`, `UseMaterial3=true`) client and Android Keystore / SAF bridges; isolated in `WorkshopVault.Mobile.sln` |
| `tests/` | Four test suites: `WorkshopVault.Tests` (568), `WorkshopVault.App.Tests` (79), `WorkshopVault.Cli.Tests` (7), and `WorkshopVault.Mobile.Tests` (33) |
| `docs/` | Engineering documentation: [INVARIANTS.md](docs/INVARIANTS.md), [HANDOVER.md](docs/HANDOVER.md), [KNOWN_ISSUES.md](docs/KNOWN_ISSUES.md), and [AUDIT_LOG.md](docs/AUDIT_LOG.md) |

## Platform Support & Security Notes

- **Session-generation pinning**: Manifest requests, depot keys, CDN tokens, and chunk downloads share a single Steam connection lease. A retired session cannot issue requests over a replacement connection, and disconnects never silently downgrade an authenticated session to anonymous.
- **Fail-closed credential stores**: Passwords, tokens, and keys are never passed via `argv` or written to logs. With `login --remember`, the backend validates existing storage before prompting for credentials; unreadable records block overwrite until explicitly cleared via `logout`.
  - **Windows (DPAPI `CurrentUser`)**: Validates that linked directories are accessible; `logout` fails if the target path is inaccessible, a directory, or a reparse point, treating only confirmed absence as empty.
  - **Linux (Secret Service via `secret-tool`)**: Preserves exact path spellings, enforces valid UTF-8 within 65,536 bytes on lookup, requires a unique complete attribute block matching both service and account for automatic removal, and allows explicit `logout` to clear oversized entries when search confirms a match and `stderr` holds only complete metadata within the 132,096-byte capture cap.
  - **macOS (Keychain via `/usr/bin/security`)**: Resolves directory links and inspects volume rules via `statfs` / `pathconf` — using NFC on case-sensitive volumes, full Unicode case folding + NFC on case-insensitive APFS, and failing closed on case-insensitive HFS+ or unknown filesystems. Equivalent spellings share `steam-login-v2-*` keys, locks, and a one-way migration marker that disables fallback to legacy `steam-login-v1-*` keys.
  - **Android (Android Keystore)**: Hardware-backed AES-256-GCM encryption with AAD binding, sibling lock files, fail-closed `IPlatformCredentialStore` registration, and backup/cleartext traffic disabled.
- **Legacy UGC filename & ETag safety**: Sanitized filenames are checked with Unicode compatibility decomposition and full case folding (stripping ignorable/control code points); collisions with `.workshopvault-meta.json` or the `.wv-` prefix are rewritten to `item-{publishedFileId}.bin`. Only strong ASCII ETags qualify for `If-Range`; non-ASCII tags force a clean restart.
- **Windows console handle cleanup**: Dual-mode console cleanup inspects all three standard streams before closing any replacement handle, detaching only after every replacement closes cleanly.

See [docs/INVARIANTS.md](docs/INVARIANTS.md) for the complete concurrency, filesystem, and security invariants.

## Contributors & Acknowledgments

- **[Zhu555o](https://github.com/Zhu555o)** — Project Lead, product direction, licensing, and release management.
- **Antigravity** — AI co-author and multi-agent engineering swarm (RSC engine extraction and generalization, authentication/session state machine, cross-platform credential stores and headless CLI, WPF Material Design 3 UI redesign, Android MAUI architecture, CI/CD matrix, test suite, live anonymous end-to-end validation, and documentation).
- **Codex** — AI contributor and independent adversarial reviewer (multi-round read-only audits, Shift Left hardening fixes, cross-platform credential and Unicode 17.0 case-folding isolation, console handle and session-generation fixes, and regression test expansion).
- **Upstream & Third-Party Credits**:
  - **Touman Lin** — Original [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) Steam Connector (`connector/`, MIT License), preserved in [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt).
  - **SteamKit2 Contributors** — [SteamKit2 3.5.0](https://github.com/SteamRE/SteamKit) (GNU LGPL 2.1).
  - **QRCoder**, **protobuf-net**, **ZstdSharp.Port**, and **.NET / WPF / .NET MAUI** contributors.

## License & Compliance

WorkshopVault is licensed under the **MIT + No Capture License (`MITNC-1.1`)** (`SPDX-License-Identifier: LicenseRef-MITNC-1.1`; full text in [`LICENSE`](LICENSE)). This is a source-available license (not OSI Open Source): it grants MIT-style permissions to everyone except any Excluded Party defined in Section 2 of `LICENSE`, and reserves text-and-data-mining rights (including EU Directive 2019/790 Art. 4(3)).

Portions derived from [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) (`connector/`) remain attributed under their upstream **MIT License** (`Copyright (c) 2026 Touman Lin`), preserved in [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt). See [`notices/sources.txt`](notices/sources.txt) or run `WorkshopVault.exe --licenses` for all bundled third-party license notices.

### LGPL 2.1 Relinking

**SteamKit2 3.5.0** is licensed under **GNU LGPL 2.1** and is referenced unmodified as a NuGet dependency in `src/WorkshopVault.Core/WorkshopVault.Core.csproj`. Under LGPL 2.1, you may rebuild or relink WorkshopVault against a modified or replacement SteamKit2 library:

1. Build your replacement `SteamKit2` assembly targeting `net10.0` with a compatible public API surface.
2. In `src/WorkshopVault.Core/WorkshopVault.Core.csproj`, replace `<PackageReference Include="SteamKit2" Version="3.5.0" />` with `<Reference Include="SteamKit2"><HintPath>path\to\SteamKit2.dll</HintPath></Reference>` (or point to a local NuGet feed containing your replacement package).
3. Rebuild or republish the target entry point:
   - The single-file Windows executable bundles `SteamKit2`, so republish it after updating the reference:
     ```powershell
     dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
     ```
   - Framework-dependent builds keep `SteamKit2` in a separate assembly; rebuild either entry point as needed:
     ```powershell
     dotnet build src/WorkshopVault.App/WorkshopVault.App.csproj -c Release
     dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
     ```
