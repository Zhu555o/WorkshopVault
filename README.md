# WorkshopVault

Steam Workshop version vault for Windows — a single dual-mode `.NET 10` executable (`WorkshopVault.exe`) that provides both a modern WPF desktop GUI and a scriptable CLI for querying Workshop metadata, browsing and searching full change histories, diffing manifests, downloading pinned historical revisions with chunk-level delta reuse, verifying local directories, and batch-processing collections.

## Features

- **Any Steam Workshop game** (Depot manifests + legacy UGC `file_url` downloads)
- **Anonymous & authenticated Steam sessions**: QR code login (mobile app) and username/password + Steam Guard (email, TOTP, mobile confirmation), persisted with Windows DPAPI (`CurrentUser`)
- **Full change history timeline**: incremental local cache (`%LOCALAPPDATA%\WorkshopVault\history`), BBCode stripping, instant search, JSON export
- **Manifest diff**: Added / Modified / Removed summary, estimated incremental download bytes, filterable file list
- **Pinned-manifest downloads & verification**: resume partial transfers, reuse chunks from sibling versions or a basis directory, optional `.workshopvault-meta.json` sidecar, SHA-1/SHA-256 verification
- **Collections**: inspect child items and batch download or jump into any item's history
- **Dual-mode single-file executable**: launches the GUI with no args (or `--gui` / `-g`); runs the CLI for any command while keeping redirected stdout/stderr clean for `--json` and `--ndjson`

## Desktop GUI

Run `WorkshopVault.exe` (or `WorkshopVault.exe --gui`).

1. **历史版本时间线**: Query any item ID/URL, filter cached history, fetch full history, inspect BBCode-stripped changelogs, batch-download checked revisions, compare exactly 2 checked versions, or verify a local folder.
2. **版本差异对比 (Diff)**: Compare any two Manifest IDs with Added/Modified/Removed badges and path filtering.
3. **合集批量**: Load a Workshop collection URL/ID, inspect child item histories, or batch-download selected items.
4. **下载队列**: Track phase, percentage, speed, reused-chunk savings, cancel, retry, clear completed items, and open output folders.
5. **设置与许可证**: Configure output directory, folder template presets (with live preview), concurrency, size/file safety limits, basis folder, proxy, sidecar toggle, cache cleanup, and bundled licenses.

Preferences are persisted to `%LOCALAPPDATA%\WorkshopVault\settings.json`.

## CLI Usage

> **Note (Windows `WinExe`)**: Because `WorkshopVault.exe` uses the GUI subsystem (no console flash when double-clicked), `cmd.exe` and PowerShell return to the prompt immediately without waiting or updating `%ERRORLEVEL%`/`$LASTEXITCODE` unless stdout/stderr is redirected/piped or the process is explicitly waited on:
> - PowerShell: `WorkshopVault.exe status --json | Out-String` or `$p = Start-Process .\WorkshopVault.exe -ArgumentList 'verify ...' -Wait -PassThru; $p.ExitCode`
> - `cmd.exe`: `start /wait "" WorkshopVault.exe status --json > status.json` (then inspect `%ERRORLEVEL%`)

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
WorkshopVault.exe download 2009463077 --index 2 --ndjson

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

Requires the **.NET 10 SDK** on Windows x64.

```powershell
# Build & test everything
dotnet build WorkshopVault.sln
dotnet test WorkshopVault.sln

# Single-file self-contained Release executable -> dist\WorkshopVault.exe
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
```

## Licensing & LGPL 2.1 Relinking

WorkshopVault is licensed under the **MIT + No Capture License (`MITNC-1.1`)** (`SPDX-License-Identifier: LicenseRef-MITNC-1.1`; see [`LICENSE`](LICENSE)). This is a source-available license (not OSI Open Source): it grants MIT-style permissions to everyone except any Excluded Party defined in Section 2 of `LICENSE`, and reserves text-and-data-mining rights (including EU Directive 2019/790 Art. 4(3)).

Portions derived from [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) (`connector/`) remain attributed under their upstream **MIT License** (`Copyright (c) 2026 Touman Lin`), preserved in [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt). See [`notices/sources.txt`](notices/sources.txt) (or run `WorkshopVault.exe --licenses`) for all bundled license and third-party notices.

**SteamKit2 3.5.0** is licensed under **GNU LGPL 2.1** and is referenced unmodified as a NuGet dependency (`src/WorkshopVault.Core/WorkshopVault.Core.csproj`). Under LGPL 2.1, you may rebuild or relink WorkshopVault against a modified or replacement SteamKit2 library:

1. Build your replacement `SteamKit2` assembly (matching the `net10.0` target framework and public API surface).
2. In `src/WorkshopVault.Core/WorkshopVault.Core.csproj`, replace `<PackageReference Include="SteamKit2" Version="3.5.0" />` with a `<Reference Include="SteamKit2"><HintPath>path\to\SteamKit2.dll</HintPath></Reference>` (or point to a local NuGet feed with your replacement package version).
3. Rebuild and publish:
   ```powershell
   dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
   ```
   Or build framework-dependent without bundling into a single file:
   ```powershell
   dotnet build src/WorkshopVault.App/WorkshopVault.App.csproj -c Release
   ```
