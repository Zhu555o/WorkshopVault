using WorkshopVault.App.Cli;
using WorkshopVault.App.Services;
using Xunit;

namespace WorkshopVault.App.Tests;

public sealed class CliParserAndRoutingTests
{
    [Theory]
    [InlineData(new string[0], AppMode.Gui)]
    [InlineData(new[] { "--gui" }, AppMode.Gui)]
    [InlineData(new[] { "-g" }, AppMode.Gui)]
    [InlineData(new[] { "/gui" }, AppMode.Gui)]
    [InlineData(new[] { "status" }, AppMode.Cli)]
    [InlineData(new[] { "--help" }, AppMode.Cli)]
    [InlineData(new[] { "--gui", "--json" }, AppMode.Cli)]
    public void AppModeRouter_RoutesCorrectly(string[] args, AppMode expected)
    {
        Assert.Equal(expected, AppModeRouter.Decide(args));
    }

    [Fact]
    public void Parse_DownloadWithManifestAndGlobalFlags_Succeeds()
    {
        var r = CliParser.Parse(["download", "2009463077", "--manifest=1234567890123456789", "--out", "C:\\Mods", "--template", "{appid}/{id}-{manifest}", "--no-sidecar", "--json", "--account", "--max-gb", "12.5", "--proxy", "http://127.0.0.1:7890"]);
        Assert.True(r.Success, r.Error);
        var o = r.Options!;
        Assert.Equal(CliCommand.Download, o.Command);
        Assert.Equal(["2009463077"], o.Positionals);
        Assert.Equal(1234567890123456789UL, o.ManifestId);
        Assert.Equal("C:\\Mods", o.OutDir);
        Assert.Equal("{appid}/{id}-{manifest}", o.Template);
        Assert.True(o.NoSidecar);
        Assert.Equal(OutputMode.Json, o.Output);
        Assert.True(o.UseAccount);
        Assert.Equal(12.5, o.MaxGb);
        Assert.Equal("http://127.0.0.1:7890", o.ProxyUrl);
    }

    [Fact]
    public void Parse_RejectsConflictingFlags()
    {
        Assert.False(CliParser.Parse(["details", "123", "--json", "--ndjson"]).Success);
        Assert.False(CliParser.Parse(["details", "123", "--account", "--anonymous"]).Success);
        Assert.False(CliParser.Parse(["download", "123", "--manifest", "10", "--latest"]).Success);
        Assert.False(CliParser.Parse(["download", "123", "456", "--index", "2"]).Success);
        Assert.False(CliParser.Parse(["login", "--qr", "--username", "alice"]).Success);
        Assert.False(CliParser.Parse(["compare", "123", "--base", "10"]).Success);
        Assert.False(CliParser.Parse(["verify", "123", "--manifest", "10"]).Success);
        Assert.False(CliParser.Parse(["search", "123", "fix", "--from", "2026-02-01", "--to", "2026-01-01"]).Success);
    }

    [Fact]
    public void Parse_LoginDefaultsToQr()
    {
        var r = CliParser.Parse(["login", "--remember"]);
        Assert.True(r.Success, r.Error);
        Assert.True(r.Options!.Qr);
        Assert.True(r.Options.Remember);
    }

    [Fact]
    public void Parse_PreserveTimestampsFlags_DefaultOverrideAndConflict()
    {
        var omitted = CliParser.Parse(["download", "2009463077"]);
        Assert.True(omitted.Success, omitted.Error);
        Assert.Null(omitted.Options!.PreserveTimestamps);

        var disabled = CliParser.Parse(["download", "2009463077", "--no-preserve-timestamps"]);
        Assert.True(disabled.Success, disabled.Error);
        Assert.False(disabled.Options!.PreserveTimestamps);

        var enabled = CliParser.Parse(["download", "2009463077", "--preserve-timestamps"]);
        Assert.True(enabled.Success, enabled.Error);
        Assert.True(enabled.Options!.PreserveTimestamps);

        var conflict = CliParser.Parse(["download", "2009463077", "--preserve-timestamps", "--no-preserve-timestamps"]);
        Assert.False(conflict.Success);
    }

    [Fact]
    public void Parse_HelpWithTopic_PreservesTopic()
    {
        var r = CliParser.Parse(["download", "--help"]);
        Assert.True(r.Success);
        Assert.Equal(CliCommand.Help, r.Options!.Command);
        Assert.Equal("download", r.Options.HelpTopic);
    }

    [Fact]
    public void DiffPath_ParsesAllPrefixes()
    {
        Assert.Equal(new DiffPath("added", "Defs/New.xml"), DiffPath.Parse("+ Defs/New.xml"));
        Assert.Equal(new DiffPath("modified", "About/About.xml"), DiffPath.Parse("~ About/About.xml"));
        Assert.Equal(new DiffPath("removed", "Old.txt"), DiffPath.Parse("- Old.txt"));
        Assert.Equal(new DiffPath("modified", "raw.txt"), DiffPath.Parse("raw.txt"));
    }

    [Fact]
    public void OutputPathPlanner_HandlesSubfolderTemplates()
    {
        var (dir, leaf) = OutputPathPlanner.Plan(
            Path.GetTempPath(),
            "{appid}/{id}-{title}-{manifest}",
            2009463077, 294100, 999, "Harmony", DateTimeOffset.UtcNow);
        Assert.EndsWith("294100", dir);
        Assert.Equal("{id}-{title}-{manifest}", leaf);
    }
}
