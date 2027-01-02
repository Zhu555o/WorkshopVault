using System.Reflection;
using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class SessionLeaseRegressionTests : IDisposable
{
    private const ulong PrivateItemId = 9001001UL;
    private const ulong CurrentManifestId = 2222222222222222222UL;
    private const ulong HistoricalManifestId = 1111111111111111111UL;
    private const uint SampleAppId = 620u;

    private readonly DirectoryInfo _tempDir = Directory.CreateTempSubdirectory("wv-r5fh01-");

    public void Dispose()
    {
        try { _tempDir.Delete(recursive: true); }
        catch { }
    }

    private sealed class OfflineTransport : WorkshopVaultClient.ISessionTransport
    {
        public WorkshopVaultClient.SessionCallbacks Callbacks { get; private set; } = null!;
        public int LogOns { get; private set; }

        public Task<bool> PrepareDirectoryAsync(SteamConfiguration config, CancellationToken ct)
        {
            config.ServerList.ReplaceList(
                [ServerRecord.CreateWebSocketServer("cm1.invalid:443")],
                false,
                DateTime.UtcNow);
            return Task.FromResult(false);
        }

        public void Connect(ServerRecord? server, WorkshopVaultClient.SessionCallbacks callbacks)
        {
            Callbacks = callbacks;
            callbacks.Connected();
        }

        public void Disconnect() => Callbacks?.Disconnected(true);

        public void LogOn(SteamAuthService.PreparedLogOn? prepared)
        {
            LogOns++;
            Callbacks.LoggedOn(EResult.OK, 1);
        }

        public void LogOff() { }
    }

    private sealed class InMemoryStore(CredentialRecord? initial) : ICredentialStore
    {
        private readonly object _sync = new();
        private CredentialRecord? _current = initial;

        public CredentialRecord? Current
        {
            get { lock (_sync) return _current; }
            set { lock (_sync) _current = value; }
        }

        public CredentialRecord? Load() { lock (_sync) return _current; }
        public bool HasSavedLogin() => Load() != null;
        public string? GetSavedAccountName() => Load()?.AccountName;
        public void Save(CredentialRecord credentials, CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
        {
            lock (_sync) _current = credentials;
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
                if (_current?.AccountName != expected.AccountName || _current.RefreshToken != expected.RefreshToken)
                    return false;
                _current = null;
                return true;
            }
        }
    }

    private sealed record CapturedOutbound(EMsg MsgType, ulong SourceJobId, string TargetJobName, byte[] RawData);

    private sealed class OutboundRecorder : IDebugNetworkListener
    {
        private readonly object _sync = new();
        private readonly List<CapturedOutbound> _messages = [];
        private readonly Queue<TaskCompletionSource<CapturedOutbound>> _waiters = new();
        private int _readCursor;

        public int Count
        {
            get { lock (_sync) return _messages.Count; }
        }

        public IReadOnlyList<CapturedOutbound> Snapshot()
        {
            lock (_sync) return [.. _messages];
        }

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] data) { }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] data)
        {
            ulong sourceJobId = 0;
            var targetJobName = "";
            if (msgType is EMsg.ServiceMethodCallFromClient or EMsg.ServiceMethodCallFromClientNonAuthed)
            {
                var packet = new PacketClientMsgProtobuf(msgType, data);
                sourceJobId = packet.SourceJobID;
                var generic = new ClientMsgProtobuf<CPublishedFile_GetDetails_Request>(packet);
                targetJobName = generic.Header.Proto.target_job_name ?? "";
            }

            var captured = new CapturedOutbound(msgType, sourceJobId, targetJobName, data.ToArray());
            TaskCompletionSource<CapturedOutbound>? waiter = null;
            lock (_sync)
            {
                _messages.Add(captured);
                if (_waiters.Count > 0 && _readCursor < _messages.Count)
                {
                    waiter = _waiters.Dequeue();
                    _readCursor++;
                }
            }
            waiter?.TrySetResult(captured);
        }

        public Task<CapturedOutbound> WaitNextAsync(CancellationToken ct = default)
        {
            lock (_sync)
            {
                if (_readCursor < _messages.Count)
                    return Task.FromResult(_messages[_readCursor++]);

                var tcs = new TaskCompletionSource<CapturedOutbound>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(tcs);
                return tcs.Task.WaitAsync(ct);
            }
        }
    }

    private sealed class PausingSynchronizationContext : SynchronizationContext
    {
        private readonly object _sync = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private TaskCompletionSource? _nextPosted;
        private bool _paused = true;

        public override void Post(SendOrPostCallback d, object? state)
        {
            bool runNow;
            TaskCompletionSource? signal = null;
            lock (_sync)
            {
                if (_paused)
                {
                    _queue.Enqueue((d, state));
                    signal = _nextPosted;
                    _nextPosted = null;
                    runNow = false;
                }
                else
                {
                    runNow = true;
                }
            }
            signal?.TrySetResult();
            if (runNow)
                ThreadPool.UnsafeQueueUserWorkItem(_ => d(state), null);
        }

        public Task WaitForPostedAsync(CancellationToken ct = default)
        {
            lock (_sync)
            {
                if (_queue.Count > 0)
                    return Task.CompletedTask;
                _nextPosted ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _nextPosted.Task.WaitAsync(ct);
            }
        }

        public bool TryRunOneSynchronously(bool preserveContext = false)
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_sync)
            {
                if (_queue.Count == 0) return false;
                item = _queue.Dequeue();
            }

            var prev = Current;
            SetSynchronizationContext(preserveContext ? this : null);
            try { item.Callback(item.State); }
            finally { SetSynchronizationContext(prev); }
            return true;
        }

        public void ResumeAndDrainOnThreadPool()
        {
            List<(SendOrPostCallback Callback, object? State)> drained;
            lock (_sync)
            {
                _paused = false;
                drained = [.. _queue];
                _queue.Clear();
            }
            foreach (var (cb, st) in drained)
                ThreadPool.UnsafeQueueUserWorkItem(_ => cb(st), null);
        }
    }

    private WorkshopVaultClient CreateClient(OfflineTransport transport, ICredentialStore store, int timeoutMs = 5000) =>
        new(
            new WorkshopOptions
            {
                DataDirectory = Path.Combine(_tempDir.FullName, "data-" + Guid.NewGuid().ToString("N")),
                RequestTimeout = TimeSpan.FromMilliseconds(timeoutMs)
            },
            store,
            transport);

    private static TTask StartOnContext<TTask>(SynchronizationContext context, Func<TTask> start)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try { return start(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static async Task DrainInnerContinuationsAsync(
        PausingSynchronizationContext syncCtx,
        int innerStepsToDrain,
        CancellationToken ct)
    {
        for (var i = 0; i < innerStepsToDrain; i++)
        {
            await syncCtx.WaitForPostedAsync(ct);
            Assert.True(syncCtx.TryRunOneSynchronously());
        }
        await syncCtx.WaitForPostedAsync(ct);
    }

    private static PublishedFileDetails MakePrivateDepotDetails(
        ulong id = PrivateItemId,
        ulong hcontent = CurrentManifestId,
        uint visibility = (uint)WorkshopVisibility.Private) =>
        new()
        {
            publishedfileid = id,
            consumer_appid = SampleAppId,
            creator_appid = SampleAppId,
            title = $"Private Item {id}",
            creator = 76561198000000001UL,
            file_size = 4096,
            time_created = 1700000000,
            time_updated = 1700001000,
            visibility = visibility,
            banned = false,
            file_type = 0,
            hcontent_file = hcontent,
            result = (uint)EResult.OK
        };

    private static PublishedFileDetails MakePrivateLegacyDetails(ulong id = PrivateItemId) =>
        new()
        {
            publishedfileid = id,
            consumer_appid = SampleAppId,
            creator_appid = SampleAppId,
            title = $"Private Legacy {id}",
            creator = 76561198000000001UL,
            file_size = 1024,
            time_created = 1700000000,
            time_updated = 1700001000,
            visibility = (uint)WorkshopVisibility.Private,
            banned = false,
            file_type = 0,
            hcontent_file = 487825736991559048UL,
            file_url = "https://cdn.steamusercontent.com/ugc/487825736991559048/DEADBEEF/",
            filename = "legacy.bsp",
            result = (uint)EResult.OK
        };

    private static PublishedFileDetails MakePrivateCollectionDetails(ulong id, params ulong[] children)
    {
        var details = new PublishedFileDetails
        {
            publishedfileid = id,
            consumer_appid = SampleAppId,
            creator_appid = SampleAppId,
            title = $"Private Collection {id}",
            creator = 76561198000000001UL,
            time_created = 1700000000,
            time_updated = 1700001000,
            visibility = (uint)WorkshopVisibility.Private,
            banned = false,
            file_type = 2,
            result = (uint)EResult.OK
        };
        foreach (var childId in children)
            details.children.Add(new PublishedFileDetails.Child { publishedfileid = childId });
        return details;
    }

    private static void DeliverDetailsResponse(
        SteamClient steamClient,
        CapturedOutbound request,
        params PublishedFileDetails[] items)
    {
        var body = new CPublishedFile_GetDetails_Response();
        body.publishedfiledetails.AddRange(items);
        DeliverServiceResponse(steamClient, request, body);
    }

    private static void DeliverHistoryResponse(
        SteamClient steamClient,
        CapturedOutbound request,
        uint total,
        params (ulong ManifestId, uint Timestamp, string Notes)[] entries)
    {
        var body = new CPublishedFile_GetChangeHistory_Response { total = total };
        foreach (var (manifestId, timestamp, notes) in entries)
        {
            body.changes.Add(new CPublishedFile_GetChangeHistory_Response.ChangeLog
            {
                manifest_id = manifestId,
                timestamp = timestamp,
                change_description = notes
            });
        }
        DeliverServiceResponse(steamClient, request, body);
    }

    private static void DeliverServiceResponse<TBody>(
        SteamClient steamClient,
        CapturedOutbound request,
        TBody body,
        EResult result = EResult.OK)
        where TBody : ProtoBuf.IExtensible, new()
    {
        var response = new ClientMsgProtobuf<TBody>(EMsg.ServiceMethodResponse);
        response.Header.Proto.jobid_target = request.SourceJobId;
        response.Header.Proto.target_job_name = request.TargetJobName;
        response.Header.Proto.eresult = (int)result;
        response.Body = body;

        var packet = new PacketClientMsgProtobuf(EMsg.ServiceMethodResponse, response.Serialize());
        steamClient.GetHandler<SteamUnifiedMessages>()!.HandleMsg(packet);
    }

    private static void MarkOfflineSteamConnected(SteamClient steamClient)
    {
        var prop = typeof(CMClient).GetProperty(
            nameof(CMClient.IsConnected),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        prop.SetValue(steamClient, true);
    }

    private async Task<(WorkshopVaultClient.SessionHandle SessionA, OutboundRecorder RecorderA)> LoginAccountAAsync(
        WorkshopVaultClient client)
    {
        await client.LoginWithSavedAsync();
        Assert.Equal("accountA", client.SessionStatus.AccountName);
        using var leaseA = client.AcquireSessionOrThrow();
        var sessionA = leaseA.Session;
        MarkOfflineSteamConnected(sessionA.Steam);
        var recorderA = new OutboundRecorder();
        sessionA.Steam.DebugNetworkListener = recorderA;
        return (sessionA, recorderA);
    }

    private async Task<(WorkshopVaultClient.SessionHandle SessionB, OutboundRecorder RecorderB)> SwitchToAccountBAsync(
        WorkshopVaultClient client,
        InMemoryStore store,
        WorkshopVaultClient.SessionHandle sessionA)
    {
        store.Current = new CredentialRecord("accountB", "token-B");
        await client.LoginWithSavedAsync();
        Assert.Equal("accountB", client.SessionStatus.AccountName);
        using var leaseB = client.AcquireSessionOrThrow();
        var sessionB = leaseB.Session;
        Assert.NotSame(sessionA, sessionB);
        Assert.NotSame(sessionA.Steam, sessionB.Steam);
        Assert.True(sessionB.Generation > sessionA.Generation);
        MarkOfflineSteamConnected(sessionB.Steam);
        var recorderB = new OutboundRecorder();
        sessionB.Steam.DebugNetworkListener = recorderB;
        return (sessionB, recorderB);
    }

    [Theory]
    [InlineData("verify-historical")]
    [InlineData("verify-current")]
    [InlineData("compare-historical")]
    [InlineData("compare-current")]
    [InlineData("resolve-historical")]
    [InlineData("download-historical")]
    [InlineData("download-current")]
    [InlineData("download-legacy")]
    [InlineData("download-batch")]
    [InlineData("history-page")]
    [InlineData("history-full")]
    [InlineData("collection-children")]
    public async Task SwitchAccountAfterGetDetails_GenerationBReceivesZeroOutboundPackets(string scenario)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        var verifyDir = Directory.CreateDirectory(Path.Combine(_tempDir.FullName, "verify-" + scenario)).FullName;
        var outputDir = Path.Combine(_tempDir.FullName, "out-" + scenario);
        var syncCtx = new PausingSynchronizationContext();

        int innerStepsToDrain;
        PublishedFileDetails[] detailsToDeliver;
        Task operationTask;

        switch (scenario)
        {
            case "verify-historical":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.VerifyRevisionAsync(PrivateItemId, HistoricalManifestId, verifyDir, ct: cts.Token));
                break;

            case "verify-current":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.VerifyRevisionAsync(PrivateItemId, CurrentManifestId, verifyDir, ct: cts.Token));
                break;

            case "compare-historical":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.CompareManifestsAsync(PrivateItemId, HistoricalManifestId, CurrentManifestId, ct: cts.Token));
                break;

            case "compare-current":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.CompareManifestsAsync(PrivateItemId, CurrentManifestId, CurrentManifestId, ct: cts.Token));
                break;

            case "resolve-historical":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.ResolveManifestAsync(PrivateItemId, HistoricalManifestId, ct: cts.Token));
                break;

            case "download-historical":
                innerStepsToDrain = 1;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.DownloadRevisionAsync(new DownloadRequest(PrivateItemId, outputDir, HistoricalManifestId), ct: cts.Token));
                break;

            case "download-current":
                innerStepsToDrain = 1;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.DownloadRevisionAsync(new DownloadRequest(PrivateItemId, outputDir, null), ct: cts.Token));
                break;

            case "download-legacy":
                innerStepsToDrain = 1;
                detailsToDeliver = [MakePrivateLegacyDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.DownloadRevisionAsync(new DownloadRequest(PrivateItemId, outputDir, null), ct: cts.Token));
                break;

            case "download-batch":
                innerStepsToDrain = 1;
                detailsToDeliver =
                [
                    MakePrivateDepotDetails(PrivateItemId, CurrentManifestId),
                    MakePrivateDepotDetails(PrivateItemId + 1, CurrentManifestId + 10)
                ];
                operationTask = StartOnContext(syncCtx, () =>
                    client.DownloadBatchAsync(
                        [
                            new DownloadRequest(PrivateItemId, outputDir, HistoricalManifestId),
                            new DownloadRequest(PrivateItemId + 1, outputDir, null)
                        ],
                        ct: cts.Token));
                break;

            case "history-page":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.GetChangeHistoryPageAsync(PrivateItemId, offset: 0, count: 30, ct: cts.Token));
                break;

            case "history-full":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateDepotDetails()];
                operationTask = StartOnContext(syncCtx, () =>
                    client.GetFullChangeHistoryAsync(PrivateItemId, forceRefresh: true, ct: cts.Token));
                break;

            case "collection-children":
                innerStepsToDrain = 2;
                detailsToDeliver = [MakePrivateCollectionDetails(PrivateItemId, 9002001UL, 9002002UL)];
                operationTask = StartOnContext(syncCtx, () =>
                    client.GetCollectionDetailsAsync(PrivateItemId, includeItemDetails: true, ct: cts.Token));
                break;

            default:
                throw new InvalidOperationException($"Unknown scenario: {scenario}");
        }

        // 1. Confirm generation A sent exactly the GetDetails request and nothing else.
        var detailsRequest = await recorderA.WaitNextAsync(cts.Token);
        Assert.Equal("PublishedFile.GetDetails#1", detailsRequest.TargetJobName);
        Assert.Equal(1, recorderA.Count);

        // 2. Deliver GetDetails response on generation A and pause continuation right after GetDetails returns.
        DeliverDetailsResponse(sessionA.Steam, detailsRequest, detailsToDeliver);
        await DrainInnerContinuationsAsync(syncCtx, innerStepsToDrain, cts.Token);
        Assert.False(operationTask.IsCompleted);

        // 3. Switch the client to Account B (generation B) while generation A's continuation is suspended.
        var (sessionB, recorderB) = await SwitchToAccountBAsync(client, store, sessionA);

        // 4. Resume generation A's suspended continuation.
        syncCtx.ResumeAndDrainOnThreadPool();

        // 5. Original operation MUST fail closed and generation B MUST observe ZERO outbound packets.
        var ex = await Assert.ThrowsAsync<WorkshopException>(() => operationTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.Equal(0, recorderB.Count);
        Assert.Equal(1, recorderA.Count); // Only the initial GetDetails before retirement.
        Assert.False(Directory.Exists(outputDir)); // Legacy/depot download must not create output after retirement.

        // 6. Positive control: verify our outbound counter really detects packets sent on generation B.
        using (var leaseB = client.AcquireSessionOrThrow())
        {
            Assert.Same(sessionB, leaseB.Session);
            _ = leaseB.Session.CreatePublishedFileService().GetDetails(new CPublishedFile_GetDetails_Request());
        }
        Assert.Equal(1, recorderB.Count);
    }

    [Fact]
    public async Task SwitchAccountBetweenDetailsBatchChunks_GenerationBReceivesZeroOutboundPackets()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        var ids = Enumerable.Range(1, 105).Select(i => 500000UL + (ulong)i).ToArray();
        var syncCtx = new PausingSynchronizationContext();
        var batchTask = StartOnContext(syncCtx, () =>
            client.GetDetailsBatchAsync(ids, includeChildren: false, ct: cts.Token));

        var chunk1Req = await recorderA.WaitNextAsync(cts.Token);
        Assert.Equal("PublishedFile.GetDetails#1", chunk1Req.TargetJobName);

        var chunk1Items = ids.Take(100).Select(id => MakePrivateDepotDetails(id)).ToArray();
        DeliverDetailsResponse(sessionA.Steam, chunk1Req, chunk1Items);
        await syncCtx.WaitForPostedAsync(cts.Token);

        var (_, recorderB) = await SwitchToAccountBAsync(client, store, sessionA);
        syncCtx.ResumeAndDrainOnThreadPool();

        var ex = await Assert.ThrowsAsync<WorkshopException>(() => batchTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.Equal(0, recorderB.Count);
        Assert.Equal(1, recorderA.Count);
    }

    [Theory]
    [InlineData("resolve-page2")]
    [InlineData("full-history-page2")]
    public async Task SwitchAccountBetweenHistoryPages_GenerationBReceivesZeroOutboundPackets(string scenario)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        var syncCtx = new PausingSynchronizationContext();
        var opTask = scenario == "resolve-page2"
            ? (Task)StartOnContext(syncCtx, () => client.ResolveManifestAsync(PrivateItemId, HistoricalManifestId, ct: cts.Token))
            : StartOnContext(syncCtx, () => client.GetFullChangeHistoryAsync(PrivateItemId, forceRefresh: true, ct: cts.Token));

        // Step 1: complete GetDetails in generation A.
        var detailsReq = await recorderA.WaitNextAsync(cts.Token);
        Assert.Equal("PublishedFile.GetDetails#1", detailsReq.TargetJobName);
        DeliverDetailsResponse(sessionA.Steam, detailsReq, MakePrivateDepotDetails());

        // Drain continuations until page 1 of GetChangeHistory is sent.
        while (recorderA.Count < 2)
        {
            await syncCtx.WaitForPostedAsync(cts.Token);
            Assert.True(syncCtx.TryRunOneSynchronously(preserveContext: true));
        }

        var page1Req = await recorderA.WaitNextAsync(cts.Token);
        Assert.Equal("PublishedFile.GetChangeHistory#1", page1Req.TargetJobName);
        DeliverHistoryResponse(
            sessionA.Steam,
            page1Req,
            total: 2,
            (CurrentManifestId, 1700001000u, "latest"));
        await syncCtx.WaitForPostedAsync(cts.Token);

        // Switch to generation B before page 2 is requested.
        var (_, recorderB) = await SwitchToAccountBAsync(client, store, sessionA);
        syncCtx.ResumeAndDrainOnThreadPool();

        var ex = await Assert.ThrowsAsync<WorkshopException>(() => opTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.Equal(0, recorderB.Count);
        Assert.Equal(2, recorderA.Count);
        Assert.Null(client.HistoryCache.Read(PrivateItemId));
    }

    [Fact]
    public async Task AnonymousGetDetailsFollowedByAuthenticatedLogin_UsesOriginalAnonymousSessionAndBlocksGenerationB()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountB", "token-B"));
        await using var client = CreateClient(transport, store);

        // Start in anonymous generation A.
        await client.ConnectAnonymousAsync(cts.Token);
        Assert.True(client.SessionStatus.IsAnonymous);
        WorkshopVaultClient.SessionHandle sessionA;
        var recorderA = new OutboundRecorder();
        using (var leaseA = client.AcquireSessionOrThrow())
        {
            sessionA = leaseA.Session;
            MarkOfflineSteamConnected(sessionA.Steam);
            sessionA.Steam.DebugNetworkListener = recorderA;
        }

        var syncCtx = new PausingSynchronizationContext();
        var resolveTask = StartOnContext(syncCtx, () =>
            client.ResolveManifestAsync(PrivateItemId, HistoricalManifestId, ct: cts.Token));

        var detailsReq = await recorderA.WaitNextAsync(cts.Token);
        Assert.Equal("PublishedFile.GetDetails#1", detailsReq.TargetJobName);
        DeliverDetailsResponse(sessionA.Steam, detailsReq, MakePrivateDepotDetails(visibility: (uint)WorkshopVisibility.Private));
        await DrainInnerContinuationsAsync(syncCtx, innerStepsToDrain: 2, cts.Token);

        // Switch to authenticated Account B (global _isAnonymous becomes false).
        var (_, recorderB) = await SwitchToAccountBAsync(client, store, sessionA);
        Assert.False(client.SessionStatus.IsAnonymous);

        syncCtx.ResumeAndDrainOnThreadPool();

        // Must enforce generation A's anonymous access check (RequiresLogin), NOT pass using Account B!
        var ex = await Assert.ThrowsAsync<WorkshopException>(() => resolveTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.RequiresLogin, ex.Kind);
        Assert.Equal(0, recorderB.Count);
        Assert.Equal(1, recorderA.Count);
    }

    [Fact]
    public async Task SwitchAccountAfterGetDetails_WithWarmDepotCache_StillFailsClosed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        // Pre-populate generation A's depot caches to prove cached hits also check EnsureCurrent().
        sessionA.WorkshopDepotIds[SampleAppId] = new Lazy<Task<uint>>(() => Task.FromResult(SampleAppId));
        var cachedDepot = new WorkshopVaultClient.DepotContext(sessionA, SampleAppId, SampleAppId, new byte[32], new CdnPool([]));
        sessionA.Depots[(SampleAppId, SampleAppId)] = new Lazy<Task<WorkshopVaultClient.DepotContext>>(() => Task.FromResult(cachedDepot));

        var verifyDir = Directory.CreateDirectory(Path.Combine(_tempDir.FullName, "verify-warm-cache")).FullName;
        var syncCtx = new PausingSynchronizationContext();
        var verifyTask = StartOnContext(syncCtx, () =>
            client.VerifyRevisionAsync(PrivateItemId, CurrentManifestId, verifyDir, ct: cts.Token));

        var detailsReq = await recorderA.WaitNextAsync(cts.Token);
        DeliverDetailsResponse(sessionA.Steam, detailsReq, MakePrivateDepotDetails());
        await DrainInnerContinuationsAsync(syncCtx, innerStepsToDrain: 2, cts.Token);

        var (_, recorderB) = await SwitchToAccountBAsync(client, store, sessionA);
        syncCtx.ResumeAndDrainOnThreadPool();

        var ex = await Assert.ThrowsAsync<WorkshopException>(() => verifyTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.Equal(0, recorderB.Count);
        Assert.Equal(1, recorderA.Count);
    }

    [Fact]
    public async Task DisconnectWithoutReconnectAfterGetDetails_FailsClosedWithZeroFurtherPackets()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        var syncCtx = new PausingSynchronizationContext();
        var resolveTask = StartOnContext(syncCtx, () =>
            client.ResolveManifestAsync(PrivateItemId, HistoricalManifestId, ct: cts.Token));

        var detailsReq = await recorderA.WaitNextAsync(cts.Token);
        DeliverDetailsResponse(sessionA.Steam, detailsReq, MakePrivateDepotDetails());
        await DrainInnerContinuationsAsync(syncCtx, innerStepsToDrain: 2, cts.Token);

        transport.Callbacks.Disconnected(false);
        syncCtx.ResumeAndDrainOnThreadPool();

        var ex = await Assert.ThrowsAsync<WorkshopException>(() => resolveTask.WaitAsync(cts.Token));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex.Kind);
        Assert.Equal(1, recorderA.Count);
    }

    [Fact]
    public async Task SameGeneration_MultiStepOperationsSucceed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new OfflineTransport();
        var store = new InMemoryStore(new CredentialRecord("accountA", "token-A"));
        await using var client = CreateClient(transport, store);
        var (sessionA, recorderA) = await LoginAccountAAsync(client);

        static async Task<CapturedOutbound> NextRequestAsync(
            PausingSynchronizationContext syncCtx,
            OutboundRecorder recorder,
            int expectedTotalCount,
            CancellationToken ct)
        {
            while (recorder.Count < expectedTotalCount)
            {
                await syncCtx.WaitForPostedAsync(ct);
                Assert.True(syncCtx.TryRunOneSynchronously(preserveContext: true));
            }
            return await recorder.WaitNextAsync(ct);
        }

        // 1. ResolveManifestAsync across 2 history pages in the same generation.
        var sentCount = 0;
        var ctx1 = new PausingSynchronizationContext();
        var resolveTask = StartOnContext(ctx1, () =>
            client.ResolveManifestAsync(PrivateItemId, HistoricalManifestId, ct: cts.Token));
        var req1 = await NextRequestAsync(ctx1, recorderA, ++sentCount, cts.Token);
        Assert.Equal("PublishedFile.GetDetails#1", req1.TargetJobName);
        DeliverDetailsResponse(sessionA.Steam, req1, MakePrivateDepotDetails());

        var req2 = await NextRequestAsync(ctx1, recorderA, ++sentCount, cts.Token);
        Assert.Equal("PublishedFile.GetChangeHistory#1", req2.TargetJobName);
        DeliverHistoryResponse(sessionA.Steam, req2, total: 2, (CurrentManifestId, 1700001000u, "latest"));

        var req3 = await NextRequestAsync(ctx1, recorderA, ++sentCount, cts.Token);
        Assert.Equal("PublishedFile.GetChangeHistory#1", req3.TargetJobName);
        DeliverHistoryResponse(sessionA.Steam, req3, total: 2, (HistoricalManifestId, 1700000500u, "[b]older[/b]"));

        ctx1.ResumeAndDrainOnThreadPool();
        var resolved = await resolveTask.WaitAsync(cts.Token);
        Assert.Equal(HistoricalManifestId, resolved.ManifestId);
        Assert.Equal(1700000500u, resolved.Timestamp);
        Assert.Equal("older", resolved.PlainNotes);
        Assert.False(resolved.IsCurrent);

        // 2. GetChangeHistoryPageAsync in the same generation.
        var ctx2 = new PausingSynchronizationContext();
        var pageTask = StartOnContext(ctx2, () =>
            client.GetChangeHistoryPageAsync(PrivateItemId, offset: 0, count: 1, ct: cts.Token));
        var pageDetailsReq = await NextRequestAsync(ctx2, recorderA, ++sentCount, cts.Token);
        DeliverDetailsResponse(sessionA.Steam, pageDetailsReq, MakePrivateDepotDetails());
        var pageHistReq = await NextRequestAsync(ctx2, recorderA, ++sentCount, cts.Token);
        DeliverHistoryResponse(sessionA.Steam, pageHistReq, total: 2, (CurrentManifestId, 1700001000u, "latest"));

        ctx2.ResumeAndDrainOnThreadPool();
        var page = await pageTask.WaitAsync(cts.Token);
        Assert.Equal(2u, page.Total);
        Assert.Equal(1u, page.NextOffset);
        var onlyRow = Assert.Single(page.Rows);
        Assert.True(onlyRow.IsCurrent);
        Assert.Equal(CurrentManifestId, onlyRow.ManifestId);

        // 3. GetFullChangeHistoryAsync across 2 pages in the same generation.
        var ctx3 = new PausingSynchronizationContext();
        var fullTask = StartOnContext(ctx3, () =>
            client.GetFullChangeHistoryAsync(PrivateItemId, forceRefresh: true, ct: cts.Token));
        var fullDetailsReq = await NextRequestAsync(ctx3, recorderA, ++sentCount, cts.Token);
        DeliverDetailsResponse(sessionA.Steam, fullDetailsReq, MakePrivateDepotDetails());
        var fullPage1Req = await NextRequestAsync(ctx3, recorderA, ++sentCount, cts.Token);
        DeliverHistoryResponse(sessionA.Steam, fullPage1Req, total: 2, (CurrentManifestId, 1700001000u, "v2"));
        var fullPage2Req = await NextRequestAsync(ctx3, recorderA, ++sentCount, cts.Token);
        DeliverHistoryResponse(sessionA.Steam, fullPage2Req, total: 2, (HistoricalManifestId, 1700000500u, "v1"));

        ctx3.ResumeAndDrainOnThreadPool();
        var full = await fullTask.WaitAsync(cts.Token);
        Assert.Equal(2, full.Rows.Count);
        Assert.Equal([CurrentManifestId, HistoricalManifestId], full.Rows.Select(r => r.ManifestId).ToArray());
        Assert.True(full.Indexed);

        // 4. GetCollectionDetailsAsync with child details in the same generation.
        const ulong collectionId = 9003000UL;
        const ulong childOk = 9003001UL;
        const ulong childMissing = 9003002UL;
        var ctx4 = new PausingSynchronizationContext();
        var collTask = StartOnContext(ctx4, () =>
            client.GetCollectionDetailsAsync(collectionId, includeItemDetails: true, ct: cts.Token));
        var collReq = await NextRequestAsync(ctx4, recorderA, ++sentCount, cts.Token);
        DeliverDetailsResponse(sessionA.Steam, collReq, MakePrivateCollectionDetails(collectionId, childOk, childMissing));
        var childReq = await NextRequestAsync(ctx4, recorderA, ++sentCount, cts.Token);
        var missingDetails = MakePrivateDepotDetails(childMissing);
        missingDetails.result = (uint)EResult.FileNotFound;
        DeliverDetailsResponse(sessionA.Steam, childReq, MakePrivateDepotDetails(childOk), missingDetails);

        ctx4.ResumeAndDrainOnThreadPool();
        var coll = await collTask.WaitAsync(cts.Token);
        Assert.Equal(collectionId, coll.CollectionId);
        Assert.Equal([childOk], coll.ChildItems.Select(c => c.PublishedFileId).ToArray());

        // 5. GetDetailsBatchAsync across 2 chunks (>100 items) in the same generation.
        var batchIds = Enumerable.Range(1, 105).Select(i => 600000UL + (ulong)i).ToArray();
        var ctx5 = new PausingSynchronizationContext();
        var batchTask = StartOnContext(ctx5, () =>
            client.GetDetailsBatchAsync(batchIds, includeChildren: false, ct: cts.Token));
        var chunk1Req = await NextRequestAsync(ctx5, recorderA, ++sentCount, cts.Token);
        DeliverDetailsResponse(sessionA.Steam, chunk1Req, batchIds.Take(100).Select(id => MakePrivateDepotDetails(id)).ToArray());
        var chunk2Req = await NextRequestAsync(ctx5, recorderA, ++sentCount, cts.Token);
        DeliverDetailsResponse(sessionA.Steam, chunk2Req, batchIds.Skip(100).Select(id => MakePrivateDepotDetails(id)).ToArray());

        ctx5.ResumeAndDrainOnThreadPool();
        var batchResult = await batchTask.WaitAsync(cts.Token);
        Assert.Equal(105, batchResult.Count);
        Assert.All(batchIds, id => Assert.True(batchResult.ContainsKey(id)));
    }

    [Fact]
    public async Task VersionResolver_ReadPageAsync_ChecksCancellationBeforeResolvingService()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var serviceFactoryCalls = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            VersionResolver.ReadPageAsync(
                () =>
                {
                    serviceFactoryCalls++;
                    throw new InvalidOperationException("Factory should not run when cancelled.");
                },
                PrivateItemId,
                startIndex: 0,
                count: 10,
                timeout: TimeSpan.FromSeconds(1),
                isAnonymous: true,
                ct: cts.Token));

        Assert.Equal(0, serviceFactoryCalls);
    }
}
