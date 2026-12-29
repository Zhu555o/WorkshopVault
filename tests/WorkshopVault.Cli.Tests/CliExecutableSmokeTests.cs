using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkshopVault.App.Cli;
using WorkshopVault.Core.Auth;
using Xunit;

namespace WorkshopVault.Cli.Tests;

public sealed class CliExecutableSmokeTests : IDisposable
{
    private readonly DirectoryInfo _dataDir = Directory.CreateTempSubdirectory("wv-cli-smoke-");

    public void Dispose() => _dataDir.Delete(recursive: true);

    private static (int ExitCode, string StdOut, string StdErr) RunCliProcess(params string[] args)
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "WorkshopVault.Cli.dll");
        Assert.True(File.Exists(dllPath), $"Expected WorkshopVault.Cli.dll at {dllPath}");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        psi.ArgumentList.Add(dllPath);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(15_000), "WorkshopVault.Cli timed out.");
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    [Fact]
    public void VersionFlag_ExitsZeroAndPrintsVersion()
    {
        var (exitCode, stdout, stderr) = RunCliProcess("--version");
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("WorkshopVault ", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void HelpFlag_ExitsZeroAndPrintsUsage()
    {
        var (exitCode, stdout, stderr) = RunCliProcess("--help");
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("Usage:", stdout);
        Assert.Contains("download", stdout);
        Assert.Contains("https://github.com/Zhu555o/WorkshopVault", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void LicensesFlag_ExitsZeroAndIncludesRequiredNotices()
    {
        var (exitCode, stdout, stderr) = RunCliProcess("--licenses");
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains("MITNC-1.1", stdout);
        Assert.Contains("Copyright (c) 2026 Zhu555o", stdout);
        Assert.Contains("rimarcho-mit.txt", stdout);
        Assert.Contains("Touman Lin", stdout);
        Assert.Contains("SteamKit2", stdout);
        Assert.Contains("LGPL 2.1", stdout);
        Assert.Contains("QRCoder", stdout);
        Assert.Equal(string.Empty, stderr);
    }

    [Fact]
    public void StatusJson_ExitsZeroWithValidEnvelopeAndCredentialBackend()
    {
        var (exitCode, stdout, stderr) = RunCliProcess("status", "--json", "--data-dir", _dataDir.FullName);
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Empty, stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("status", root.GetProperty("command").GetString());

        var data = root.GetProperty("data");
        Assert.Equal(Path.GetFullPath(_dataDir.FullName), data.GetProperty("dataDirectory").GetString());
        Assert.Equal(CredentialStoreFactory.DefaultBackendName, data.GetProperty("credentialBackend").GetString());
    }

    [Fact]
    public void GuiFlag_IsRejectedByHeadlessCli()
    {
        var (exitCode, _, stderr) = RunCliProcess("--gui");
        Assert.Equal(CliExitCodes.Usage, exitCode);
        Assert.Contains("--gui", stderr);
    }
}
