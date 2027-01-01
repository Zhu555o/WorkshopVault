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
        WaitForExitOrKill(proc, 15_000);
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    private static void WaitForExitOrKill(Process proc, int timeoutMs)
    {
        if (proc.WaitForExit(timeoutMs)) return;
        Terminate(proc);
        throw new TimeoutException("WorkshopVault.Cli timed out.");
    }

    private static void Terminate(Process proc)
    {
        if (proc.HasExited) return;
        try { proc.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (proc.HasExited) { }
        Assert.True(proc.WaitForExit(5000), "Unable to terminate hung CLI process.");
    }

    private static async Task AwaitPasswordPromptAsync(StreamReader reader, CancellationToken ct)
    {
        var prompt = new StringBuilder();
        var buffer = new char[256];
        while (!prompt.ToString().Contains("Steam password for alice: ", StringComparison.Ordinal))
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct);
            Assert.True(read > 0, $"CLI exited before reaching the password prompt. {prompt}");
            prompt.Append(buffer, 0, read);
        }
    }

    [Fact]
    public async Task Timeout_KillsChildWaitingForPasswordOnOpenPipe()
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "WorkshopVault.Cli.dll"), "login", "--username", "alice", "--json" }
        };
        using var proc = Process.Start(psi)!;
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await AwaitPasswordPromptAsync(proc.StandardError, startup.Token);
            Assert.Throws<TimeoutException>(() => WaitForExitOrKill(proc, 500));
            Assert.True(proc.HasExited);
        }
        finally
        {
            Terminate(proc);
        }
    }

    [Fact]
    public async Task RedirectedJson_ReadsFromUnixTerminalOrWindowsPipe()
    {
        // script allocates a real TTY for stdin and stderr. Enter an empty password so
        // the child exits locally without ever starting a Steam connection.
        var windows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo(windows ? "dotnet" : "/usr/bin/script")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        const string command = "dotnet WorkshopVault.Cli.dll login --username alice --json | cat";
        string[] args = windows
            ? ["WorkshopVault.Cli.dll", "login", "--username", "alice", "--json"]
            : OperatingSystem.IsMacOS()
            ? ["-q", "/dev/null", "/bin/sh", "-c", command]
            : ["-q", "-c", command, "/dev/null"];
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await AwaitPasswordPromptAsync(windows ? proc.StandardError : proc.StandardOutput, timeout.Token);
            await proc.StandardInput.WriteAsync(windows ? "\r\n" : "\r");
            var output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            Assert.Contains("empty password", output);
            await proc.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            Terminate(proc);
        }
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
        Assert.Contains("WorkshopVault.Cli <command>", stdout);
        Assert.DoesNotContain("--gui", stdout);
        Assert.DoesNotContain("Launch desktop GUI", stdout);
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
        Assert.Contains("System.Drawing.Common", stdout);
        Assert.Contains("Microsoft.Win32.SystemEvents", stdout);
        Assert.DoesNotContain("dynamically linked", stdout);
        Assert.DoesNotContain("WPF and Windows Desktop runtime", stdout);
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
        Assert.Contains("headless", stderr, StringComparison.OrdinalIgnoreCase);
    }
}
