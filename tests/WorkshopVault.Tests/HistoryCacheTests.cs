using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class HistoryCacheTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-history-");

    public void Dispose() => _root.Delete(recursive: true);

    private static WorkshopRevision Rev(ulong manifest, uint ts, string raw) =>
        new(manifest, DateTimeOffset.FromUnixTimeSeconds(ts), ts, raw, BbCodeStripper.ToPlainText(raw));

    [Fact]
    public void SaveAndRead_RoundTripsWithStalenessAndTamperDetection()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var cache = new HistoryCache(_root.FullName, TimeSpan.FromMinutes(15), clock: () => now);
        var rows = new[]
        {
            Rev(200, 1_700_000_200, "[b]Added[/b] laser sword"),
            Rev(100, 1_700_000_100, "[1.5] Initial release")
        };

        var saved = cache.Save(42, 200, DateTimeOffset.FromUnixTimeSeconds(1_700_000_200), rows, 2);
        Assert.True(saved.Indexed);
        Assert.True(saved.Rows[0].IsCurrent);
        Assert.False(saved.Rows[1].IsCurrent);

        var loaded = cache.Read(42);
        Assert.NotNull(loaded);
        Assert.True(loaded!.FromCache);
        Assert.False(loaded.Stale);
        Assert.Equal(2, loaded.Rows.Count);
        Assert.Equal("Added laser sword", loaded.Rows[0].PlainNotes);

        // Staleness check
        var later = new HistoryCache(_root.FullName, TimeSpan.FromMinutes(15), clock: () => now.AddMinutes(20));
        Assert.True(later.Read(42)!.Stale);

        // Tamper detection
        var path = cache.GetIndexPath(42);
        var text = File.ReadAllText(path).Replace("laser sword", "hacked item");
        File.WriteAllText(path, text);
        Assert.Null(cache.Read(42));
    }

    [Fact]
    public async Task UpdateIncremental_MergesNewHeadWhenOverlapMatches()
    {
        var cache = new HistoryCache(_root.FullName);
        var initial = new[]
        {
            Rev(4, 400, "v4"),
            Rev(3, 300, "v3"),
            Rev(2, 200, "v2"),
            Rev(1, 100, "v1")
        };
        cache.Save(77, 4, DateTimeOffset.FromUnixTimeSeconds(400), initial, 4);

        var fullCalled = false;
        var updatedRemote = new[]
        {
            Rev(5, 500, "v5"),
            Rev(4, 400, "v4"),
            Rev(3, 300, "v3"),
            Rev(2, 200, "v2"),
            Rev(1, 100, "v1")
        };

        var merged = await cache.UpdateIncrementalAsync(
            77, 5, DateTimeOffset.FromUnixTimeSeconds(500),
            (offset, count, _) => Task.FromResult<(IReadOnlyList<WorkshopRevision>, uint)>(
                (updatedRemote.Skip((int)offset).Take((int)count).ToArray(), (uint)updatedRemote.Length)),
            _ =>
            {
                fullCalled = true;
                return Task.FromResult<(IReadOnlyList<WorkshopRevision>, uint)>((updatedRemote, (uint)updatedRemote.Length));
            },
            pageSize: 4);

        Assert.False(fullCalled);
        Assert.Equal(5u, merged.Total);
        Assert.Equal([5UL, 4UL, 3UL, 2UL, 1UL], merged.Rows.Select(r => r.ManifestId).ToArray());
        Assert.True(merged.Rows[0].IsCurrent);
        Assert.False(merged.Rows[1].IsCurrent);
    }

    [Fact]
    public void Search_SupportsSubstringRegexManifestAndDateRange()
    {
        var cache = new HistoryCache(_root.FullName);
        var rows = new[]
        {
            Rev(3003, (uint)new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), "[b]Perf[/b] fix #12"),
            Rev(2002, (uint)new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), "Added [i]UI[/i] theme"),
            Rev(0, (uint)new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), "Description tweak")
        };
        cache.Save(99, 3003, DateTimeOffset.FromUnixTimeSeconds(rows[0].Timestamp), rows, 3);

        var byPlain = cache.Search(99, new HistorySearchQuery(Text: "perf fix"));
        Assert.Equal(1, byPlain.TotalMatches);
        Assert.Equal(3003UL, byPlain.Matches[0].ManifestId);

        var byRegex = cache.Search(99, new HistorySearchQuery(RegexPattern: @"#\d+"));
        Assert.Equal(1, byRegex.TotalMatches);

        var byManifest = cache.Search(99, new HistorySearchQuery(Text: "2002"));
        Assert.Equal(1, byManifest.TotalMatches);

        var byDate = cache.Search(99, new HistorySearchQuery(
            From: new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero),
            To: new DateTimeOffset(2026, 4, 30, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(1, byDate.TotalMatches);
        Assert.Equal(2002UL, byDate.Matches[0].ManifestId);

        var manifestOnly = cache.Search(99, new HistorySearchQuery(HasManifestOnly: true));
        Assert.Equal(2, manifestOnly.TotalMatches);
    }
}
