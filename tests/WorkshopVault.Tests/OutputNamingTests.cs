using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class OutputNamingTests
{
    [Fact]
    public void FormatFolderName_ReplacesAllTokensAndSanitizes()
    {
        var dt = new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
        var name = OutputNaming.FormatFolderName(
            "{appid}-{id}-{title}-{manifest}-{date}",
            publishedFileId: 42,
            appId: 294100,
            manifestId: 99999,
            title: "My: Awesome / Mod* <v2>.",
            updatedAt: dt);

        Assert.Equal("294100-42-My_Awesome Mod_v2-99999-2026-03-15", name);
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("COM1", "_COM1")]
    [InlineData("LPT9.log", "_LPT9.log")]
    [InlineData("...", "fallback")]
    [InlineData("   ", "fallback")]
    public void SanitizeSegment_GuardsReservedNamesAndEmptyValues(string input, string expected)
    {
        Assert.Equal(expected, OutputNaming.SanitizeSegment(input, fallback: "fallback"));
    }
}
