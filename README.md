# WorkshopVault

[English](README.md) | [简体中文](README.zh-CN.md) | [Engineering Handover (`docs/HANDOVER.md`)](docs/HANDOVER.md) | [Known Issues (`docs/KNOWN_ISSUES.md`)](docs/KNOWN_ISSUES.md) | [Audit Log (`docs/AUDIT_LOG.md`)](docs/AUDIT_LOG.md)

A standalone Steam Workshop historical version browser, manifest diff viewer, and downloader built on `.NET 10` — featuring a single-file dual-mode Windows executable (`WorkshopVault.exe`, pure-WPF **Material Design 3** desktop GUI + CLI), a cross-platform headless CLI (`WorkshopVault.Cli`), and a **.NET 10 MAUI Material Design 3** Android client (`WorkshopVault.Mobile`). Extracted and generalized from the RimArcho Steam Connector (RSC) download engine.

> [!WARNING]
> **AI-Generated Content Notice (AI 创作警告)**
>
> Substantial portions of this repository — including the generalized SteamKit2 engine refactoring, authentication/session state machine, WPF Material Design 3 desktop UI, CLI, automated test suite, and documentation — were authored and reviewed with AI assistance (**Antigravity** / Gemini multi-agent swarm and **Codex** / GPT-6.3-Astra) under human direction.
>
> - All seven [Round 5 fixes](docs/HANDOVER.md#72-round-5) (R5-H01 through R5-L03), all confirmed findings from [Review Rounds 1–4](docs/HANDOVER.md#73-review-round-1), and all five `r5-review-07` boundary findings (`R5F-H01`–`R5F-M02`) are fixed and archived in [docs/AUDIT_LOG.md](docs/AUDIT_LOG.md).
> - Windows Release passed **687/687** offline tests (568 Core + 79 App + 7 CLI + 33 Mobile.Core). Earlier checks covered desktop layouts with synthetic data and **anonymous live E2E tests** against the Steam Workshop (covering Harmony history/search/diff/delta-reuse download/verify, 100+ item collections, batch downloads, and legacy `file_url` UGC downloads).
> - **Authenticated live end-to-end validation (real Steam accounts, Steam Guard, DPAPI persistence, and private/friends-only items), native APFS / live Linux & macOS keyring tests, and real Android 11+ device verification (AndroidKeyStore, SAF export, M3 rendering) still require manual runs on real hosts.**
> - Please review the source code, verify release SHA-256 checksums, and use Steam account credentials and downloaded artifacts at your own discretion.

## Features

- **Universal Steam Workshop support**: Automatically resolves `consumer_appid` and workshop depots for any Steam Workshop game, supports Workshop Collections batch downloads, and supports legacy non-depot `file_url` UGC items (with `If-Range` resume tied to the original and final URL digests, partial-file integrity checks, and HTTPS downgrade protection). Legacy downloads check sanitized names using Unicode compatibility decomposition and full case folding. Matches for `.workshopvault-meta.json` and the `.wv-` prefix become `item-{publishedFileId}.bin`. Other names keep their sanitized spelling. Only strong ASCII ETags qualify for `If-Range`. A non-ASCII tag forces a full restart.
- **High-speed RSC download engine**: CM server cache (`DirectoryCache`), HTTPS-only CDN pool with EWMA latency scoring (`CdnPool`), lazy CDN auth tokens (`ServerAccess`), adaptive 4–24 chunk concurrency window (`TransferWindow`), anonymous single-flight LRU cache (`PublicCache`), exclusive-locked `.partial` resume (`PartialStore`), delta chunk reuse from existing local directories, and SHA-1 integrity + path-traversal/symlink safety (`FileMaterializer`).
- **Full change history & strict manifest pinning**: Paginated `GetChangeHistory` with a local SHA-256-sealed history cache (`<data-dir>/history`), BBCode stripping, instant search, JSON export, and strict `manifest_id` pinning (never silently falls back to `latest`).
- Manifest requests, depot keys, CDN tokens and downloads share one Steam connection. A retired session cannot send its requests over a replacement connection.
- **Manifest diff**: Compare any two historical manifests with Added / Modified / Removed counts, estimated incremental download size, and filterable file paths.
- **Cross-platform headless CLI**: In addition to the Windows dual-mode `WorkshopVault.exe` (`win-x64` / `win-arm64`), `src/WorkshopVault.Cli/` builds a WPF-free `net10.0` CLI (`WorkshopVault.Cli`) targeting Windows (DPAPI), Linux (`linux-x64` / `linux-arm64`, Secret Service via `secret-tool`), and macOS (`osx-arm64` / `osx-x64`, Keychain via `/usr/bin/security`).
- **Revision modification timestamps preserved by default**: Downloaded files, `.workshopvault-meta.json`, and item subdirectories preserve the Workshop revision timestamp (Depot: revision `UpdatedAt` with `DepotManifest.CreationTime` UTC fallback; Legacy `file_url`: HTTP `Last-Modified` with `TimeUpdated` fallback) using handle-based, symlink-safe writes. Enabled by default and configurable via Settings or CLI `--preserve-timestamps` / `--no-preserve-timestamps`. On Android, app-private downloads preserve original revision timestamps while SAF shared-folder exports use the export time due to Android's read-only `COLUMN_LAST_MODIFIED`.
- **Android `.NET 10 MAUI` Material Design 3 client**: `src/WorkshopVault.Mobile/` (`WorkshopVault.Mobile.sln`, `net10.0-android`, `UseMaterial3=true`) and its pure-`net10.0` shared core `src/WorkshopVault.Mobile.Core/` deliver 5-tab Material Design 3 mobile navigation (History, Diff, Collections, Queue, Settings & About), hardware-backed Android Keystore (AES-256-GCM) fail-closed credential storage, Android 11+ Scoped Storage app-private downloads, and Storage Access Framework (SAF) shared-folder export with zero external storage permissions.
- **Anonymous & authenticated Steam sessions**: Anonymous by default; optional QR code login or username/password + Steam Guard (Email, TOTP, mobile confirmation) persisted via native OS credential stores (Windows DPAPI `CurrentUser` / Linux Secret Service / macOS Keychain; fail-closed if unavailable). Authenticated sessions work across **all** operations (`details`, `collection`, `history`, `compare`, `download`, `verify`) and never silently downgrade to anonymous on disconnect.
- With `login --remember`, the backend checks storage before requesting a password or QR approval. An unreadable record blocks replacement. Use `logout` to remove it explicitly.
  - **Windows** checks that linked DPAPI directories are accessible. Logout reports an error if the path is inaccessible, a directory or a reparse point. Only confirmed absence counts as an empty store.
  - **Linux** keeps path spellings distinct. A lookup must be valid UTF-8 and fit in 65,536 bytes including trailing whitespace. Automatic removal requires matching credentials and exactly one complete `secret-tool search --all` attribute block matching the service and account. Explicit logout clears all matching unlocked entries. It can remove oversized secrets even when stdout is truncated, provided the search confirms a match and stderr contains only complete metadata within the 132,096-byte capture limit.
  - **macOS** stores active logins under `steam-login-v2-*` after resolving links. Each path segment uses NFC on a case-sensitive parent volume and full Unicode case folding with NFC on a case-insensitive one. Equivalent spellings share the v2 key, lock and retirement marker. A private marker permanently disables fallback after migration. It records only original-spelling `steam-login-v1-*` keys before deletion so logout can retry failed cleanup through another alias.
- On Windows, console cleanup checks all three standard streams before closing any replacement handle. A failed read keeps the handles open. The host detaches only after every replacement closes successfully.
- **Dual-mode single-file executable**:
  - **Material Design 3 Desktop GUI** (no arguments or `--gui` / `-g`): Windows 11 native dark titlebar, left M3 Navigation Rail, top search pill, Hero summary card with Assist Chips, master-detail History + Changelog Reader, Diff view, Collection batch view, and tonal Download Queue cards.
  - **Scriptable CLI** (any command): Clean `--json` and `--ndjson` output modes for automation.

## Download

Grab the latest Windows single-file self-contained binaries (`WorkshopVault.exe`, `WorkshopVault-win-arm64.exe` + `.sha256`), cross-platform framework-dependent CLI archives (`workshopvault-cli-{linux-x64,linux-arm64,osx-arm64,osx-x64}.tar.gz` + `.sha256`, requiring the .NET 10 runtime), and the Android Material Design 3 APK (`WorkshopVault-android.apk` + `.sha256`) from [**GitHub Releases**](https://github.com/Zhu555o/WorkshopVault/releases).

## Desktop GUI

Double-click `WorkshopVault.exe` (or run `WorkshopVault.exe --gui`):

1. **历史版本 (Version History)**: Paste any Workshop item URL or numeric ID, search cached history, fetch full history, read BBCode-stripped changelogs, batch-download multiple checked revisions, compare 2 checked revisions, or verify a local directory.
2. **版本对比 (Manifest Diff)**: Pick or paste any two Manifest IDs (with one-click swap) to inspect Added / Modified / Removed files and estimated incremental bytes.
3. **合集批量 (Collections)**: Load a Workshop collection URL/ID, jump straight into any child item's history, or batch-download selected items.
4. **下载队列 (Download Queue)**: Monitor phase, progress bar, speed, and reused-chunk savings on individual M3 cards; open output folders, retry failed transfers, or cancel active jobs.
5. **设置与关于 (Settings & About)**: Configure output directory, folder naming templates (`{id}`, `{title}`, `{manifest}`, `{date}`, `{appid}` + `/` subfolders) with live preview, concurrency & safety limits, delta reuse basis directory, proxy, `.workshopvault-meta.json` sidecar toggle, cache cleanup, bundled license notices, and the About tab with the GitHub repository link.

## Data and settings

Both entry points use the following default data directories.

| Platform | Default directory |
| --- | --- |
| Windows | `%LOCALAPPDATA%\WorkshopVault` |
| Linux | `$XDG_DATA_HOME/WorkshopVault` when the variable is an absolute path, otherwise `~/.local/share/WorkshopVault` |
| macOS | `~/Library/Application Support/WorkshopVault` |

`settings.json` stays in the default directory. `--data-dir` changes the cache, history and saved-login scope for the command. Run `WorkshopVault.Cli status --json` to check `dataDirectory` and `settingsPath`.

## CLI Usage

> **Note (Windows `WinExe`)**: Because `WorkshopVault.exe` targets the Windows GUI subsystem (avoiding a flashing console window on double-click), `cmd.exe` and PowerShell return immediately without waiting or updating `%ERRORLEVEL%`/`$LASTEXITCODE` unless stdout/stderr is piped/redirected or explicitly waited on:
> - PowerShell: `WorkshopVault.exe status --json | Out-String` or `$p = Start-Process .\WorkshopVault.exe -ArgumentList 'verify ...' -Wait -PassThru; $p.ExitCode`
> - `cmd.exe`: `start /wait "" WorkshopVault.exe status --json > status.json` (then check `%ERRORLEVEL%`)

```powershell
# Local status, version, help, licenses (no network required)
WorkshopVault.exe status
WorkshopVault.exe status --json
WorkshopVault.exe --version
WorkshopVault.exe --licenses
WorkshopVault.exe --help download

# Sign in (optional; anonymous mode works for public Workshop items that allow it)
WorkshopVault.exe login --qr --remember
WorkshopVault.exe login --username <user> --remember
WorkshopVault.exe logout

# Inspect, history, search
WorkshopVault.exe details 2009463077
WorkshopVault.exe history 2009463077 --all --json > history.json
WorkshopVault.exe search 2009463077 "1.6" --from 2025-01-01

# Download latest or pinned revision
WorkshopVault.exe download 2009463077 --latest --out D:\Mods
WorkshopVault.exe download 2009463077 --manifest 1234567890123456789 --template "{appid}/{id}-{title}-{manifest}" --basis D:\ExistingMod
WorkshopVault.exe download 2009463077 --index 2 --no-preserve-timestamps --ndjson

# Diff, verify, collections
WorkshopVault.exe compare 2009463077 --base 1111111111111111111 --target 2222222222222222222 --max-paths 200
WorkshopVault.exe verify 2009463077 --manifest 2222222222222222222 --dir D:\Mods\2009463077-2222222222222222222 --check-extra
WorkshopVault.exe collection https://steamcommunity.com/sharedfiles/filedetails/?id=123456789 --download --out D:\Collection
```

### Global Flags

`--json`, `--ndjson`, `--account`, `--anonymous`, `--proxy <url>`, `--data-dir <dir>`, `--max-gb <n>`.

### Exit Codes

| Code | Meaning |
| ---: | --- |
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid arguments / usage error |
| `3` | Authentication required, expired, or access denied |
| `4` | Item or manifest not found / purged |
| `5` | Verification mismatch or integrity failure |
| `6` | Network error, timeout, or rate limit |
| `130` | Cancelled |

## Build, Test & Publish

Use the **.NET 10 SDK** on Windows, Linux or macOS for the headless CLI and Core tests. The WPF desktop app, App tests and full solution require Windows. The single-file desktop release targets Windows x64.

```sh
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release
```

```powershell
# Build and test all 687 cases (568 Core + 79 App + 7 CLI + 33 Mobile)
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build

# Single-file self-contained Release executable -> dist\WorkshopVault.exe (also supports -r win-arm64)
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# Cross-platform headless CLI (framework-dependent; also supports linux-arm64 / osx-x64)
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained

# Android .NET 10 MAUI Material Design 3 Release APK (requires maui-android workload + JDK 21; see WorkshopVault.Mobile.sln)
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true
```

See [docs/HANDOVER.md](docs/HANDOVER.md) for architecture details, concurrency invariants, offline publish tips, and maintenance guidance.

## Contributors & Acknowledgments

- **[Zhu555o](https://github.com/Zhu555o)** — Project Lead, Product Direction, Licensing & Release Management.
- **Antigravity (Google DeepMind AI Assistant)** — AI Co-Author & Multi-Agent Engineering Swarm (RSC engine extraction & generalization, authentication/session state machine, cross-platform credential stores & headless CLI, pure-WPF Material Design 3 UI redesign, CI/CD workflow, original test suite, live anonymous E2E & multi-round independent code/visual review, orchestration & documentation).
- **Codex (OpenAI Codex / GPT-6.3-Astra)** — AI Contributor & Independent Reviewer (multi-round adversarial read-only audits, Round 5 & Review Rounds 1–4 Shift Left hardening fixes, cross-platform credential store & Unicode 17.0 case-folding isolation, console handle & Steam generation-binding fixes, and regression test expansion to 446 cases).
- **Upstream & Third-Party Credits**:
  - **Touman Lin** — Original [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) Steam Connector (`connector/`, MIT License), preserved in [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt).
  - **SteamKit2 Contributors** — [SteamKit2 3.5.0](https://github.com/SteamRE/SteamKit) (GNU LGPL 2.1).
  - **QRCoder**, **protobuf-net**, **ZstdSharp.Port**, and **.NET / WPF** contributors.

## Licensing & LGPL 2.1 Relinking

WorkshopVault is licensed under the **MIT + No Capture License (`MITNC-1.1`)** (`SPDX-License-Identifier: LicenseRef-MITNC-1.1`; see [`LICENSE`](LICENSE)). This is a source-available license (not OSI Open Source): it grants MIT-style permissions to everyone except any Excluded Party defined in Section 2 of `LICENSE`, and reserves text-and-data-mining rights (including EU Directive 2019/790 Art. 4(3)).

Portions derived from [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) (`connector/`) remain attributed under their upstream **MIT License** (`Copyright (c) 2026 Touman Lin`), preserved in [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt). See [`notices/sources.txt`](notices/sources.txt) (or run `WorkshopVault.exe --licenses`) for all bundled license and third-party notices.

**SteamKit2 3.5.0** is licensed under **GNU LGPL 2.1** and is referenced unmodified as a NuGet dependency (`src/WorkshopVault.Core/WorkshopVault.Core.csproj`). Under LGPL 2.1, you may rebuild or relink WorkshopVault against a modified or replacement SteamKit2 library:

1. Build your replacement `SteamKit2` assembly (matching the `net10.0` target framework and public API surface).
2. In `src/WorkshopVault.Core/WorkshopVault.Core.csproj`, replace `<PackageReference Include="SteamKit2" Version="3.5.0" />` with `<Reference Include="SteamKit2"><HintPath>path\to\SteamKit2.dll</HintPath></Reference>` (or point to a local NuGet feed with your replacement package version).
3. The single-file Windows executable bundles SteamKit2. Rebuild and republish it after changing the reference.
   ```powershell
   dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
   ```
   Framework-dependent builds keep SteamKit2 in a separate assembly. Build either entry point as needed.
   ```powershell
   dotnet build src/WorkshopVault.App/WorkshopVault.App.csproj -c Release
   dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
   ```
