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
    6. git diff --check（工作区与暂存区空白/行尾/冲突标记检查）。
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
    throw 'Python interpreter not found on PATH (required for strict YAML duplicate-key validation).'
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

    Write-Host "`nAll WorkshopVault verification gates PASSED." -ForegroundColor Green
}
finally {
    Pop-Location
}
