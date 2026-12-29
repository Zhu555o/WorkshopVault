using System.Text.Json;
using WorkshopVault.App.Cli;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;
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
}
