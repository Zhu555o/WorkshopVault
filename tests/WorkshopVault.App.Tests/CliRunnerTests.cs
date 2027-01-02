using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkshopVault.App.Cli;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using Xunit;

namespace WorkshopVault.App.Tests;

public sealed class CliRunnerTests
{
    private sealed class ScriptedConsole(params string?[] lines) : IConsoleInteraction
    {
        private readonly Queue<string?> _lines = new(lines);
        public bool CanPrompt => true;
        public bool ErrorIsInteractive => false;
        public string? ReadLine() => _lines.Count > 0 ? _lines.Dequeue() : null;
        public string? ReadSecret() => ReadLine();
    }

    private static (CliRunner Runner, StringWriter Out, StringWriter Err, FakeWorkshopBackend Backend, SettingsStore Store) Create(params string?[] inputLines)
    {
        var backend = new FakeWorkshopBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 2,
            [
                new WorkshopRevision(9001, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), 1, "[b]1.6[/b] update", "1.6 update", true),
                new WorkshopRevision(8001, new DateTimeOffset(2025, 4, 1, 0, 0, 0, TimeSpan.Zero), 2, "1.5 release", "1.5 release", false)
            ],
            DateTimeOffset.UtcNow, false, true, false);
        backend.Collections[555] = new CollectionDetails(
            555, 294100, "Starter Pack", "desc", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            WorkshopVisibility.Public, "", [2009463077], [item]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var runner = new CliRunner(stdout, stderr, new StringReader(""), new ScriptedConsole(inputLines), _ => backend, store);
        return (runner, stdout, stderr, backend, store);
    }

    [Fact]
    public async Task Status_Json_DoesNotConnect()
    {
        var (runner, stdout, _, backend, _) = Create();
        var code = await runner.RunAsync(["status", "--json"]);
        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(0, backend.ConnectAnonymousCalls);
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("status", doc.RootElement.GetProperty("command").GetString());
        Assert.True(doc.RootElement.GetProperty("data").GetProperty("preserveTimestamps").GetBoolean());
    }

    [Fact]
    public async Task Details_Json_Emits64BitIdsAsStrings()
    {
        var (runner, stdout, _, _, _) = Create();
        var code = await runner.RunAsync(["details", "2009463077", "--json"]);
        Assert.Equal(CliExitCodes.Success, code);
        using var doc = JsonDocument.Parse(stdout.ToString());
        var item = doc.RootElement.GetProperty("data").GetProperty("items")[0];
        Assert.Equal(JsonValueKind.String, item.GetProperty("id").ValueKind);
        Assert.Equal("2009463077", item.GetProperty("id").GetString());
        Assert.Equal("9001", item.GetProperty("manifestId").GetString());
    }

    [Fact]
    public async Task Download_ByIndexAndNdjson_StreamsEvents()
    {
        var (runner, stdout, _, backend, _) = Create();
        var code = await runner.RunAsync(["download", "2009463077", "--index", "2", "--ndjson", "--out", Path.GetTempPath()]);
        Assert.Equal(CliExitCodes.Success, code);
        Assert.Single(backend.DownloadRequests);
        Assert.Equal(8001UL, backend.DownloadRequests[0].ManifestId);

        var lines = stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 3);
        Assert.Contains(lines, l => l.Contains("\"type\":\"progress\"", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("\"type\":\"result\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Download_PreserveTimestamps_InheritsSettingAndRespectsCliOverride()
    {
        // Default setting is true when omitted.
        var (runner1, _, _, backend1, store1) = Create();
        Assert.Equal(CliExitCodes.Success, await runner1.RunAsync(["download", "2009463077", "--out", Path.GetTempPath()]));
        Assert.True(Assert.Single(backend1.DownloadRequests).PreserveTimestamps);

        // Explicit --no-preserve-timestamps overrides default true.
        var (runner2, _, _, backend2, _) = Create();
        Assert.Equal(CliExitCodes.Success, await runner2.RunAsync(["download", "2009463077", "--no-preserve-timestamps", "--out", Path.GetTempPath()]));
        Assert.False(Assert.Single(backend2.DownloadRequests).PreserveTimestamps);

        // Saved setting false is inherited when flag omitted, and overridden by --preserve-timestamps.
        store1.Save(new AppSettings { PreserveTimestamps = false });
        backend1.DownloadRequests.Clear();
        Assert.Equal(CliExitCodes.Success, await runner1.RunAsync(["download", "2009463077", "--out", Path.GetTempPath()]));
        Assert.False(Assert.Single(backend1.DownloadRequests).PreserveTimestamps);

        backend1.DownloadRequests.Clear();
        Assert.Equal(CliExitCodes.Success, await runner1.RunAsync(["download", "2009463077", "--preserve-timestamps", "--out", Path.GetTempPath()]));
        Assert.True(Assert.Single(backend1.DownloadRequests).PreserveTimestamps);

        // Collection --download respects both --preserve-timestamps (overriding saved false)
        // and --no-preserve-timestamps (overriding saved true).
        backend1.DownloadRequests.Clear();
        Assert.Equal(CliExitCodes.Success, await runner1.RunAsync(["collection", "555", "--download", "--preserve-timestamps", "--out", Path.GetTempPath()]));
        Assert.True(Assert.Single(backend1.DownloadRequests).PreserveTimestamps);

        store1.Save(new AppSettings { PreserveTimestamps = true });
        backend1.DownloadRequests.Clear();
        Assert.Equal(CliExitCodes.Success, await runner1.RunAsync(["collection", "555", "--download", "--no-preserve-timestamps", "--out", Path.GetTempPath()]));
        Assert.False(Assert.Single(backend1.DownloadRequests).PreserveTimestamps);

        // status --json reflects persisted preserveTimestamps = false.
        store1.Save(new AppSettings { PreserveTimestamps = false });
        var statusBuf = new StringWriter();
        var sharedStatusRunner = new CliRunner(statusBuf, TextWriter.Null, TextReader.Null, new ScriptedConsole(), _ => backend1, store1);
        Assert.Equal(CliExitCodes.Success, await sharedStatusRunner.RunAsync(["status", "--json"]));
        using var statusDoc = JsonDocument.Parse(statusBuf.ToString());
        Assert.False(statusDoc.RootElement.GetProperty("data").GetProperty("preserveTimestamps").GetBoolean());
    }

    [Fact]
    public async Task Compare_And_VerifyMismatchExitCode()
    {
        var (runner, stdout, _, backend, _) = Create();
        var compareCode = await runner.RunAsync(["compare", "2009463077", "--base", "8001", "--target", "9001", "--json"]);
        Assert.Equal(CliExitCodes.Success, compareCode);
        using (var doc = JsonDocument.Parse(stdout.ToString()))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("added").GetInt32());

        backend.NextVerify = new VerifyResult(2009463077, 9001, "C:\\x", 3, 100, 50, 1, 0, [new FileDifference("a.xml", "missing", null, "abc", 50, 0)]);
        var verifyCode = await runner.RunAsync(["verify", "2009463077", "--manifest", "9001", "--dir", "C:\\x"]);
        Assert.Equal(CliExitCodes.VerifyMismatch, verifyCode);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Login_ReportsCommittedSessionWithoutReadingStoredStatus(bool qr, bool remember)
    {
        var (runner, stdout, _, backend, _) = Create("password", "ABCDE");
        List<string> args = ["login", "--json"];
        if (qr) args.Add("--qr");
        else args.AddRange(["--username", "alice"]);
        if (remember) args.Add("--remember");

        Assert.Equal(CliExitCodes.Success, await runner.RunAsync(args));
        Assert.Equal(0, backend.AuthStatusReads);
        using var json = JsonDocument.Parse(stdout.ToString());
        var login = json.RootElement.GetProperty("data");
        Assert.True(login.GetProperty("loggedIn").GetBoolean());
        Assert.Equal(qr ? "qruser" : "alice", login.GetProperty("accountName").GetString());
        Assert.Equal(qr ? "76561198000000002" : "76561198000000003", login.GetProperty("steamId").GetString());
        Assert.Equal(remember, login.GetProperty("remembered").GetBoolean());
    }

    [Fact]
    public async Task Login_CustomBackendPreflightsConfiguredStoreBeforePrompt()
    {
        var dir = Directory.CreateTempSubdirectory("wv-custom-login-");
        try
        {
            var options = new WorkshopOptions
            {
                DataDirectory = dir.FullName,
                CredentialFilePath = Path.Combine(dir.FullName, "custom.dpapi")
            };
            File.WriteAllText(options.CredentialFilePath, "unreadable credential");
            CredentialStoreFactory.VerifyDefaultRememberAvailable(options.DataDirectory);
            var backend = new FakeWorkshopBackend { Options = options, CredentialStore = CredentialStoreFactory.CreateDefault(options) };
            var console = new TrackingConsole("should-not-be-read");
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var runner = new CliRunner(stdout, stderr, TextReader.Null, console, _ => backend,
                new SettingsStore(Path.Combine(dir.FullName, "settings.json")));

            var code = await runner.RunAsync(["login", "--username", "alice", "--remember", "--json"]);
            Assert.Equal(CliExitCodes.Failure, code);
            Assert.Equal(0, console.ReadSecretCalls);
            Assert.Equal(0, backend.LoginCredCalls);
            Assert.DoesNotContain("Steam password", stderr.ToString());
            using var result = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("IoError", result.RootElement.GetProperty("error").GetProperty("kind").GetString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Private store")]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Login_CustomBackendReportsOnlyItsOwnStoreName(string? name)
    {
        var (runner, stdout, _, backend, _) = Create("password", "ABCDE");
        backend.CredentialBackendName = name;
        Assert.Equal(CliExitCodes.Success, await runner.RunAsync(["login", "--username", "alice", "--remember"]));
        Assert.Contains("Signed in as alice", stdout.ToString());
        if (string.IsNullOrWhiteSpace(name)) Assert.DoesNotContain("[saved with", stdout.ToString());
        else Assert.Contains($"[saved with {name}]", stdout.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Login_RejectsDisconnectedOrAnonymousSession(bool loggedIn, bool anonymous)
    {
        var (runner, stdout, _, backend, _) = Create("password", "ABCDE");
        backend.LoginResult = new(loggedIn, anonymous, null, 0, 0, false, null);
        var code = await runner.RunAsync(["login", "--username", "alice", "--json"]);
        Assert.Equal(CliExitCodes.Network, code);
        Assert.Equal(1, backend.LoginCredCalls);
        Assert.Equal(0, backend.AuthStatusReads);
        using var result = JsonDocument.Parse(stdout.ToString());
        Assert.False(result.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(result.RootElement.TryGetProperty("data", out _));
        Assert.Equal("NetworkError", result.RootElement.GetProperty("error").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Login_QrAndCredentials_And_Logout()
    {
        var (runner, _, stderr, backend, _) = Create();
        Assert.Equal(CliExitCodes.Success, await runner.RunAsync(["login", "--qr", "--remember"]));
        Assert.Equal(1, backend.LoginQrCalls);
        Assert.Contains("QR", stderr.ToString());
        Assert.True(backend.SavedLogin);

        var (runner2, _, _, backend2, _) = Create("secret-pass", "ABCDE");
        Assert.Equal(CliExitCodes.Success, await runner2.RunAsync(["login", "--username", "alice", "--remember"]));
        Assert.Equal(1, backend2.LoginCredCalls);
        Assert.Equal(CliExitCodes.Success, await runner2.RunAsync(["logout"]));
        Assert.True(backend2.ForgetCalled);
        Assert.False(backend2.SavedLogin);
    }

    [Fact]
    public async Task Licenses_ContainsMitncRimArchoAndLgplNotices()
    {
        var (runner, stdout, _, _, _) = Create();
        Assert.Equal(CliExitCodes.Success, await runner.RunAsync(["--licenses"]));
        var text = stdout.ToString();
        Assert.Contains("MITNC-1.1", text);
        Assert.Contains("LicenseRef-MITNC-1.1", text);
        Assert.Contains("MIT + No Capture License", text);
        Assert.Contains("Excluded Party", text);
        Assert.Contains("Copyright (c) 2026 Zhu555o", text);
        Assert.Contains("rimarcho-mit.txt", text);
        Assert.Contains("Touman Lin", text);
        Assert.Contains("SteamKit2", text);
        Assert.Contains("LGPL 2.1", text);
        Assert.Contains("QRCoder", text);
    }

    [Fact]
    public async Task Download_RejectsMultiIdBatchInSingleArg_WithManifestOrIndex()
    {
        var (runner, _, stderr, backend, _) = Create();
        var code1 = await runner.RunAsync(["download", "111,222", "--manifest", "9001"]);
        Assert.Equal(CliExitCodes.Usage, code1);
        Assert.Contains("--manifest", stderr.ToString());
        Assert.Empty(backend.DownloadRequests);

        var code2 = await runner.RunAsync(["download", "111 222", "--index", "1"]);
        Assert.Equal(CliExitCodes.Usage, code2);
        Assert.Empty(backend.DownloadRequests);
    }

    [Fact]
    public async Task Details_NonOkResultCode_ReturnsNotFoundOrAuthError()
    {
        var (runner, stdout, _, backend, _) = Create();
        backend.Items[90009] = FakeWorkshopBackend.MakeItem(90009, "", 0) with { ResultCode = 9 }; // FileNotFound
        backend.Items[90015] = FakeWorkshopBackend.MakeItem(90015, "", 0) with { ResultCode = 15 }; // AccessDenied

        var codeNotFound = await runner.RunAsync(["details", "90009", "--json"]);
        Assert.Equal(CliExitCodes.NotFound, codeNotFound);
        using (var doc = JsonDocument.Parse(stdout.ToString()))
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());

        var (runner2, _, _, backend2, _) = Create();
        backend2.Items[90015] = FakeWorkshopBackend.MakeItem(90015, "", 0) with { ResultCode = 15 };
        var codeAccess = await runner2.RunAsync(["details", "90015", "--json"]);
        Assert.Equal(CliExitCodes.AuthRequired, codeAccess);

        var (runner3, stdout3, _, backend3, _) = Create();
        backend3.Items[90009] = FakeWorkshopBackend.MakeItem(90009, "", 0) with { ResultCode = 9 };
        var codeMixed = await runner3.RunAsync(["details", "2009463077", "90009", "--json"]);
        Assert.Equal(CliExitCodes.Success, codeMixed);
        using (var doc3 = JsonDocument.Parse(stdout3.ToString()))
        {
            Assert.Single(doc3.RootElement.GetProperty("data").GetProperty("items").EnumerateArray());
            Assert.Single(doc3.RootElement.GetProperty("data").GetProperty("missing").EnumerateArray());
        }
    }

    [Fact]
    public async Task Help_ContainsRepositoryUrl()
    {
        var (runner, stdout, _, _, _) = Create();
        Assert.Equal(CliExitCodes.Success, await runner.RunAsync(["--help"]));
        Assert.Contains("https://github.com/Zhu555o/WorkshopVault", stdout.ToString());
        Assert.Contains("--gui", stdout.ToString());
    }

    private sealed class CountingKeyring : ISecretProcessRunner
    {
        public int Calls;
        public ProcessCommandResult Run(string fileName, IReadOnlyList<string> arguments, string? standardInput, TimeSpan? timeout)
        {
            Calls++;
            return new(0, """{"AccountName":"alice","RefreshToken":"example-token"}""", "");
        }
    }

    [Fact]
    public async Task Status_UsesOneKeyringLookupForBothFields()
    {
        var keyring = new CountingKeyring();
        var store = new SecretServiceCredentialStore(processRunner: keyring);
        // An external runner cannot bypass the real Windows host check for --remember.
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
        Assert.Equal(0, keyring.Calls);
        var stdout = new StringWriter();
        var runner = new CliRunner(stdout, TextWriter.Null, TextReader.Null, new ScriptedConsole(),
            options => new WorkshopClientBackend(new WorkshopVaultClient(options, store)));
        Assert.Equal(0, await runner.RunAsync(["status", "--json"]));
        using var json = JsonDocument.Parse(stdout.ToString());
        var status = json.RootElement.GetProperty("data");
        Assert.True(status.GetProperty("hasSavedLogin").GetBoolean());
        Assert.Equal("Linux Secret Service (secret-tool)", status.GetProperty("credentialBackend").GetString());
        Assert.Equal("alice", status.GetProperty("savedAccount").GetString());
        Assert.Equal(1, keyring.Calls);
        Assert.DoesNotContain("example-token", stdout.ToString());
    }

    [Fact]
    public async Task Timeout_ReturnsNetworkExitCode()
    {
        var (runner, _, _, backend, _) = Create();
        backend.NextError = new WorkshopException(WorkshopErrorKind.Timeout, "Steam timed out");
        Assert.Equal(6, await runner.RunAsync(["details", "42"]));
    }

    [Fact]
    public async Task ScriptedLogin_KeepsPasswordOffJsonOutput()
    {
        var (runner, stdout, stderr, _, _) = Create("secret", "ABCDE");
        Assert.Equal(0, await runner.RunAsync(["login", "--username", "alice", "--json"]));
        Assert.Contains("Steam password", stderr.ToString());
        using var json = JsonDocument.Parse(stdout.ToString());
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("secret", stdout.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsConsole_InitializePreservesConsoleInputWithRedirectedStdout(bool fileRedirect)
    {
        // CREATE_NO_WINDOW gives this console-subsystem parent a private hidden console.
        // Exercise the actual WinExe startup. Only send Escape after ReadKey consumes 'x'
        // and stderr displays '*', so an immediate AuthCancelled cannot pass the test.
        const string probe = """
            $ErrorActionPreference = 'Stop'
            try {
                if ([Console]::IsInputRedirected) { throw 'Expected console stdin' }
                Add-Type -TypeDefinition @'
            using System;
            using System.Runtime.InteropServices;
            using System.Text;
            using System.Threading;
            public static class InputProbe {
                [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
                [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
                static extern bool ReadConsoleOutputCharacter(IntPtr handle, StringBuilder text, int length, int origin, out int read);
                [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
                static extern bool WriteConsoleInput(IntPtr handle, int[] record, int length, out int written);
                public static volatile bool Observed;
                static void Send(int key, int ch) {
                    int written;
                    // INPUT_RECORD with KEY_EVENT, key down, repeat count 1 and Unicode character.
                    WriteConsoleInput(GetStdHandle(-10), new int[] {1, 1, 1 | key << 16, ch << 16, 0}, 1, out written);
                }
                public static void Start() {
                    new Thread(() => {
                        bool sent = false;
                        var screen = new StringBuilder(2048);
                        for (int i = 0; i < 500; i++) {
                            int read;
                            ReadConsoleOutputCharacter(GetStdHandle(-11), screen, 2047, 0, out read);
                            if (!sent && screen.ToString().Contains("Steam password for test: ")) {
                                Send(88, 120);
                                sent = true;
                            } else if (screen.ToString().Contains("Steam password for test: *")) {
                                Observed = true;
                                Send(27, 27);
                                return;
                            }
                            Thread.Sleep(20);
                        }
                    }) { IsBackground = true }.Start();
                }
            }
            '@
                [InputProbe]::Start()
                if ($env:WV_FILE_REDIRECT -eq '1') {
                    cmd.exe /d /c '.\WorkshopVault.exe login --username test --json > "%WV_PROBE%"'
                    $output = Get-Content -LiteralPath $env:WV_PROBE -Raw
                } else {
                    $output = .\WorkshopVault.exe login --username test --json | Out-String
                }
                if (-not [InputProbe]::Observed) { throw "Exited before masked input was observed. $output" }
                $output | Set-Content -LiteralPath $env:WV_PROBE
            } catch { $_ | Out-String | Set-Content -LiteralPath $env:WV_PROBE; exit 1 }
            """;
        var result = Path.GetTempFileName();
        var psi = new ProcessStartInfo("powershell.exe")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(probe)) },
            Environment = { ["WV_PROBE"] = result, ["WV_FILE_REDIRECT"] = fileRedirect ? "1" : "0" }
        };
        using var proc = Process.Start(psi)!;
        try
        {
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var response = File.ReadAllText(result);
            Assert.True(proc.ExitCode == 0, response);
            using var json = JsonDocument.Parse(response);
            Assert.Equal("AuthCancelled", json.RootElement.GetProperty("error").GetProperty("kind").GetString());
        }
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
            File.Delete(result);
        }
    }

    [Fact]
    public void QrRenderer_ProducesAsciiAndPng()
    {
        var ascii = QrRenderer.RenderAscii("https://s.team/q/1/42");
        Assert.NotEmpty(ascii);
        var png = QrRenderer.RenderPng("https://s.team/q/1/42", 4);
        Assert.True(png.Length > 100);
        Assert.Equal((byte)0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);
    }

    private sealed class TrackingConsole(params string?[] secrets) : IConsoleInteraction
    {
        private readonly Queue<string?> _secrets = new(secrets);
        public int ReadSecretCalls { get; private set; }
        public bool CanPrompt => true;
        public bool ErrorIsInteractive => false;
        public string? ReadLine() => null;
        public string? ReadSecret()
        {
            ReadSecretCalls++;
            return _secrets.Count > 0 ? _secrets.Dequeue() : null;
        }
    }

    [Fact]
    public async Task Login_RememberWithUnavailableCredentialBackend_FailsBeforePromptingPassword()
    {
        var unavailableStore = new UnsupportedCredentialStore("No OS credential store available for test.");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var console = new TrackingConsole("should-not-be-read");
        var dataDir = Path.Combine(Path.GetTempPath(), "wv-r2l04-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settingsStore = new SettingsStore(Path.Combine(dataDir, "settings.json"));
            var runner = new CliRunner(
                stdout,
                stderr,
                TextReader.Null,
                console,
                options => new WorkshopClientBackend(new WorkshopVaultClient(options, unavailableStore)),
                settingsStore);

            var exitCode = await runner.RunAsync(["login", "--username", "alice", "--remember", "--json", "--data-dir", dataDir]);
            Assert.Equal(CliExitCodes.Failure, exitCode);
            Assert.Equal(0, console.ReadSecretCalls);
            Assert.DoesNotContain("Steam password", stderr.ToString());

            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("PlatformNotSupported", error.GetProperty("kind").GetString());
            Assert.Contains("No OS credential store available", error.GetProperty("message").GetString());

            // Without --remember, the password prompt still runs normally even with an unavailable store.
            var stdoutNoRemember = new StringWriter();
            var stderrNoRemember = new StringWriter();
            var consoleNoRemember = new TrackingConsole("");
            var runnerNoRemember = new CliRunner(
                stdoutNoRemember,
                stderrNoRemember,
                TextReader.Null,
                consoleNoRemember,
                options => new WorkshopClientBackend(new WorkshopVaultClient(options, unavailableStore)),
                settingsStore);

            var cancelCode = await runnerNoRemember.RunAsync(["login", "--username", "alice", "--json", "--data-dir", dataDir]);
            Assert.Equal(CliExitCodes.Cancelled, cancelCode);
            Assert.Equal(1, consoleNoRemember.ReadSecretCalls);
            Assert.Contains("Steam password for alice:", stderrNoRemember.ToString());
        }
        finally
        {
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
    }

    private sealed class FakeNativeConsole : ConsoleHost.INativeConsole
    {
        private const uint FileTypeChar = 0x0002;
        private const uint FileTypePipe = 0x0003;

        private readonly Dictionary<int, IntPtr> _stdHandles = new();
        private readonly Dictionary<IntPtr, (uint FileType, bool IsConsole)> _handleInfo = new();
        public const long FirstReplacement = 1001;
        private long _nextHandle = FirstReplacement;

        public IntPtr ConsoleWindow { get; set; }
        public bool AttachShouldSucceed { get; set; }
        public bool FailNextSetStdHandle { get; set; }
        public Func<int, IntPtr, bool>? ShouldFailSetStdHandle { get; set; }
        public bool FailClose { get; init; }
        public int? FailRollbackInputReadAt { get; init; }
        private int _rollbackInputReads;
        public bool ClobberOutputOnAttach { get; set; }

        public int AttachCalls { get; private set; }
        public int FreeCalls { get; private set; }
        public int CreatedCount { get; private set; }
        public int ClosedCount { get; private set; }
        public HashSet<IntPtr> OpenOwnedHandles { get; } = [];
        public List<IntPtr> ClosedNonOwnedHandles { get; } = [];
        public List<string> DisposalEvents { get; } = [];

        public void SetInitialHandle(int which, IntPtr handle, bool isPipe, bool isConsole)
        {
            _stdHandles[which] = handle;
            if (handle != IntPtr.Zero)
                _handleInfo[handle] = (isPipe ? FileTypePipe : FileTypeChar, isConsole);
        }

        public bool AttachConsole(int processId)
        {
            AttachCalls++;
            if (!AttachShouldSucceed) return false;
            ConsoleWindow = new IntPtr(0xBEEF);
            if (ClobberOutputOnAttach)
                _stdHandles[ConsoleHost.StdOutputHandle] = new IntPtr(0xBAD);
            return true;
        }

        public bool FreeConsole()
        {
            FreeCalls++;
            ConsoleWindow = IntPtr.Zero;
            DisposalEvents.Add("FreeConsole");
            return true;
        }

        public IntPtr GetConsoleWindow() => ConsoleWindow;

        public IntPtr GetStdHandle(int which)
        {
            if (which == ConsoleHost.StdInputHandle && FailRedirect && RedirectCalls != 0 &&
                ++_rollbackInputReads == FailRollbackInputReadAt)
                return new IntPtr(-1);
            return _stdHandles.GetValueOrDefault(which);
        }

        public bool SetStdHandle(int which, IntPtr handle)
        {
            if (FailNextSetStdHandle)
            {
                FailNextSetStdHandle = false;
                return false;
            }
            if (ShouldFailSetStdHandle?.Invoke(which, handle) == true)
                return false;
            _stdHandles[which] = handle;
            DisposalEvents.Add($"SetStdHandle:{which}:{handle}");
            return true;
        }

        public uint GetFileType(IntPtr handle) => _handleInfo.TryGetValue(handle, out var info) ? info.FileType : 0;

        public bool GetConsoleMode(IntPtr handle, out uint mode)
        {
            mode = 0;
            return _handleInfo.TryGetValue(handle, out var info) && info.IsConsole;
        }

        public IntPtr CreateConsoleHandle(string device)
        {
            var handle = new IntPtr(_nextHandle++);
            CreatedCount++;
            OpenOwnedHandles.Add(handle);
            _handleInfo[handle] = (FileTypeChar, true);
            return handle;
        }

        public bool CloseHandle(IntPtr handle)
        {
            if (FailClose) return false;
            ClosedCount++;
            DisposalEvents.Add($"CloseHandle:{handle}");
            if (!OpenOwnedHandles.Remove(handle))
                ClosedNonOwnedHandles.Add(handle);
            _handleInfo.Remove(handle);
            return true;
        }

        public void ConfigureConsoleEncoding() { }

        public void ResetConsoleStreams(bool resetInput, bool resetOutput) =>
            DisposalEvents.Add($"ResetStreams:{resetInput}:{resetOutput}");

        public int RedirectCalls { get; private set; }
        public bool FailRedirect { get; init; }
        public void RedirectStdStreams(bool outputRedirected, bool outputMissing, bool errorRedirected, bool errorMissing, bool inputRedirected)
        {
            RedirectCalls++;
            if (FailRedirect) throw new IOException("Failed to bind console streams.");
        }

        public void FlushStreams() => DisposalEvents.Add("Flush");
    }

    [Fact]
    public void ConsoleHost_RepeatedAcquireDispose_DoesNotLeakHandlesAndRestoresOriginals()
    {
        // Scenario 1 (R2-L01): private console with 1 reopened console stream + 2 redirected streams across 65 cycles.
        var origInput = new IntPtr(101);
        var pipeOutput = new IntPtr(202);
        var pipeError = new IntPtr(303);

        var native = new FakeNativeConsole { ConsoleWindow = new IntPtr(0xCAFE) };
        native.SetInitialHandle(ConsoleHost.StdInputHandle, origInput, isPipe: false, isConsole: true);
        native.SetInitialHandle(ConsoleHost.StdOutputHandle, pipeOutput, isPipe: true, isConsole: false);
        native.SetInitialHandle(ConsoleHost.StdErrorHandle, pipeError, isPipe: true, isConsole: false);

        for (var cycle = 0; cycle < 65; cycle++)
        {
            native.DisposalEvents.Clear();
            using (var host = ConsoleHost.Acquire(native))
            {
                Assert.True(host.InputIsInteractive);
                Assert.False(host.ErrorIsInteractive);
                Assert.Equal(1, host.OwnedHandleCount);
                Assert.Single(native.OpenOwnedHandles);
                Assert.Equal(pipeOutput, native.GetStdHandle(ConsoleHost.StdOutputHandle));
                Assert.Equal(pipeError, native.GetStdHandle(ConsoleHost.StdErrorHandle));
            }

            Assert.Empty(native.OpenOwnedHandles);
            Assert.Equal(origInput, native.GetStdHandle(ConsoleHost.StdInputHandle));
            Assert.Equal(pipeOutput, native.GetStdHandle(ConsoleHost.StdOutputHandle));
            Assert.Equal(pipeError, native.GetStdHandle(ConsoleHost.StdErrorHandle));

            // Verify ResetConsoleStreams happened before CloseHandle.
            var resetIdx = native.DisposalEvents.FindIndex(e => e.StartsWith("ResetStreams:", StringComparison.Ordinal));
            var closeIdx = native.DisposalEvents.FindIndex(e => e.StartsWith("CloseHandle:", StringComparison.Ordinal));
            Assert.True(resetIdx >= 0 && closeIdx > resetIdx, "Console streams must be reset before closing owned handles.");
        }

        Assert.Equal(65, native.CreatedCount);
        Assert.Equal(65, native.ClosedCount);
        Assert.Empty(native.ClosedNonOwnedHandles);
        Assert.Equal(0, native.AttachCalls);
        Assert.Equal(0, native.FreeCalls);

        // Scenario 2 (M-01 preserved + idempotent double Dispose): WinExe AttachConsole with piped stdout.
        var winExeNative = new FakeNativeConsole
        {
            ConsoleWindow = IntPtr.Zero,
            AttachShouldSucceed = true,
            ClobberOutputOnAttach = true
        };
        winExeNative.SetInitialHandle(ConsoleHost.StdInputHandle, IntPtr.Zero, isPipe: false, isConsole: false);
        winExeNative.SetInitialHandle(ConsoleHost.StdOutputHandle, pipeOutput, isPipe: true, isConsole: false);
        winExeNative.SetInitialHandle(ConsoleHost.StdErrorHandle, IntPtr.Zero, isPipe: false, isConsole: false);

        var attachedHost = ConsoleHost.Acquire(winExeNative);
        Assert.Equal(1, winExeNative.AttachCalls);
        Assert.True(attachedHost.InputIsInteractive);
        Assert.True(attachedHost.ErrorIsInteractive);
        Assert.Equal(pipeOutput, winExeNative.GetStdHandle(ConsoleHost.StdOutputHandle));
        Assert.Equal(2, attachedHost.OwnedHandleCount);
        Assert.Equal(2, winExeNative.OpenOwnedHandles.Count);

        attachedHost.Dispose();
        attachedHost.Dispose(); // Double-dispose must be safe and not double-close or double-FreeConsole.

        Assert.Empty(winExeNative.OpenOwnedHandles);
        Assert.Equal(2, winExeNative.ClosedCount);
        Assert.Empty(winExeNative.ClosedNonOwnedHandles);
        Assert.Equal(1, winExeNative.FreeCalls);
        Assert.Equal(IntPtr.Zero, winExeNative.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.Equal(pipeOutput, winExeNative.GetStdHandle(ConsoleHost.StdOutputHandle));
        Assert.Equal(IntPtr.Zero, winExeNative.GetStdHandle(ConsoleHost.StdErrorHandle));

        // Scenario 3: SetStdHandle failure immediately closes the newly opened handle without leaking.
        var failSetNative = new FakeNativeConsole { ConsoleWindow = new IntPtr(0xCAFE), FailNextSetStdHandle = true };
        failSetNative.SetInitialHandle(ConsoleHost.StdInputHandle, origInput, isPipe: false, isConsole: true);
        failSetNative.SetInitialHandle(ConsoleHost.StdOutputHandle, pipeOutput, isPipe: true, isConsole: false);
        failSetNative.SetInitialHandle(ConsoleHost.StdErrorHandle, pipeError, isPipe: true, isConsole: false);

        using (var host = ConsoleHost.Acquire(failSetNative))
        {
            Assert.Equal(0, host.OwnedHandleCount);
            Assert.Empty(failSetNative.OpenOwnedHandles);
            Assert.Equal(1, failSetNative.CreatedCount);
            Assert.Equal(1, failSetNative.ClosedCount);
        }
    }

    [Fact]
    public void ConsoleHost_FailedInitialRedirectRestoreAbortsBeforeOpeningReplacements()
    {
        var native = new FakeNativeConsole
        {
            AttachShouldSucceed = true, ClobberOutputOnAttach = true,
            ShouldFailSetStdHandle = (which, _) => which == ConsoleHost.StdOutputHandle
        };
        native.SetInitialHandle(ConsoleHost.StdOutputHandle, new IntPtr(42), isPipe: true, isConsole: false);
        Assert.Throws<IOException>(() => ConsoleHost.Acquire(native));
        Assert.Equal(0, native.CreatedCount);
        Assert.Equal(1, native.FreeCalls);
        Assert.Empty(native.ClosedNonOwnedHandles);
    }

    [Fact]
    public void RunCli_FailedRedirectRestoreReturnsFailureWithoutBindingOrFlushingStreams()
    {
        var native = new FakeNativeConsole
        {
            AttachShouldSucceed = true, ClobberOutputOnAttach = true,
            ShouldFailSetStdHandle = (which, _) => which == ConsoleHost.StdOutputHandle
        };
        native.SetInitialHandle(ConsoleHost.StdOutputHandle, new IntPtr(42), isPipe: true, isConsole: false);

        Assert.Equal(CliExitCodes.Failure, Program.RunCli(["--version"], native));
        Assert.Equal(1, native.AttachCalls);
        Assert.Equal(1, native.FreeCalls);
        Assert.Equal(0, native.RedirectCalls);
        Assert.Equal(0, native.CreatedCount);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunCli_FailedStreamBindingRollsBackWithoutFlushing(bool failRestore)
    {
        var native = new FakeNativeConsole
        {
            AttachShouldSucceed = true,
            FailRedirect = true,
            ShouldFailSetStdHandle = (which, handle) =>
                failRestore && which == ConsoleHost.StdInputHandle && handle == IntPtr.Zero
        };

        Assert.Equal(CliExitCodes.Failure, Program.RunCli(["--version"], native));
        Assert.Equal(1, native.RedirectCalls);
        Assert.Equal(3, native.CreatedCount);
        Assert.Equal(failRestore ? 2 : 3, native.ClosedCount);
        Assert.Equal(failRestore ? 0 : 1, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
        Assert.Empty(native.ClosedNonOwnedHandles);
        Assert.Equal(IntPtr.Zero, native.GetStdHandle(ConsoleHost.StdOutputHandle));
        Assert.Equal(IntPtr.Zero, native.GetStdHandle(ConsoleHost.StdErrorHandle));
        Assert.Equal(failRestore ? Assert.Single(native.OpenOwnedHandles) : IntPtr.Zero,
            native.GetStdHandle(ConsoleHost.StdInputHandle));
    }

    [Theory]
    [InlineData(1)] // Cannot determine whether the replacement is still installed.
    [InlineData(2)] // SetStdHandle succeeded but its result cannot be verified.
    public void RunCli_RollbackRetainsUnverifiedInputAndConsole(int failedRead)
    {
        var native = new FakeNativeConsole
        {
            AttachShouldSucceed = true,
            FailRedirect = true,
            FailRollbackInputReadAt = failedRead
        };

        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal(1, native.RedirectCalls);
        Assert.Equal(3, native.CreatedCount);
        Assert.Equal(0, native.ClosedCount); // An unreadable slot could reference any replacement.
        Assert.Equal(3, native.OpenOwnedHandles.Count);
        var input = new IntPtr(FakeNativeConsole.FirstReplacement);
        Assert.Contains($"SetStdHandle:{ConsoleHost.StdInputHandle}:{input}", native.DisposalEvents);
        Assert.Equal(failedRead == 1 ? input : IntPtr.Zero, native.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
        Assert.Empty(native.ClosedNonOwnedHandles);
    }

    [Theory]
    [InlineData(ConsoleHost.StdInputHandle, 1002)]
    [InlineData(ConsoleHost.StdInputHandle, 1003)]
    [InlineData(ConsoleHost.StdOutputHandle, 1001)]
    [InlineData(ConsoleHost.StdOutputHandle, 1003)]
    [InlineData(ConsoleHost.StdErrorHandle, 1001)]
    [InlineData(ConsoleHost.StdErrorHandle, 1002)]
    public void RunCli_RollbackRetainsReplacementReferencedByAnotherSlot(int slot, int reused)
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true, FailRedirect = true };
        native.SetInitialHandle(slot, reused, isPipe: false, isConsole: true);

        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal(3, native.CreatedCount);
        Assert.Equal((IntPtr)reused, native.GetStdHandle(slot));
        Assert.Equal((IntPtr)reused, Assert.Single(native.OpenOwnedHandles));
        Assert.DoesNotContain($"CloseHandle:{reused}", native.DisposalEvents);
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Theory]
    [InlineData(ConsoleHost.StdInputHandle, 1002)]
    [InlineData(ConsoleHost.StdErrorHandle, 1002)]
    public void RunCli_FailedOutputInstallCannotCloseAnOriginalValue(int slot, int reused)
    {
        var native = new FakeNativeConsole
        {
            AttachShouldSucceed = true,
            FailRedirect = true,
            ShouldFailSetStdHandle = (which, value) => which == ConsoleHost.StdOutputHandle && value == reused
        };
        native.SetInitialHandle(slot, reused, isPipe: false, isConsole: true);

        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal((IntPtr)reused, native.GetStdHandle(slot));
        Assert.Equal((IntPtr)reused, Assert.Single(native.OpenOwnedHandles));
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Fact]
    public void ConsoleHost_DisposeChecksEvenSlotsWithoutReplacements()
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true };
        native.SetInitialHandle(ConsoleHost.StdErrorHandle, 42, isPipe: true, isConsole: false);
        var host = ConsoleHost.Acquire(native);
        var output = native.GetStdHandle(ConsoleHost.StdOutputHandle);
        native.SetStdHandle(ConsoleHost.StdErrorHandle, output);

        host.Dispose();

        Assert.Equal(output, Assert.Single(native.OpenOwnedHandles));
        Assert.Equal(0, native.FreeCalls);
    }

    [Fact]
    public void RunCli_UnreadableRedirectedSlotPreventsAllCloses()
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true, FailRedirect = true, FailRollbackInputReadAt = 1 };
        native.SetInitialHandle(ConsoleHost.StdInputHandle, 42, isPipe: true, isConsole: false);

        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal(2, native.OpenOwnedHandles.Count);
        Assert.Equal(0, native.ClosedCount);
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Fact]
    public void RunCli_RollbackCannotFreeConsoleAfterFailedClose()
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true, FailRedirect = true, FailClose = true };
        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Fact]
    public void RunCli_RollbackCannotDetachByRestoringTheSameHandleValue()
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true, FailRedirect = true };
        // The first replacement reuses the numeric value observed before attachment.
        var input = new IntPtr(FakeNativeConsole.FirstReplacement);
        native.SetInitialHandle(ConsoleHost.StdInputHandle, input, isPipe: false, isConsole: true);

        Assert.Equal(1, Program.RunCli(["--version"], native));
        Assert.Equal(input, Assert.Single(native.OpenOwnedHandles));
        Assert.Equal(input, native.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.Equal(0, native.FreeCalls);
        Assert.DoesNotContain("Flush", native.DisposalEvents);
    }

    [Fact]
    public void ConsoleHost_AttachedConsoleRemainsBoundWhenRestoringAnOwnedHandleFails()
    {
        var native = new FakeNativeConsole { AttachShouldSucceed = true };
        var host = ConsoleHost.Acquire(native);
        var input = native.GetStdHandle(ConsoleHost.StdInputHandle);
        native.ShouldFailSetStdHandle = (which, _) => which == ConsoleHost.StdInputHandle;
        host.Dispose();
        host.Dispose();
        Assert.Equal(1, native.AttachCalls);
        Assert.Equal(0, native.FreeCalls);
        Assert.Equal(input, Assert.Single(native.OpenOwnedHandles));
        Assert.Equal(input, native.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.True(host.InputIsInteractive);
        Assert.Equal(IntPtr.Zero, native.GetStdHandle(ConsoleHost.StdOutputHandle));
        Assert.Equal(IntPtr.Zero, native.GetStdHandle(ConsoleHost.StdErrorHandle));
    }

    [Fact]
    public void ConsoleHost_Dispose_DoesNotCloseOwnedHandleWhenRestorationFails()
    {
        var origInput = new IntPtr(101);
        var pipeOutput = new IntPtr(202);
        var origError = new IntPtr(303);

        var native = new FakeNativeConsole { ConsoleWindow = new IntPtr(0xCAFE) };
        native.SetInitialHandle(ConsoleHost.StdInputHandle, origInput, isPipe: false, isConsole: true);
        native.SetInitialHandle(ConsoleHost.StdOutputHandle, pipeOutput, isPipe: true, isConsole: false);
        native.SetInitialHandle(ConsoleHost.StdErrorHandle, origError, isPipe: false, isConsole: true);

        var host = ConsoleHost.Acquire(native);
        Assert.Equal(2, host.OwnedHandleCount);
        var ownedInput = native.GetStdHandle(ConsoleHost.StdInputHandle);
        var ownedError = native.GetStdHandle(ConsoleHost.StdErrorHandle);
        Assert.NotEqual(origInput, ownedInput);
        Assert.NotEqual(origError, ownedError);

        // Fail restoration ONLY for StdInputHandle; StdErrorHandle restoration still succeeds.
        native.ShouldFailSetStdHandle = (which, _) => which == ConsoleHost.StdInputHandle;
        host.Dispose();

        // StdInputHandle could not be restored, so its owned handle must remain open (no dangling standard handle).
        Assert.Equal(ownedInput, native.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.Contains(ownedInput, native.OpenOwnedHandles);

        // StdErrorHandle was restored cleanly, so its owned handle must be closed with zero leak.
        Assert.Equal(origError, native.GetStdHandle(ConsoleHost.StdErrorHandle));
        Assert.DoesNotContain(ownedError, native.OpenOwnedHandles);
        Assert.Equal(1, native.ClosedCount);
        Assert.Equal(pipeOutput, native.GetStdHandle(ConsoleHost.StdOutputHandle));

        // When ALL restorations fail, zero owned handles are closed.
        var allFailNative = new FakeNativeConsole { ConsoleWindow = new IntPtr(0xCAFE) };
        allFailNative.SetInitialHandle(ConsoleHost.StdInputHandle, origInput, isPipe: false, isConsole: true);
        allFailNative.SetInitialHandle(ConsoleHost.StdOutputHandle, pipeOutput, isPipe: true, isConsole: false);
        allFailNative.SetInitialHandle(ConsoleHost.StdErrorHandle, pipeOutput, isPipe: true, isConsole: false);

        var allFailHost = ConsoleHost.Acquire(allFailNative);
        var allFailOwnedInput = allFailNative.GetStdHandle(ConsoleHost.StdInputHandle);
        allFailNative.ShouldFailSetStdHandle = (_, _) => true;
        allFailHost.Dispose();

        Assert.Equal(allFailOwnedInput, allFailNative.GetStdHandle(ConsoleHost.StdInputHandle));
        Assert.Equal(0, allFailNative.ClosedCount);
        Assert.Single(allFailNative.OpenOwnedHandles);
    }

    private sealed class ProbeCredentialStore(Func<CredentialRecord?> load) : ICredentialStore
    {
        public CredentialRecord? Load() => load();
        public bool HasSavedLogin() => false;
        public string? GetSavedAccountName() => null;
        public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false) => throw new InvalidOperationException();
        public bool Forget() => throw new InvalidOperationException();
        public bool ForgetMatching(CredentialRecord expected) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Login_RememberReadsBackendOnceBeforePasswordPrompt()
    {
        var console = new TrackingConsole(""); // cancel at the prompt, before contacting Steam
        var reads = 0;
        var store = new ProbeCredentialStore(() =>
        {
            Assert.Equal(0, console.ReadSecretCalls);
            reads++;
            return null;
        });
        var dir = Directory.CreateTempSubdirectory("wv-remember-");
        try
        {
            var runner = new CliRunner(TextWriter.Null, TextWriter.Null, TextReader.Null, console,
                options => new WorkshopClientBackend(new WorkshopVaultClient(options, store)),
                new SettingsStore(Path.Combine(dir.FullName, "settings.json")));
            var code = await runner.RunAsync(["login", "--username", "alice", "--remember", "--data-dir", dir.FullName]);
            Assert.Equal(CliExitCodes.Cancelled, code);
            Assert.Equal(1, console.ReadSecretCalls);
            Assert.Equal(1, reads);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Login_RememberWithUnreachableBackendProbe_FailsBeforePromptingPassword()
    {
        var store = new ProbeCredentialStore(() =>
            throw new WorkshopException(WorkshopErrorKind.PlatformNotSupported, "Secret Service daemon unavailable."));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var console = new TrackingConsole("should-not-be-read");
        var dataDir = Path.Combine(Path.GetTempPath(), "wv-r3l04-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settingsStore = new SettingsStore(Path.Combine(dataDir, "settings.json"));
            var runner = new CliRunner(
                stdout,
                stderr,
                TextReader.Null,
                console,
                options => new WorkshopClientBackend(new WorkshopVaultClient(options, store)),
                settingsStore);

            var exitCode = await runner.RunAsync(["login", "--username", "alice", "--remember", "--json", "--data-dir", dataDir]);
            Assert.Equal(CliExitCodes.Failure, exitCode);
            Assert.Equal(0, console.ReadSecretCalls);
            Assert.DoesNotContain("Steam password", stderr.ToString());

            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("PlatformNotSupported", error.GetProperty("kind").GetString());
            Assert.Contains("Secret Service daemon unavailable", error.GetProperty("message").GetString());
        }
        finally
        {
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
    }
}
