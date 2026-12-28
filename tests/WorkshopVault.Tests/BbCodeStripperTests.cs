using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class BbCodeStripperTests
{
    [Fact]
    public void ToPlainText_HandlesCommonWorkshopFormatting()
    {
        var input = """
            [h1]Release 2.0[/h1]
            [b]Fixed[/b] crash with [url=https://example.invalid]docs[/url].
            [list]
            [*] [1.6] Compatibility update
            [*] [Auto-generated text]: synced locales
            [/list]
            [spoiler]Hidden note[/spoiler]
            [noparse][b]literal[/b][/noparse]
            [img=https://example.invalid/pic.png][/img]
            """;

        var plain = BbCodeStripper.ToPlainText(input);
        Assert.Contains("Release 2.0", plain);
        Assert.Contains("Fixed crash with docs.", plain);
        Assert.Contains("• [1.6] Compatibility update", plain);
        Assert.Contains("• [Auto-generated text]: synced locales", plain);
        Assert.Contains("Hidden note", plain);
        Assert.Contains("[b]literal[/b]", plain);
        Assert.Contains("[image: https://example.invalid/pic.png]", plain);
        Assert.DoesNotContain("[h1]", plain);
        Assert.DoesNotContain("[spoiler]", plain);
    }

    [Fact]
    public void StripMarkup_PreservesBracketedVersionLabels()
    {
        var line = "[b][1.6] Fixed[/b] [color=#fff]typo[/color] and [Auto-generated text]: OK";
        var stripped = BbCodeStripper.StripMarkup(line);
        Assert.Equal("[1.6] Fixed typo and [Auto-generated text]: OK", stripped);
    }

    [Fact]
    public void ToPlainText_HandlesTablesAndCodeBlocks()
    {
        var input = "[table][tr][th]Key[/th][th]Val[/th][/tr][tr][td]A[/td][td]1[/td][/tr][/table]\n[code]var x = [b]1[/b];[/code]";
        var plain = BbCodeStripper.ToPlainText(input);
        Assert.Contains("Key | Val", plain);
        Assert.Contains("A | 1", plain);
        Assert.Contains("  var x = [b]1[/b];", plain);
    }

    [Fact]
    public void SummaryLine_SkipsBlankLinesAndTruncates()
    {
        var summary = BbCodeStripper.SummaryLine("\n\n  [b]Major update[/b] " + new string('x', 200), maxLength: 40);
        Assert.StartsWith("Major update", summary);
        Assert.EndsWith("…", summary);
        Assert.True(summary.Length <= 41);
    }
}
