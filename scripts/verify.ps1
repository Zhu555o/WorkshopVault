#!/usr/bin/env pwsh
<#
.SYNOPSIS
    WorkshopVault 仓内一键验收脚本（跨平台 pwsh 兼容）。
.DESCRIPTION
    依次执行：
    1. 清除当前进程代理环境变量（避免干扰本地环回 HTTP 测试）；
    2. Debug 与 Release 零警告构建（-p:TreatWarningsAsErrors=true）；
    3. 全量测试套件（Windows 跑 Core/App/CLI/Mobile 四套，Linux/macOS 跑 Core/CLI/Mobile 三套）；
    4. WorkshopVault.Cli 合规冒烟（--version、--licenses 全部许可标记、--gui 退出码 2）；
    5. .github/workflows/ci.yml 严格 YAML 解析与重复键检查；
    6. git diff --check（工作区与暂存区空白/行尾/冲突标记检查）；
    7. 仓内 Markdown 文档卫生校验（相对链接有效性、README.md 与 docs/releases/*.md 英文半段零中文/全角字符检查）。
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$SkipTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$onWindows = ($env:OS -eq 'Windows_NT') -or ($IsWindows -eq $true)

function Write-Step([string]$Message) {
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments
    )
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')"
    }
}

function Invoke-CapturedProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [string]$StdinText = $null
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    foreach ($arg in $Arguments) {
        [void]$psi.ArgumentList.Add($arg)
    }
    $psi.WorkingDirectory = $repoRoot
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    if ($null -ne $StdinText) {
        $psi.RedirectStandardInput = $true
    }

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        if ($null -ne $StdinText) {
            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $writer = [System.IO.StreamWriter]::new($proc.StandardInput.BaseStream, $utf8NoBom)
            $writer.Write($StdinText)
            $writer.Flush()
            $writer.Dispose()
        }
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdoutTask.GetAwaiter().GetResult()
            StdErr   = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $proc.Dispose()
    }
}

function Resolve-PythonCommand {
    $candidates = if ($onWindows) { @('python', 'python3') } else { @('python3', 'python') }
    foreach ($name in $candidates) {
        $cmd = Get-Command $name -ErrorAction SilentlyContinue
        if (-not $cmd) { continue }
        if ($onWindows -and $cmd.Source -like '*\WindowsApps\*') { continue }
        return $cmd.Source
    }
    throw 'Python interpreter not found on PATH (required for strict YAML and Markdown doc validation).'
}

Push-Location -LiteralPath $repoRoot
try {
    # 1. Clear proxy variables for loopback HTTP tests
    Write-Step 'Clearing proxy environment variables for current process'
    Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue

    # 2. Zero-warning Debug & Release builds
    if (-not $SkipBuild) {
        $buildTargets = if ($onWindows) {
            @('WorkshopVault.sln')
        } else {
            @(
                'src/WorkshopVault.Cli/WorkshopVault.Cli.csproj',
                'tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj',
                'tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj',
                'tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj'
            )
        }

        foreach ($config in @('Debug', 'Release')) {
            Write-Step "Building ($config, TreatWarningsAsErrors=true)"
            foreach ($target in $buildTargets) {
                Invoke-CheckedCommand -FilePath 'dotnet' -Arguments @(
                    'build', $target,
                    '-c', $config,
                    '-m:1',
                    '-nodeReuse:false',
                    '-p:TreatWarningsAsErrors=true'
                )
            }
        }
    }

    # 3. Run all applicable Release test suites
    if (-not $SkipTests) {
        $testProjects = if ($onWindows) {
            @(
                'tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj',
                'tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj',
                'tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj',
                'tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj'
            )
        } else {
            @(
                'tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj',
                'tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj',
                'tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj'
            )
        }

        foreach ($proj in $testProjects) {
            Write-Step "Running tests: $proj"
            Invoke-CheckedCommand -FilePath 'dotnet' -Arguments @(
                'test', $proj,
                '-c', 'Release',
                '--no-build'
            )
        }
    }

    # 4. WorkshopVault.Cli compliance smoke test
    Write-Step 'Running WorkshopVault.Cli compliance smoke tests (--version, --licenses, --gui)'
    $cliDll = Join-Path $repoRoot 'src/WorkshopVault.Cli/bin/Release/net10.0/WorkshopVault.Cli.dll'
    if (-not (Test-Path -LiteralPath $cliDll -PathType Leaf)) {
        throw "Built CLI assembly not found: $cliDll (run without -SkipBuild first)."
    }

    [xml]$props = Get-Content -LiteralPath 'Directory.Build.props' -Raw
    $versionNodes = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ -and $_.Trim() })
    if ($versionNodes.Count -ne 1) {
        throw "Expected exactly one <Version> in Directory.Build.props, found $($versionNodes.Count)."
    }
    $expectedVersion = "WorkshopVault $($versionNodes[0].Trim())"

    $verRes = Invoke-CapturedProcess -FilePath 'dotnet' -Arguments @($cliDll, '--version')
    if ($verRes.ExitCode -ne 0) {
        throw "--version exited with $($verRes.ExitCode). stderr: $($verRes.StdErr)"
    }
    if (-not [string]::IsNullOrWhiteSpace($verRes.StdErr)) {
        throw "--version produced unexpected stderr: $($verRes.StdErr)"
    }
    $actualVersion = $verRes.StdOut.Trim()
    if ($actualVersion -cne $expectedVersion) {
        throw "Expected --version '$expectedVersion', got '$actualVersion'."
    }
    Write-Host "  [OK] --version => $actualVersion"

    $licRes = Invoke-CapturedProcess -FilePath 'dotnet' -Arguments @($cliDll, '--licenses')
    if ($licRes.ExitCode -ne 0) {
        throw "--licenses exited with $($licRes.ExitCode). stderr: $($licRes.StdErr)"
    }
    if (-not [string]::IsNullOrWhiteSpace($licRes.StdErr)) {
        throw "--licenses produced unexpected stderr: $($licRes.StdErr)"
    }
    if ($licRes.StdOut.Length -lt 30000) {
        throw "Expected --licenses output >= 30000 chars, got $($licRes.StdOut.Length)."
    }

    $requiredMarkers = [System.Collections.Generic.List[string]]@(
        'MITNC-1.1',
        'Copyright (c) 2026 Zhu555o',
        'Touman Lin',
        'SteamKit2',
        'LICENSE.txt'
    )
    Get-ChildItem -LiteralPath 'notices' -Filter '*.txt' -File | Sort-Object Name | ForEach-Object {
        $requiredMarkers.Add($_.Name)
    }
    foreach ($marker in $requiredMarkers) {
        if (-not $licRes.StdOut.Contains($marker, [System.StringComparison]::Ordinal)) {
            throw "Missing required license/notice marker '$marker' in --licenses output."
        }
    }
    Write-Host "  [OK] --licenses => $($licRes.StdOut.Length) chars, $($requiredMarkers.Count)/$($requiredMarkers.Count) markers, empty stderr"

    $guiRes = Invoke-CapturedProcess -FilePath 'dotnet' -Arguments @($cliDll, '--gui')
    if ($guiRes.ExitCode -ne 2) {
        throw "Expected WorkshopVault.Cli --gui exit code 2, got $($guiRes.ExitCode)."
    }
    Write-Host '  [OK] --gui => exit code 2'

    # 5. Strict YAML parse & duplicate-key check on .github/workflows/ci.yml
    Write-Step 'Validating .github/workflows/ci.yml (strict YAML + duplicate key rejection)'
    $pythonExe = Resolve-PythonCommand
    $yamlValidator = @'
import pathlib, sys
try:
    import yaml
except ImportError as exc:
    sys.stderr.write(f"PyYAML is required for strict YAML validation (pip install pyyaml): {exc}\n")
    sys.exit(2)

class UniqueKeySafeLoader(yaml.SafeLoader):
    pass

def construct_mapping_no_duplicates(loader, node, deep=False):
    mapping = {}
    for key_node, value_node in node.value:
        key = loader.construct_object(key_node, deep=deep)
        if key in mapping:
            mark = key_node.start_mark
            raise ValueError(f"Duplicate YAML key {key!r} at line {mark.line + 1}, column {mark.column + 1}")
        mapping[key] = loader.construct_object(value_node, deep=deep)
    return mapping

UniqueKeySafeLoader.add_constructor(
    yaml.resolver.BaseResolver.DEFAULT_MAPPING_TAG,
    construct_mapping_no_duplicates,
)

path = pathlib.Path(sys.argv[1])
text = path.read_text(encoding="utf-8")
doc = yaml.load(text, Loader=UniqueKeySafeLoader)
if not isinstance(doc, dict):
    raise ValueError(f"Expected top-level YAML mapping in {path}")
print(f"YAML OK ({path}, {len(doc)} top-level keys, PyYAML {yaml.__version__})")
'@
    $yamlRes = Invoke-CapturedProcess -FilePath $pythonExe -Arguments @('-', '.github/workflows/ci.yml') -StdinText $yamlValidator
    if ($yamlRes.ExitCode -ne 0) {
        throw "Strict YAML validation failed:`n$($yamlRes.StdErr)$($yamlRes.StdOut)"
    }
    Write-Host "  [OK] $($yamlRes.StdOut.Trim())"

    # 6. git diff --check (working tree + staged index)
    Write-Step 'Running git diff --check (working tree & index)'
    $diffRes = Invoke-CapturedProcess -FilePath 'git' -Arguments @('diff', '--check')
    if ($diffRes.ExitCode -ne 0 -or -not [string]::IsNullOrWhiteSpace($diffRes.StdOut)) {
        throw "git diff --check failed:`n$($diffRes.StdOut)$($diffRes.StdErr)"
    }
    $cachedDiffRes = Invoke-CapturedProcess -FilePath 'git' -Arguments @('diff', '--cached', '--check')
    if ($cachedDiffRes.ExitCode -ne 0 -or -not [string]::IsNullOrWhiteSpace($cachedDiffRes.StdOut)) {
        throw "git diff --cached --check failed:`n$($cachedDiffRes.StdOut)$($cachedDiffRes.StdErr)"
    }
    Write-Host '  [OK] git diff --check passed'

    # 7. Repository Markdown doc hygiene (relative links + zero-CJK purity on README.md & release English halves)
    Write-Step 'Validating repository Markdown docs: relative links, README.md zero-CJK purity'
    $docValidator = @'
import pathlib, re, sys
from urllib.parse import unquote

repo_root = pathlib.Path.cwd().resolve()
md_files = [
    repo_root / "AGENTS.md",
    repo_root / "README.md",
    repo_root / "README.zh-CN.md",
]
docs_dir = repo_root / "docs"
if docs_dir.is_dir():
    md_files.extend(sorted(docs_dir.rglob("*.md")))

missing_docs = [str(p.relative_to(repo_root)) for p in md_files if not p.is_file()]
if missing_docs:
    sys.stderr.write(f"Missing expected documentation file(s): {', '.join(missing_docs)}\n")
    sys.exit(1)

fenced_re = re.compile(r"(?ms)^[ \t]*(`{3,}|~{3,})[^\n]*\n.*?^[ \t]*\1[ \t]*$")
inline_code_re = re.compile(r"`[^`\n]+`")
link_re = re.compile(r"(?<!!)\[[^\]]*\]\(([^)\n]+)\)")
cjk_fullwidth_re = re.compile(r"[\u4e00-\u9fff\u3000-\u303f\uff00-\uffef]")
local_leak_re = re.compile(r"(?:[A-Za-z]:[/\\]Users[/\\][^\s`\"'<>]+|\.gemini[/\\])", re.I)
divider_re = re.compile(r"(?m)^---\s*$")

errors = []
checked_links = 0

for md_path in md_files:
    rel_md = md_path.relative_to(repo_root).as_posix()
    raw = md_path.read_text(encoding="utf-8")
    for leak in local_leak_re.finditer(raw):
        line_no = raw.count("\n", 0, leak.start()) + 1
        errors.append(f"{rel_md}:{line_no}: disallowed local machine/user path literal detected")
        break
    stripped = fenced_re.sub(lambda m: "\n" * m.group(0).count("\n"), raw)
    stripped = inline_code_re.sub("", stripped)
    for match in link_re.finditer(stripped):
        target = match.group(1).strip()
        if not target:
            continue
        if target.startswith("<") and ">" in target:
            target = target[1:target.index(">")].strip()
        else:
            target = target.split()[0].strip()
        lower = target.lower()
        if (
            target.startswith("#")
            or lower.startswith("http://")
            or lower.startswith("https://")
            or lower.startswith("mailto:")
            or lower.startswith("file://")
        ):
            continue
        file_part = target.split("#", 1)[0].strip()
        if not file_part:
            continue
        checked_links += 1
        candidate = (md_path.parent / unquote(file_part)).resolve()
        if not candidate.exists():
            line_no = stripped.count("\n", 0, match.start()) + 1
            errors.append(f"{rel_md}:{line_no}: broken relative link '{target}' -> '{candidate}'")

def check_zero_cjk(path: pathlib.Path, text: str, scope: str) -> None:
    rel = path.relative_to(repo_root).as_posix()
    for match in cjk_fullwidth_re.finditer(text):
        line_no = text.count("\n", 0, match.start()) + 1
        ch = match.group(0)
        errors.append(f"{rel}:{line_no}: disallowed CJK/fullwidth char {ch!r} (U+{ord(ch):04X}) in {scope}")
        break

readme_path = repo_root / "README.md"
check_zero_cjk(readme_path, readme_path.read_text(encoding="utf-8"), "README.md")

release_files = sorted((docs_dir / "releases").glob("*.md")) if (docs_dir / "releases").is_dir() else []
for rel_path in release_files:
    rel_text = rel_path.read_text(encoding="utf-8")
    en_half = divider_re.split(rel_text, maxsplit=1)[0]
    check_zero_cjk(rel_path, en_half, "English release notes section")

if errors:
    for err in errors:
        sys.stderr.write(f"DOC GATE ERROR: {err}\n")
    sys.exit(1)

print(
    f"Docs OK ({len(md_files)} markdown files, {checked_links} relative links verified, "
    f"README.md + {len(release_files)} release English section(s) 0 CJK/fullwidth)"
)
'@
    $docRes = Invoke-CapturedProcess -FilePath $pythonExe -Arguments @('-') -StdinText $docValidator
    if ($docRes.ExitCode -ne 0) {
        throw "Markdown doc hygiene check failed:`n$($docRes.StdErr)$($docRes.StdOut)"
    }
    Write-Host "  [OK] $($docRes.StdOut.Trim())"

    Write-Host "`nAll WorkshopVault verification gates PASSED." -ForegroundColor Green
}
finally {
    Pop-Location
}
