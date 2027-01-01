using System.Runtime.CompilerServices;
using SteamKit2;
using SteamKit2.Discovery;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Core.Engine;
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

    [Theory]
    [InlineData("file:///ugc/42/mod.zip")]
    [InlineData(@"C:\ugc\42\mod.zip")]
    [InlineData("/ugc/42/mod.zip")]
    [InlineData("ftp://host/ugc/42/mod.zip")]
    [InlineData("http://host/ugc/42/mod.zip")]
    public void LegacyHandle_RequiresHttpsLikeLegacyDownloader(string url)
    {
        var item = MakeItem(1, 42, url);
        Assert.False(item.FileUrlMatchesHandle(42));
        Assert.False(item.IsLegacyUgc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    public async Task VerifyRevision_RejectsLegacyBeforeRequestingDepot(ulong handle)
    {
        await using var client = new WorkshopVaultClient();
        var item = MakeItem(1, handle, "https://host/ugc/42/mod.zip");
        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.VerifyRevisionAsync(item, 42, Path.GetTempPath()).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(WorkshopErrorKind.LegacyNoUrl, ex.Kind);
        Assert.Equal(1UL, ex.PublishedFileId);
    }

    private sealed class PausedLegacyHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Requests) == 1)
                await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("data") };
        }
    }

    [Fact]
    public async Task LegacyDownloads_SerializeIdenticalPartialPathsAndAllowWaiterCancellation()
    {
        var dir = Directory.CreateTempSubdirectory("wv-legacy-lock-");
        var handler = new PausedLegacyHandler();
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task Download(CancellationToken ct) => LegacyDownloader.DownloadAsync(http, 42, "https://host/ugc/9001/file",
            dir.FullName, "file.zip", 1024, resume: true, ct: ct);
        try
        {
            var first = Download(timeout.Token);
            var second = Download(timeout.Token);
            using var cancel = new CancellationTokenSource();
            var cancelled = Download(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Equal(1, handler.Requests);
            Assert.False(second.IsCompleted);
            handler.Release.SetResult();
            await Task.WhenAll(first, second);
            Assert.Equal(2, handler.Requests);
            Assert.Equal("data", File.ReadAllText(Assert.Single(dir.GetFiles("*.zip")).FullName));
        }
        finally
        {
            handler.Release.TrySetResult();
            dir.Delete(true);
        }
    }

    private sealed class BlockingStore : ICredentialStore
    {
        public int Reads;
        public CredentialRecord? Rejected;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CredentialRecord Load() => new($"alice{Interlocked.Increment(ref Reads)}", "saved");
        public bool HasSavedLogin() => Load() != null;
        public string GetSavedAccountName() => Load().AccountName;
        public bool ForgetMatching(CredentialRecord expected)
        {
            Rejected = expected;
            Started.TrySetResult();
            Release.Task.Wait(TimeSpan.FromSeconds(10));
            Finished.TrySetResult();
            throw new IOException("Keyring unavailable");
        }
        public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious, bool checkExpectedPrevious) =>
            throw new NotSupportedException();
        public bool Forget() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractiveLogin_SessionStatusOnlyUsesCommittedCredentials(bool remember)
    {
        var store = new MutableCredentialStore(new("previous", "old"));
        await using var client = CreateClient(new Transport(), store);
        var login = client.AuthService.BeginInteractiveLogin(remember);
        var prepared = login.Prepare(new("alice", "new"));
        await client.ConnectAndLoginLockedAsync(() => Task.FromResult<SteamAuthService.PreparedLogOn?>(prepared),
            CancellationToken.None);

        Assert.Equal(remember ? "alice" : "previous", store.Current?.AccountName);
        store.Current = remember ? null : new("other", "different");
        var status = client.SessionStatus;
        Assert.True(status.IsLoggedIn);
        Assert.False(status.IsAnonymous);
        Assert.Equal("alice", status.AccountName);
        Assert.Equal(remember, status.HasSavedLogin);
        Assert.Equal(remember ? "alice" : null, status.SavedAccountName);
        Assert.Equal(remember ? 1 : 0, store.Reads); // Only the pre-prompt snapshot.
    }

    [Fact]
    public async Task AuthStatus_UsesOneConsistentCredentialSnapshot()
    {
        var store = new BlockingStore();
        await using var client = new WorkshopVaultClient(credentialStore: store);
        var status = client.AuthStatus;
        Assert.True(status.HasSavedLogin);
        Assert.Equal("alice1", status.SavedAccountName);
        Assert.Equal(1, store.Reads);
    }

    private sealed class Transport : WorkshopVaultClient.ISessionTransport
    {
        public List<string> Attempts { get; } = [];
        public WorkshopVaultClient.SessionCallbacks Callbacks { get; private set; } = null!;
        public Action<CancellationToken>? OnPrepareDirectory;
        public Action? OnConnect;
        public Action? OnDisconnect;
        public Action? OnLogOn;
        public SteamAuthService.PreparedLogOn? LastLogOnPrepared;
        public int LogOns, LogOffs, Disconnects, DirectoryReads;
        public bool Cached;
        public Task<bool> PrepareDirectoryAsync(SteamConfiguration config, CancellationToken ct)
        {
            DirectoryReads++;
            OnPrepareDirectory?.Invoke(ct);
            config.ServerList.ReplaceList(
                Enumerable.Range(1, 5).Select(i => ServerRecord.CreateWebSocketServer($"cm{i}.invalid:443")).ToArray(),
                false, DateTime.UtcNow);
            return Task.FromResult(Cached && DirectoryReads == 1);
        }
        public void Connect(ServerRecord? server, WorkshopVaultClient.SessionCallbacks callbacks)
        {
            Callbacks = callbacks;
            Attempts.Add(WorkshopVaultClient.CmServerKey(server!));
            OnConnect?.Invoke();
        }
        public void LogOn(SteamAuthService.PreparedLogOn? prepared)
        {
            LastLogOnPrepared = prepared;
            LogOns++;
            OnLogOn?.Invoke();
        }
        public void LogOff() => LogOffs++;
        public void Disconnect()
        {
            Disconnects++;
            OnDisconnect?.Invoke();
        }
    }

    private static WorkshopVaultClient CreateClient(Transport transport, ICredentialStore? store = null, int timeoutMs = 1000)
    {
        var client = new WorkshopVaultClient(new WorkshopOptions
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "wv-session-" + Guid.NewGuid().ToString("N")),
            RequestTimeout = TimeSpan.FromMilliseconds(timeoutMs)
        }, store ?? new UnsupportedCredentialStore("no keyring"), transport);
        transport.OnConnect = () => transport.Callbacks.Connected();
        transport.OnDisconnect = () => transport.Callbacks.Disconnected(true);
        transport.OnLogOn = () => transport.Callbacks.LoggedOn(EResult.OK, 1);
        return client;
    }

    private sealed class MessageCounter : IDebugNetworkListener
    {
        public int Sent { get; private set; }
        public void OnIncomingNetworkMessage(EMsg msgType, byte[] data) { }
        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] data) => Sent++;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManifestLease_CannotSendRequestsAfterDisconnectOrReconnect(bool reconnect)
    {
        var transport = new Transport();
        await using var client = CreateClient(transport);
        await client.ConnectAnonymousAsync();
        using var lease = client.AcquireSessionOrThrow();
        var first = lease.Session;
        var sentA = new MessageCounter();
        first.Steam.DebugNetworkListener = sentA;
        var pool = new CdnPool([]);
        var depot = new WorkshopVaultClient.DepotContext(first, 620, 620, [], pool);

        // The base manifest is cached. Retire its connection exactly between the two loads.
        var type = typeof(DepotManifest);
        var manifest = (DepotManifest)Activator.CreateInstance(type, nonPublic: true)!;
        type.GetProperty(nameof(DepotManifest.DepotID))!.SetValue(manifest, 620u);
        type.GetProperty(nameof(DepotManifest.ManifestGID))!.SetValue(manifest, 11UL);
        type.GetProperty(nameof(DepotManifest.Files))!.SetValue(manifest, new List<DepotManifest.FileData>());
        first.Cache!.RememberManifest(620, 11, manifest);
        Assert.Same(manifest, await client.LoadManifestAsync(depot, 11, pool, 42, default));

        transport.Callbacks.Disconnected(false);
        var sentB = new MessageCounter();
        if (reconnect)
        {
            await client.ConnectAnonymousAsync();
            using var next = client.AcquireSessionOrThrow();
            Assert.NotSame(first.Steam, next.Session.Steam);
            Assert.NotSame(first.Depots, next.Session.Depots);
            Assert.NotSame(first.WorkshopDepotIds, next.Session.WorkshopDepotIds);
            next.Session.Steam.DebugNetworkListener = sentB;
        }

        var failure = await Record.ExceptionAsync(() => client.LoadManifestAsync(depot, 12, pool, 42, default));
        Assert.Equal(0, sentB.Sent);
        Assert.Equal(0, sentA.Sent);
        Assert.Equal(WorkshopErrorKind.NetworkError, Assert.IsType<WorkshopException>(failure).Kind);

        using var forbidden = new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
        var auth = await Assert.ThrowsAsync<WorkshopException>(() => depot.Access.RequestAsync<int>(
            "cdn.invalid", _ => throw new SteamKitWebRequestException("403", forbidden)));
        Assert.Equal(WorkshopErrorKind.NetworkError, auth.Kind);
        Assert.Throws<WorkshopException>(() => first.CdnClient);
        Assert.Equal(0, sentB.Sent);
        Assert.Equal(0, sentA.Sent);

        if (reconnect)
        {
            // Positive control: SteamKit reports outbound messages even on our offline transport.
            using var next = client.AcquireSessionOrThrow();
            await Assert.ThrowsAsync<AsyncJobFailedException>(() =>
                next.Session.GetHandler<SteamContent>().GetManifestRequestCode(620, 620, 13));
            Assert.Equal(1, sentB.Sent);
        }
    }

    [Fact]
    public async Task AbandonedTransport_CannotCompleteOrInvalidateANewerSavedLogin()
    {
        var transport = new Transport();
        var store = new BlockingStore();
        store.Release.SetResult();
        await using var client = CreateClient(transport, store, timeoutMs: 10000);
        await client.LoginWithSavedAsync();
        var stale = transport.Callbacks;
        transport.OnDisconnect = null; // let the local disconnect drain expire
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggingOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnConnect = () => connecting.SetResult();
        transport.OnLogOn = () => loggingOn.SetResult();
        var login = client.LoginWithSavedAsync();
        await connecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = transport.Callbacks;
        Assert.NotSame(stale, current);

        void SendStaleEvents()
        {
            stale.Disconnected(false);
            stale.Disconnected(true);
            stale.LoggedOff(EResult.Revoked);
            stale.LoggedOn(EResult.InvalidPassword, 0);
            stale.LoggedOn(EResult.OK, 444);
        }

        SendStaleEvents();
        stale.Connected();
        Assert.False(loggingOn.Task.IsCompleted);
        current.Connected();
        await loggingOn.Task.WaitAsync(TimeSpan.FromSeconds(3));
        SendStaleEvents();
        Assert.False(login.IsCompleted);
        current.LoggedOn(EResult.OK, 123);
        await login.WaitAsync(TimeSpan.FromSeconds(3));
        SendStaleEvents();
        var status = client.AuthStatus;
        Assert.True(status.IsLoggedIn);
        Assert.Equal("alice2", status.AccountName);
        Assert.Equal(123u, status.CellId);
        Assert.Equal(2, transport.Attempts.Count);
        await client.DisposeAsync();
        Assert.Null(store.Rejected);
    }

    [Fact]
    public async Task LoggedOffBetweenOkAndCommit_RejectsExactSavedRecordAndDisposalDrainsWorker()
    {
        var transport = new Transport();
        var store = new BlockingStore();
        await using var client = CreateClient(transport, store);
        transport.OnLogOn = () =>
        {
            transport.Callbacks.LoggedOn(EResult.OK, 1);
            transport.Callbacks.LoggedOff(EResult.Revoked);
        };
        try
        {
            var error = await Assert.ThrowsAsync<WorkshopException>(() => client.LoginWithSavedAsync());
            Assert.Equal(WorkshopErrorKind.NetworkError, error.Kind);
            Assert.False(client.AuthStatus.IsLoggedIn);
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("alice1", store.Rejected?.AccountName);
            Assert.Equal("saved", store.Rejected?.RefreshToken);
            var disposal = client.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            store.Release.SetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(store.Finished.Task.IsCompleted);
        }
        finally { store.Release.TrySetResult(); }
    }

    [Fact]
    public async Task DisposeAsync_DoesNotWaitIndefinitelyForAnUnresponsiveKeyring()
    {
        var transport = new Transport();
        var store = new BlockingStore();
        await using var client = CreateClient(transport, store);
        await client.LoginWithSavedAsync();
        transport.Callbacks.LoggedOff(EResult.Revoked);
        try
        {
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var disposal = client.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            await disposal.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(store.Finished.Task.IsCompleted);
        }
        finally
        {
            store.Release.TrySetResult();
            await store.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateOkBetweenFailedWaitAndRollback_LogsOffAcknowledgedGeneration(bool cancel)
    {
        var transport = new Transport();
        await using var client = CreateClient(transport, timeoutMs: 100);
        using var cancellation = new CancellationTokenSource();
        transport.OnLogOn = cancel ? cancellation.Cancel : null;
        var login = client.ConnectAndLoginLockedAsync(
            () => Task.FromResult<SteamAuthService.PreparedLogOn?>(new(new("alice", "saved"), true, null, true)),
            cancellation.Token, beforeRollback: () => transport.Callbacks.LoggedOn(EResult.OK, 1));
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        else Assert.Equal(WorkshopErrorKind.Timeout, (await Assert.ThrowsAsync<WorkshopException>(() => login)).Kind);
        Assert.Equal(1, transport.LogOffs);
        Assert.Equal(1, transport.Disconnects);
        Assert.False(client.AuthStatus.IsLoggedIn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthCallbacks_CompleteWhileKeyringDeletionIsBlocked(bool loggedOff)
    {
        var store = new BlockingStore();
        var transport = new Transport();
        await using var client = CreateClient(transport, store, timeoutMs: 10000);
        transport.OnLogOn = null;
        var login = client.LoginWithSavedAsync();
        if (loggedOff)
        {
            client.HandleLoggedOn(EResult.OK, 1);
            await login;
        }
        var callback = Task.Run(() =>
        {
            if (loggedOff) client.HandleLoggedOff(EResult.Revoked);
            else client.HandleLoggedOn(EResult.Revoked, 0);
        });
        try
        {
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (!loggedOff)
            {
                var error = await Assert.ThrowsAsync<WorkshopException>(() => login.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.Equal(WorkshopErrorKind.AuthExpired, error.Kind);
            }
            await callback.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(client.AuthStatus.IsLoggedIn);
        }
        finally
        {
            store.Release.TrySetResult();
            await callback;
        }
    }

    [Fact]
    public async Task Reconnect_DrainsPriorCallbackThenRetriesFirstRemoteDisconnect()
    {
        var transport = new Transport();
        await using var client = CreateClient(transport);
        await client.ConnectAnonymousAsync();
        transport.OnDisconnect = null;
        transport.OnConnect = () =>
        {
            if (transport.Attempts.Count == 2) client.HandleDisconnected(false);
            else client.HandleConnected();
        };
        var reconnect = client.ConnectAnonymousAsync();
        try
        {
            Assert.Equal(1, transport.Disconnects);
            Assert.Single(transport.Attempts);
            client.HandleDisconnected(false); // stale remote callback before the local disconnect
            Assert.Single(transport.Attempts);
        }
        finally
        {
            client.HandleDisconnected(true);
        }
        await reconnect;
        Assert.Equal(3, transport.Attempts.Count);
        Assert.Equal(2, transport.LogOns);
        Assert.True(client.AuthStatus.IsLoggedIn);
    }

    [Fact]
    public async Task CmTimeout_RetriesDistinctCandidatesAndExhaustsWithTypedTimeout()
    {
        var transport = new Transport { Cached = true };
        await using var client = CreateClient(transport, timeoutMs: 25);
        transport.OnConnect = null;
        var ex = await Assert.ThrowsAsync<WorkshopException>(() => client.ConnectAnonymousAsync());
        Assert.Equal(WorkshopErrorKind.Timeout, ex.Kind);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(4, transport.Attempts.Distinct().Count());
        Assert.Equal(4, transport.Disconnects);
        Assert.Equal(2, transport.DirectoryReads);
        Assert.Equal(0, transport.LogOns);
    }

    [Fact]
    public async Task CmTimeout_FreshDirectorySurvivesRetryAndSuccess()
    {
        var transport = new Transport();
        await using var client = CreateClient(transport, timeoutMs: 50);
        var path = client.Options.DirectoryCachePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "fresh");
            transport.OnConnect = () =>
            {
                if (transport.Attempts.Count == 2) client.HandleConnected();
            };
            await client.ConnectAnonymousAsync();
            Assert.Equal("fresh", File.ReadAllText(path));
            Assert.Equal(1, transport.DirectoryReads);
            Assert.Equal(2, transport.Attempts.Count);
            Assert.Equal(1, transport.LogOns);
        }
        finally { Directory.Delete(client.Options.DataDirectory, true); }
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("save")]
    public async Task FailedLogOn_RetiresConnectionAndNeverRetriesAuth(string failure)
    {
        var transport = new Transport();
        await using var client = CreateClient(transport, timeoutMs: 60);
        using var cancel = new CancellationTokenSource();
        if (failure == "reject") transport.OnLogOn = () => client.HandleLoggedOn(EResult.InvalidPassword, 0);
        if (failure == "timeout") transport.OnLogOn = null;
        if (failure == "cancel") transport.OnLogOn = cancel.Cancel;
        var prepared = new SteamAuthService.PreparedLogOn(new("a", "b"), true,
            () => throw new WorkshopException(WorkshopErrorKind.IoError, "save failed"), false);
        var login = client.ConnectAndLoginLockedAsync(() => Task.FromResult<SteamAuthService.PreparedLogOn?>(prepared), cancel.Token);
        if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        else
        {
            var error = await Assert.ThrowsAsync<WorkshopException>(() => login);
            Assert.Equal(failure switch
            {
                "reject" => WorkshopErrorKind.AuthFailed,
                "timeout" => WorkshopErrorKind.Timeout,
                _ => WorkshopErrorKind.IoError
            }, error.Kind);
        }
        Assert.Single(transport.Attempts);
        Assert.Equal(1, transport.LogOns);
        Assert.Equal(1, transport.Disconnects);
        if (failure == "save") Assert.Equal(1, transport.LogOffs);
        Assert.False(client.AuthStatus.IsLoggedIn);
        Assert.Throws<WorkshopException>(() => client.EnsureLoggingOnOrThrow(1));
        client.HandleLoggedOn(EResult.OK, 1);
        Assert.False(client.AuthStatus.IsLoggedIn);
        await client.LogoutAsync();
        Assert.Equal(1, transport.Disconnects);
    }

    private sealed class UnexpectedPrompt : ILoginPrompt
    {
        public Task OnQrCodeAsync(string challengeUrl, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string> GetEmailCodeAsync(string emailHint, bool previousCodeWasIncorrect, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> AcceptDeviceConfirmationAsync(CancellationToken ct) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remember_UnavailableStoreFailsBeforeConnectingOrPrompting(bool qr)
    {
        var transport = new Transport();
        await using var client = CreateClient(transport);
        transport.OnConnect = () => throw new InvalidOperationException("Unexpected CM connection");
        var prompt = new UnexpectedPrompt();
        var error = await Assert.ThrowsAsync<WorkshopException>(() => qr
            ? client.LoginWithQrAsync(prompt, remember: true)
            : client.LoginWithCredentialsAsync("alice", "test", prompt, remember: true));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, error.Kind);
        Assert.Empty(transport.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remember_SingleSnapshotBeforePasswordEntrySurvivesThroughDeferredSave(bool initiallySaved)
    {
        var store = new MutableCredentialStore(initiallySaved ? new("alice", "old") : null);
        var transport = new Transport();
        await using var client = CreateClient(transport, store);
        // Reject the empty username at the authentication boundary without contacting Steam.
        var error = await Assert.ThrowsAsync<WorkshopException>(() => client.LoginWithPasswordPromptAsync("", () =>
        {
            Assert.Equal(1, store.Reads);
            Assert.Empty(transport.Attempts);
            return "test";
        }, new UnexpectedPrompt(), remember: true));
        Assert.Equal(WorkshopErrorKind.InvalidArgument, error.Kind);
        Assert.Single(transport.Attempts);
        Assert.Equal(1, store.Reads);

        var login = client.AuthService.BeginInteractiveLogin(remember: true);
        store.Current = new("bob", "concurrent");
        var prepared = login.Prepare(new("alice", "new"));
        Assert.Equal(2, store.Reads);
        Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(prepared.DeferredSave!).Kind);
        Assert.Equal("bob", store.Current.AccountName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remember_DpapiRejectsInvalidAncestorBeforePasswordPrompt(bool missingDrive)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dataDir = typeof(CoreRegressionTests).Assembly.Location;
        Assert.True(File.Exists(dataDir));
        if (missingDrive)
        {
            var drives = Directory.GetLogicalDrives();
            var unused = Enumerable.Range('A', 26).Reverse().Select(letter => $@"{(char)letter}:\")
                .First(root => !drives.Contains(root, StringComparer.OrdinalIgnoreCase));
            dataDir = Path.Combine(unused, "WorkshopVault");
        }

        var store = CredentialStoreFactory.CreateDefault(dataDir);
        Assert.Null(store.Load());
        var transport = new Transport();
        await using var client = CreateClient(transport, store);
        var error = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.LoginWithPasswordPromptAsync("alice", () => throw new InvalidOperationException("Unexpected password prompt"),
                new UnexpectedPrompt(), remember: true));
        Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store));
        Assert.Throws<WorkshopException>(() => CredentialStoreFactory.ReadRememberSnapshot(store));
        Assert.Empty(transport.Attempts);
    }

    [Fact]
    public async Task Remember_DpapiRejectsDanglingJunctionBeforePasswordPrompt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("wv-junction-");
        var link = Path.Combine(root.FullName, "link");
        try
        {
            var target = root.CreateSubdirectory("target");
            try
            {
                Directory.CreateSymbolicLink(link, target.FullName);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                var result = SystemProcessRunner.Instance.Run("cmd.exe", ["/d", "/c", "mklink", "/J", link, target.FullName]);
                Assert.Equal(0, result.ExitCode);
            }
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            var store = Assert.IsType<DpapiCredentialStore>(CredentialStoreFactory.CreateDefault(link));
            Assert.Null(store.LoadStrict());
            target.Delete();

            Assert.Null(store.Load());
            Assert.Equal(WorkshopErrorKind.IoError, Assert.Throws<WorkshopException>(() => store.LoadStrict()).Kind);
            Assert.Equal(WorkshopErrorKind.IoError,
                Assert.Throws<WorkshopException>(() => CredentialStoreFactory.VerifyRememberAvailable(store)).Kind);
            var transport = new Transport();
            await using var client = CreateClient(transport, store);
            var prompts = 0;
            var error = await Assert.ThrowsAsync<WorkshopException>(() => client.LoginWithPasswordPromptAsync("alice",
                () => { prompts++; return "test"; }, new UnexpectedPrompt(), remember: true));
            Assert.Equal(WorkshopErrorKind.IoError, error.Kind);
            Assert.Equal(0, prompts);
            Assert.Empty(transport.Attempts);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reconnect_CancellationDuringDrainDoesNotStartAnotherConnection()
    {
        var transport = new Transport();
        await using var client = CreateClient(transport);
        await client.ConnectAnonymousAsync();
        transport.OnDisconnect = null;
        using var cancel = new CancellationTokenSource();
        var reconnect = client.ConnectAnonymousAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconnect);
        Assert.Single(transport.Attempts);
        client.HandleDisconnected(true);
        await client.ConnectAnonymousAsync();
        Assert.Equal(2, transport.LogOns);
    }

    [Fact]
    public async Task Reconnect_MissingLocalCallbackIsBounded()
    {
        var transport = new Transport();
        await using var client = CreateClient(transport);
        await client.ConnectAnonymousAsync();
        transport.OnDisconnect = null;
        await client.ConnectAnonymousAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, transport.LogOns);
    }

    [Fact]
    public async Task Remember_ChecksExplicitNativeStoreEvenIfItIsNotThePlatformDefault()
    {
        var transport = new Transport();
        ICredentialStore unsupported = OperatingSystem.IsWindows()
            ? new MacKeychainCredentialStore()
            : new DpapiCredentialStore(Path.Combine(Path.GetTempPath(), "fixture.dpapi"));
        await using var client = CreateClient(transport, unsupported);
        var error = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.LoginWithQrAsync(new UnexpectedPrompt(), remember: true));
        Assert.Equal(WorkshopErrorKind.PlatformNotSupported, error.Kind);
        Assert.Empty(transport.Attempts);
    }

    private sealed class MutableCredentialStore(CredentialRecord? initial) : ICredentialStore
    {
        private readonly object _sync = new();
        private CredentialRecord? _current = initial;
        public List<string> Events { get; } = [];
        public TaskCompletionSource ForgetCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CredentialRecord? Current
        {
            get { lock (_sync) return _current; }
            set { lock (_sync) _current = value; }
        }

        public void RecordEvent(string name) { lock (_sync) Events.Add(name); }
        public string[] SnapshotEvents() { lock (_sync) return [.. Events]; }

        public int Reads { get; private set; }
        public CredentialRecord? Load() { lock (_sync) { Reads++; return _current; } }
        public bool HasSavedLogin() => Load() != null;
        public string? GetSavedAccountName() => Load()?.AccountName;

        public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
        {
            lock (_sync)
            {
                if (checkExpectedPrevious && !CredentialPayloadCodec.Matches(_current, expectedPrevious))
                    throw new WorkshopException(WorkshopErrorKind.IoError, "Saved credential changed.");
                _current = credentials;
                Events.Add($"save:{credentials.AccountName}");
            }
        }

        public bool Forget()
        {
            lock (_sync)
            {
                var had = _current != null;
                _current = null;
                return had;
            }
        }

        public bool ForgetMatching(CredentialRecord expected)
        {
            lock (_sync)
            {
                var matched = _current != null &&
                    _current.AccountName == expected.AccountName &&
                    _current.RefreshToken == expected.RefreshToken;
                Events.Add($"forget:{expected.AccountName}:{matched}");
                if (matched) _current = null;
                ForgetCompleted.TrySetResult();
                return matched;
            }
        }
    }

    [Fact]
    public async Task EnsureLoggedInAsync_ConcurrentCredentialSwapThrowsRequiresLoginInsteadOfSwitchingAccounts()
    {
        var transport = new Transport();
        var store = new MutableCredentialStore(new CredentialRecord("alice1", "token-1"));
        await using var client = CreateClient(transport, store);

        await client.LoginWithSavedAsync();
        Assert.True(client.AuthStatus.IsLoggedIn);
        Assert.Equal("alice1", client.AuthStatus.AccountName);
        Assert.Equal(1, transport.LogOns);

        // Drop the authenticated session.
        transport.Callbacks.Disconnected(false);
        Assert.False(client.AuthStatus.IsLoggedIn);

        // Swap the saved credentials from alice1 -> alice2 during CM connect (after preflight check).
        transport.OnConnect = () =>
        {
            store.Current = new CredentialRecord("alice2", "token-2");
            transport.Callbacks.Connected();
        };

        var ex = await Assert.ThrowsAsync<WorkshopException>(() => client.EnsureLoggedInAsync(CancellationToken.None));
        Assert.Equal(WorkshopErrorKind.RequiresLogin, ex.Kind);
        Assert.Equal(1, transport.LogOns); // Must NEVER call LogOn for alice2.
        Assert.Equal("alice1", transport.LastLogOnPrepared?.Credentials.AccountName);
        Assert.False(client.AuthStatus.IsLoggedIn);
        Assert.False(client.AuthStatus.IsAnonymous);
    }

    [Fact]
    public async Task InteractiveRememberedLogin_LoggedOffRevokedDuringDeferredSave_RejectsAfterSaveCompletes()
    {
        var transport = new Transport();
        var store = new MutableCredentialStore(null);
        await using var client = CreateClient(transport, store);

        var creds = new CredentialRecord("qr_alice", "interactive-refresh-token");
        var prepared = new SteamAuthService.PreparedLogOn(
            creds,
            Remember: true,
            DeferredSave: () =>
            {
                store.RecordEvent("deferred-start");
                transport.Callbacks.LoggedOff(EResult.Revoked);
                // Give any wrongly-uncoordinated background cleanup a chance to race before Save runs.
                Thread.Sleep(50);
                Assert.False(store.ForgetCompleted.Task.IsCompleted);
                store.Save(creds);
                store.RecordEvent("deferred-end");
            },
            IsSavedToken: false);

        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.ConnectAndLoginLockedAsync(
                () => Task.FromResult<SteamAuthService.PreparedLogOn?>(prepared),
                CancellationToken.None));

        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(client.AuthStatus.IsLoggedIn);
        await store.ForgetCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(store.Current);

        var events = store.SnapshotEvents();
        var endIdx = Array.IndexOf(events, "deferred-end");
        var forgetIdx = Array.IndexOf(events, "forget:qr_alice:True");
        Assert.True(endIdx >= 0 && forgetIdx > endIdx, $"Expected forget after deferred-end; events=[{string.Join(", ", events)}]");
    }

    [Fact]
    public async Task InteractiveRememberedLogin_LoggedOffRevokedBeforeDeferredSave_SkipsPersistence()
    {
        var transport = new Transport();
        var store = new MutableCredentialStore(null);
        await using var client = CreateClient(transport, store);

        var saveCalled = false;
        var creds = new CredentialRecord("qr_bob", "interactive-refresh-token");
        var prepared = new SteamAuthService.PreparedLogOn(
            creds,
            Remember: true,
            DeferredSave: () =>
            {
                saveCalled = true;
                store.Save(creds);
            },
            IsSavedToken: false);

        transport.OnLogOn = () =>
        {
            transport.Callbacks.LoggedOn(EResult.OK, 1);
            transport.Callbacks.LoggedOff(EResult.Revoked);
        };

        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.ConnectAndLoginLockedAsync(
                () => Task.FromResult<SteamAuthService.PreparedLogOn?>(prepared),
                CancellationToken.None));

        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(saveCalled);
        Assert.Null(store.Current);
    }

    [Fact]
    public async Task DisposeAsync_SerializesWithQueuedConnectionsAndSharesCompletion()
    {
        for (var iteration = 0; iteration < 4; iteration++)
        {
            var transport = new Transport();
            var client = CreateClient(transport, timeoutMs: 5000);
            var inConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.OnConnect = () => inConnect.TrySetResult();

            var firstLogin = client.ConnectAnonymousAsync();
            await inConnect.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var queuedLogin = client.ConnectAnonymousAsync();
            await Task.Delay(20);

            var dispose1 = client.DisposeAsync().AsTask();
            var dispose2 = client.DisposeAsync().AsTask();
            await Task.WhenAll(dispose1, dispose2).WaitAsync(TimeSpan.FromSeconds(5));

            var ex1 = await Assert.ThrowsAsync<ObjectDisposedException>(() => firstLogin.WaitAsync(TimeSpan.FromSeconds(3)));
            var ex2 = await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedLogin.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(typeof(WorkshopVaultClient).FullName, ex1.ObjectName);
            Assert.Equal(typeof(WorkshopVaultClient).FullName, ex2.ObjectName);
            Assert.False(client.AuthStatus.IsLoggedIn);

            var afterDispose = await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAnonymousAsync());
            Assert.Equal(typeof(WorkshopVaultClient).FullName, afterDispose.ObjectName);
            var ensureAfterDispose = await Assert.ThrowsAsync<ObjectDisposedException>(() => client.EnsureLoggedInAsync(CancellationToken.None));
            Assert.Equal(typeof(WorkshopVaultClient).FullName, ensureAfterDispose.ObjectName);
        }
    }

    [Fact]
    public async Task SteamTransport_DisposeAsync_IsIdempotentSequentiallyAndConcurrently()
    {
        var cachePath = Path.Combine(Path.GetTempPath(), "wv-transport-dispose-" + Guid.NewGuid().ToString("N"), "cm.bin");
        var transport = new WorkshopVaultClient.SteamTransport(new SteamClient(), new DirectoryCache(cachePath, TimeSpan.FromHours(1)));
        await transport.DisposeAsync();
        await transport.DisposeAsync();
        await Task.WhenAll(transport.DisposeAsync().AsTask(), transport.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task CancelledLoginWithLateRejectedCallback_ProducesZeroUnobservedTaskExceptions()
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (e.Exception.InnerExceptions.Any(inner =>
                    inner is WorkshopException { Kind: WorkshopErrorKind.AuthFailed or WorkshopErrorKind.NetworkError }))
            {
                lock (unobserved) unobserved.Add(e.Exception);
                e.SetObserved();
            }
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                await RunCancelledLoginWithLateFaultAsync(disconnectInsteadOfReject: i % 2 == 1);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }

        Assert.Empty(unobserved);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunCancelledLoginWithLateFaultAsync(bool disconnectInsteadOfReject)
    {
        var transport = new Transport();
        await using var client = CreateClient(transport, timeoutMs: 5000);
        using var cancel = new CancellationTokenSource();
        transport.OnLogOn = cancel.Cancel;

        var login = client.ConnectAndLoginLockedAsync(
            () => Task.FromResult<SteamAuthService.PreparedLogOn?>(new(new("alice", "saved"), true, null, true)),
            cancel.Token,
            beforeRollback: () =>
            {
                if (disconnectInsteadOfReject)
                    transport.Callbacks.Disconnected(false);
                else
                    transport.Callbacks.LoggedOn(EResult.InvalidPassword, 0);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
    }

    [Fact]
    public async Task InteractiveRememberedLogin_DisconnectedThenLoggedOffRevokedDuringDeferredSave_RejectsSavedCredential()
    {
        var transport = new Transport();
        var store = new MutableCredentialStore(null);
        await using var client = CreateClient(transport, store);

        var creds = new CredentialRecord("qr_carol", "revoked-during-save-token");
        WorkshopVaultClient.SessionCallbacks? firstGenCallbacks = null;
        var prepared = new SteamAuthService.PreparedLogOn(
            creds,
            Remember: true,
            DeferredSave: () =>
            {
                firstGenCallbacks = transport.Callbacks;
                store.RecordEvent("deferred-start");
                // Transport disconnects first (setting _phase = Disconnected), then same-generation Revoked arrives.
                transport.Callbacks.Disconnected(false);
                transport.Callbacks.LoggedOff(EResult.Revoked);
                // Cleanup must wait until DeferredSave completes rather than racing ahead of persistence.
                Thread.Sleep(50);
                Assert.False(store.ForgetCompleted.Task.IsCompleted);
                store.Save(creds);
                store.RecordEvent("deferred-end");
            },
            IsSavedToken: false);

        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            client.ConnectAndLoginLockedAsync(
                () => Task.FromResult<SteamAuthService.PreparedLogOn?>(prepared),
                CancellationToken.None));

        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.False(client.AuthStatus.IsLoggedIn);
        await store.ForgetCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(store.Current);

        var events = store.SnapshotEvents();
        var endIdx = Array.IndexOf(events, "deferred-end");
        var forgetIdx = Array.IndexOf(events, "forget:qr_carol:True");
        Assert.True(endIdx >= 0 && forgetIdx > endIdx, $"Expected forget after deferred-end; events=[{string.Join(", ", events)}]");

        // Verify a retired generation's late LoggedOff(Revoked) still cannot invalidate a newer session's credentials.
        var newerCreds = new CredentialRecord("qr_carol", "fresh-token-gen2");
        store.Current = newerCreds;
        await client.LoginWithSavedAsync();
        Assert.True(client.AuthStatus.IsLoggedIn);
        firstGenCallbacks!.Disconnected(false);
        firstGenCallbacks.LoggedOff(EResult.Revoked);
        await Task.Delay(50);
        Assert.True(client.AuthStatus.IsLoggedIn);
        Assert.Equal("fresh-token-gen2", store.Current?.RefreshToken);
    }

    [Fact]
    public async Task DisposeAsync_ThrowingCancellationCallback_DoesNotFaultOrDeadlockAndRetiresTransport()
    {
        var transport = new Transport();
        var client = CreateClient(transport, timeoutMs: 5000);
        var inConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackRan = false;
        var sessionSyncFreeDuringCancel = false;
        CancellationTokenRegistration registration = default;

        transport.OnPrepareDirectory = ct =>
        {
            registration = ct.Register(() =>
            {
                callbackRan = true;
                // Reading AuthStatus from a separate thread would deadlock if _disposeCts.Cancel() ran under _sessionSync.
                sessionSyncFreeDuringCancel = Task.Run(() =>
                {
                    _ = client.AuthStatus;
                    return true;
                }).Wait(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("synthetic cancellation callback failure");
            });
        };
        transport.OnConnect = () => inConnect.TrySetResult();

        try
        {
            var pendingLogin = client.ConnectAnonymousAsync();
            await inConnect.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // DisposeAsync must complete without throwing AggregateException/InvalidOperationException.
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(callbackRan);
            Assert.True(sessionSyncFreeDuringCancel, "_disposeCts.Cancel() must run outside _sessionSync.");
            Assert.True(transport.Disconnects >= 1, "Final transport retirement must still run after throwing cancellation callback.");
            Assert.False(client.AuthStatus.IsLoggedIn);

            var loginEx = await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingLogin.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(typeof(WorkshopVaultClient).FullName, loginEx.ObjectName);
        }
        finally
        {
            registration.Dispose();
        }
    }
}
