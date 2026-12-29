using SteamKit2;
using SteamKit2.Discovery;
using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class CoreRegressionTests
{
    private static WorkshopItemDetails MakeItem(
        ulong id,
        ulong hContentFile,
        string fileUrl,
        string fileName = "",
        uint fileType = 0) =>
        new(
            PublishedFileId: id,
            ConsumerAppId: 620,
            CreatorAppId: 620,
            Title: $"Item {id}",
            Description: "",
            CreatorSteamId: 1,
            FileSize: 1024,
            TimeCreated: DateTimeOffset.FromUnixTimeSeconds(100),
            TimeUpdated: DateTimeOffset.FromUnixTimeSeconds(200),
            Visibility: WorkshopVisibility.Public,
            Banned: false,
            FileType: fileType,
            Tags: [],
            Children: [],
            PreviewUrl: "",
            HContentFile: hContentFile,
            FileUrl: fileUrl,
            FileName: fileName,
            ResultCode: (int)EResult.OK);

    [Fact]
    public void LegacyUgc_RecognizesMatchingHandleUrlAndEnforcesStrictManifestPinning()
    {
        const ulong portalHandle = 487825736991559048UL;
        const ulong portalOlderHandle = 558690430797049932UL;
        const ulong skyrimHandle = 524904249274118717UL;

        var portal = MakeItem(
            68459208,
            portalHandle,
            "https://cdn.steamusercontent.com/ugc/487825736991559048/8605FB55AB594DCA535DEBAA9F25E460C0CCD215/",
            "mymaps/1333342242.bsp");
        var skyrim = MakeItem(
            7375,
            skyrimHandle,
            "https://cdn.steamusercontent.com/ugc/524904249274118717/7A889553D2C2A55FEF3F3D0C566B38BF5CD971FF/",
            "portal2mod.ckm");
        var pureLegacy = MakeItem(
            1234,
            0,
            "https://cdn.steamusercontent.com/ugc/1234/ABCDEF/");
        var mismatchedHandle = MakeItem(
            9999,
            222222UL,
            "https://cdn.steamusercontent.com/ugc/111111/ABCDEF/");
        var collectionWithUrl = MakeItem(
            68540935,
            594718282700004573UL,
            "https://cdn.steamusercontent.com/ugc/594718282700004573/ABCDEF/",
            fileType: 2);
        var modernDepot = MakeItem(
            2009463077,
            2123993332821278711UL,
            "");

        Assert.True(portal.IsLegacyUgc);
        Assert.True(portal.FileUrlMatchesHandle(portalHandle));
        Assert.False(portal.FileUrlMatchesHandle(portalOlderHandle));
        Assert.True(skyrim.IsLegacyUgc);
        Assert.True(pureLegacy.IsLegacyUgc);
        Assert.False(mismatchedHandle.IsLegacyUgc);
        Assert.False(collectionWithUrl.IsLegacyUgc);
        Assert.False(modernDepot.IsLegacyUgc);

        // Latest / unpinned and exact current UGC handle route to LegacyDownloader.
        Assert.True(WorkshopVaultClient.TryValidateLegacyDownload(portal, null));
        Assert.True(WorkshopVaultClient.TryValidateLegacyDownload(portal, 0));
        Assert.True(WorkshopVaultClient.TryValidateLegacyDownload(portal, portalHandle));
        Assert.True(WorkshopVaultClient.TryValidateLegacyDownload(skyrim, null));
        Assert.True(WorkshopVaultClient.TryValidateLegacyDownload(pureLegacy, null));

        // Pinning a different historical manifest ID must NEVER silently serve current file_url.
        var portalPinnedEx = Assert.Throws<WorkshopException>(() =>
            WorkshopVaultClient.TryValidateLegacyDownload(portal, portalOlderHandle));
        Assert.Equal(WorkshopErrorKind.PurgedOrUnavailableManifest, portalPinnedEx.Kind);

        var purePinnedEx = Assert.Throws<WorkshopException>(() =>
            WorkshopVaultClient.TryValidateLegacyDownload(pureLegacy, 555UL));
        Assert.Equal(WorkshopErrorKind.PurgedOrUnavailableManifest, purePinnedEx.Kind);

        // Non-legacy items do not route to LegacyDownloader.
        Assert.False(WorkshopVaultClient.TryValidateLegacyDownload(mismatchedHandle, null));
        Assert.False(WorkshopVaultClient.TryValidateLegacyDownload(collectionWithUrl, null));
        Assert.False(WorkshopVaultClient.TryValidateLegacyDownload(modernDepot, null));
    }

    [Fact]
    public void ChunkProgressTracker_RemainsNonNegativeAndMonotonicDuringBasisReuse()
    {
        var tracker = new WorkshopVaultClient.ChunkProgressTracker();

        // Exact live-e2e sequence from Harmony --basis (reused callback fires before write completes).
        tracker.RecordReused(221_865);
        tracker.RecordWritten(5_605);
        var s1 = tracker.GetProgressSnapshot();
        Assert.Equal(0, s1.BytesDownloaded);
        Assert.Equal(5_605, s1.BytesReused);
        Assert.Equal(1, s1.ChunksCompleted);

        tracker.RecordWritten(221_865);
        var s2 = tracker.GetProgressSnapshot();
        Assert.Equal(5_605, s2.BytesDownloaded);
        Assert.Equal(221_865, s2.BytesReused);
        Assert.Equal(2, s2.ChunksCompleted);

        // Interleave a second reused chunk whose callback races ahead of another downloaded chunk write.
        tracker.RecordReused(100_000);
        tracker.RecordWritten(10_000);
        var s3 = tracker.GetProgressSnapshot();
        Assert.True(s3.BytesDownloaded >= s2.BytesDownloaded);
        Assert.True(s3.BytesReused >= s2.BytesReused);
        Assert.Equal(5_605 + 221_865 + 10_000, s3.BytesDownloaded + s3.BytesReused);

        tracker.RecordWritten(100_000);
        tracker.RecordRepeated(2_779);
        var s4 = tracker.GetProgressSnapshot();
        Assert.Equal(15_605, s4.BytesDownloaded);
        Assert.Equal(321_865, s4.BytesReused);
        Assert.Equal(2_779, s4.BytesRepeated);
        Assert.Equal(4, s4.ChunksCompleted);

        var final = tracker.GetFinalSnapshot();
        Assert.Equal(15_605, final.BytesDownloaded);
        Assert.Equal(321_865, final.BytesReused);
        Assert.Equal(2_779, final.BytesRepeated);
        Assert.Equal(4, final.ChunksCompleted);
    }

    [Fact]
    public async Task CmConnectRetry_RetriesTransientNetworkDisconnectsAcrossDistinctEndpoints()
    {
        var ws1 = ServerRecord.CreateWebSocketServer("cm1.invalid:443");
        var ws2 = ServerRecord.CreateWebSocketServer("cm2.invalid:443");
        var tcp1 = ServerRecord.CreateServer("cm3.invalid", 27017, ProtocolTypes.Tcp);
        var all = new[] { ws1, ws2, tcp1 };
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var c0 = WorkshopVaultClient.SelectNextCmCandidate(all, ProtocolTypes.Tcp | ProtocolTypes.WebSocket, ws1, tried, false, default);
        var c1 = WorkshopVaultClient.SelectNextCmCandidate(all, ProtocolTypes.Tcp | ProtocolTypes.WebSocket, ws1, tried, false, ProtocolTypes.WebSocket);
        var c2 = WorkshopVaultClient.SelectNextCmCandidate(all, ProtocolTypes.Tcp | ProtocolTypes.WebSocket, ws2, tried, true, ProtocolTypes.WebSocket);
        var c3 = WorkshopVaultClient.SelectNextCmCandidate(all, ProtocolTypes.Tcp | ProtocolTypes.WebSocket, ws1, tried, false, ProtocolTypes.Tcp);

        Assert.Equal(ws1, c0);
        Assert.Equal(ws2, c1);
        Assert.Equal(tcp1, c2);
        Assert.Null(c3);

        // Retries transient NetworkError and succeeds on 3rd attempt.
        var attempts = 0;
        await WorkshopVaultClient.ExecuteWithCmRetryAsync(
            WorkshopVaultClient.MaxCmConnectAttempts,
            (attempt, _) =>
            {
                attempts++;
                if (attempt < 2)
                    throw new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam.");
                return Task.CompletedTask;
            },
            _ => TimeSpan.Zero,
            CancellationToken.None);
        Assert.Equal(3, attempts);

        // Stops at maxAttempts when every attempt hits NetworkError.
        var exhausted = 0;
        var netEx = await Assert.ThrowsAsync<WorkshopException>(() =>
            WorkshopVaultClient.ExecuteWithCmRetryAsync(
                3,
                (_, _) =>
                {
                    exhausted++;
                    throw new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam.");
                },
                _ => TimeSpan.Zero,
                CancellationToken.None));
        Assert.Equal(WorkshopErrorKind.NetworkError, netEx.Kind);
        Assert.Equal(3, exhausted);

        // Does NOT retry fatal auth or argument errors.
        var fatalAttempts = 0;
        var authEx = await Assert.ThrowsAsync<WorkshopException>(() =>
            WorkshopVaultClient.ExecuteWithCmRetryAsync(
                4,
                (_, _) =>
                {
                    fatalAttempts++;
                    throw new WorkshopException(WorkshopErrorKind.AuthFailed, "Invalid password.");
                },
                _ => TimeSpan.Zero,
                CancellationToken.None));
        Assert.Equal(WorkshopErrorKind.AuthFailed, authEx.Kind);
        Assert.Equal(1, fatalAttempts);

        // Does NOT retry when CancellationToken is cancelled.
        using var cts = new CancellationTokenSource();
        var cancelAttempts = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            WorkshopVaultClient.ExecuteWithCmRetryAsync(
                4,
                (_, ct) =>
                {
                    cancelAttempts++;
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                _ => TimeSpan.Zero,
                cts.Token));
        Assert.Equal(1, cancelAttempts);
    }
}
