using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class WorkshopUrlParserTests
{
    [Theory]
    [InlineData("2009463077", 2009463077UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("  ws:2009463077  ", 2009463077UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("https://steamcommunity.com/sharedfiles/filedetails/?id=123456789", 123456789UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("http://steamcommunity.com/workshop/filedetails/?id=987654321&searchtext=foo", 987654321UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("https://www.steamcommunity.com/sharedfiles/filedetails/?l=english&id=555555#comments", 555555UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("https://steamcommunity.com/workshop/filedetails/collection/?id=333444", 333444UL, WorkshopRefKind.CollectionHint)]
    [InlineData("steamcommunity.com/sharedfiles/filedetails/?id=424242", 424242UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("steam://url/CommunityFilePage/777888", 777888UL, WorkshopRefKind.ItemOrUnknown)]
    [InlineData("steam://openurl/https://steamcommunity.com/sharedfiles/filedetails/?id=111222", 111222UL, WorkshopRefKind.ItemOrUnknown)]
    public void Parse_ValidInputs(string input, ulong expectedId, WorkshopRefKind expectedKind)
    {
        var parsed = WorkshopUrlParser.Parse(input);
        Assert.Equal(expectedId, parsed.Id);
        Assert.Equal(expectedKind, parsed.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("18446744073709551615")]
    [InlineData("https://example.com/sharedfiles/filedetails/?id=12345")]
    [InlineData("not-a-workshop-id")]
    [InlineData("ws:0")]
    public void TryParse_InvalidInputs_ReturnsFalse(string input)
    {
        Assert.False(WorkshopUrlParser.TryParse(input, out _));
        Assert.Throws<WorkshopException>(() => WorkshopUrlParser.Parse(input));
    }

    [Fact]
    public void ParseBatch_MixedSeparators_DeduplicatesInOrder()
    {
        var input = """
            # comment-token
            111, https://steamcommunity.com/sharedfiles/filedetails/?id=222
            ws:111; 333
            """;
        var batch = WorkshopUrlParser.ParseBatch(input, throwOnInvalid: false);
        Assert.Equal([111UL, 222UL, 333UL], batch.Select(x => x.Id).ToArray());
    }
}
