using System.Collections.Concurrent;
using System.Diagnostics;
using SteamKit2;
using SteamKit2.CDN;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using WorkshopVault.Core.Auth;
using WorkshopVault.Core.Engine;

namespace WorkshopVault.Core;

/// <summary>
/// Main high-level facade for WorkshopVault. Supports both anonymous and authenticated Steam
/// sessions for metadata, collections, full change history, manifest diffs, downloads (depot
/// and legacy UGC), and integrity verification across any Steam Workshop game.
/// </summary>
public sealed class WorkshopVaultClient : IAsyncDisposable
{
    private readonly WorkshopOptions _options;
    private readonly SteamAuthService _authService;
    private readonly DirectoryCache _directoryCache;
    private readonly HistoryCache _historyCache;
    private readonly CdnTiming _cdnTiming;
    private readonly HttpClient _legacyHttp;
    private readonly SteamConfiguration _steamConfig;
    private SteamClient _steamClient;
    private ISessionTransport _transport;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _sessionSync = new();

    private enum ConnectionPhase
    {
        Disconnected,
        Connecting,
        ConnectedAwaitingAuth,
        LoggingOn,
        LoggedOn
    }

    private sealed record LogOnAttempt(
        long Generation,
        TaskCompletionSource<uint> Tcs,
        SteamAuthService.PreparedLogOn? SavedAuth);

    private sealed record AcknowledgedLogOn(
        long Generation,
        CredentialRecord? Credentials,
        bool HasDeferredSave,
        TaskCompletionSource? DeferredSaveDone = null);

    private sealed record ActiveSavedCredentials(long Generation, CredentialRecord Credentials);

    private readonly HashSet<Task> _credentialCleanups = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private long _sessionGeneration;
    private long _pendingConnectGen;
    private bool _expectingDisconnect;
    private TaskCompletionSource? _disconnectTcs;
    private ConnectionPhase _phase = ConnectionPhase.Disconnected;
    private TaskCompletionSource? _connectedTcs;
    private LogOnAttempt? _logOnAttempt;
    private AcknowledgedLogOn? _acknowledgedLogOn;
    private ActiveSavedCredentials? _activeSavedCredentials;
    private SessionHandle? _activeSession;
    private bool _isConnected;
    private bool _isLoggedIn;
    private bool _isAnonymous = true;
    private bool _authenticatedSessionLost;
    private string? _accountName;
    private ulong _steamId;
    private uint _cellId;
    private int _disposing;
    private Task? _disposeTask;

    internal sealed class DepotContext(SessionHandle session, uint appId, uint depotId, byte[] depotKey, CdnPool pool)
    {
        public SessionHandle Session { get; } = session;
        public uint AppId { get; } = appId;
        public uint DepotId { get; } = depotId;
        public byte[] DepotKey { get; } = depotKey;
        public CdnPool Pool { get; } = pool;
        public ServerAccess Access { get; } = new(host =>
            session.GetHandler<SteamContent>().GetCDNAuthToken(appId, depotId, host));
    }

    // Depot lookups can outlive their first waiter. Their caches, token factories
    // and CDN client must all belong to the same immutable CM generation.
    internal sealed class SessionHandle
    {
        private readonly WorkshopVaultClient _owner;
        private readonly Client _cdn;
        private int _refCount = 1;
        public long Generation { get; }
        public SteamClient Steam { get; }
        public uint CellId { get; }
        public bool IsAnonymous { get; }
        public PublicCache? Cache { get; }
        public ConcurrentDictionary<(uint AppId, uint DepotId), Lazy<Task<DepotContext>>> Depots { get; } = new();
        public ConcurrentDictionary<uint, Lazy<Task<uint>>> WorkshopDepotIds { get; } = new();

        public SessionHandle(WorkshopVaultClient owner, long generation, bool isAccount)
        {
            _owner = owner;
            Generation = generation;
            Steam = owner._steamClient;
            CellId = owner._cellId;
            IsAnonymous = !isAccount;
            Cache = PublicCache.ForSession(isAccount, owner._options);
            _cdn = new Client(Steam);
        }

        internal void EnsureCurrent()
        {
            lock (_owner._sessionSync)
            {
                if (_owner._activeSession == this && Generation == _owner._sessionGeneration &&
                    _owner._isConnected && _owner._isLoggedIn) return;
            }
            throw new WorkshopException(WorkshopErrorKind.NetworkError, "Steam session ended during the transfer. Please retry.");
        }

        public T GetHandler<T>() where T : ClientMsgHandler
        {
            EnsureCurrent();
            return Steam.GetHandler<T>()!;
        }

        public PublishedFile CreatePublishedFileService() =>
            GetHandler<SteamUnifiedMessages>().CreateService<PublishedFile>();

        public Task<(IReadOnlyList<WorkshopRevision>, uint)> ReadHistoryPageAsync(ulong id, uint offset, CancellationToken ct) =>
            ReadHistoryPageAsync(id, offset, VersionResolver.MaxPageCount, ct);

        public Task<(IReadOnlyList<WorkshopRevision>, uint)> ReadHistoryPageAsync(ulong id, uint offset, uint count, CancellationToken ct) =>
            VersionResolver.ReadPageAsync(
                CreatePublishedFileService,
                id, offset, count, _owner._options.RequestTimeout, IsAnonymous, ct);

        public Client CdnClient
        {
            get { EnsureCurrent(); return _cdn; }
        }

        public bool TryAcquire()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0) return false;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                try { _cdn.Dispose(); } catch { }
            }
        }
    }

    internal readonly struct SessionLease(SessionHandle handle) : IDisposable
    {
        public SessionHandle Session { get; } = handle;
        public void Dispose() => Session.Release();
    }

    // Keep SteamKit I/O separate from callback ordering and session ownership.
    internal interface ISessionTransport
    {
        Task<bool> PrepareDirectoryAsync(SteamConfiguration config, CancellationToken ct);
        void Connect(ServerRecord? server, SessionCallbacks callbacks);
        void Disconnect();
        void LogOn(SteamAuthService.PreparedLogOn? prepared);
        void LogOff();
    }

    // SteamKit callbacks do not carry a connection ID. One queue, pump and immutable
    // callback target belong to exactly one Connect, even after a successful drain.
    internal sealed class SessionCallbacks(WorkshopVaultClient owner, long generation)
    {
        public void Connected() => owner.HandleConnected(generation);
        public void Disconnected(bool local) => owner.HandleDisconnected(generation, local);
        public void LoggedOn(EResult result, uint cellId) => owner.HandleLoggedOn(generation, result, cellId);
        public void LoggedOff(EResult result) => owner.HandleLoggedOff(generation, result);
    }

    internal sealed class SteamTransport(SteamClient client, DirectoryCache directory) : ISessionTransport, IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly object _disposeSync = new();
        private Task? _pump;
        private Task? _disposeTask;

        public Task<bool> PrepareDirectoryAsync(SteamConfiguration config, CancellationToken ct) =>
            directory.PrepareAsync(config, ct);
        public void Connect(ServerRecord? server, SessionCallbacks callbacks)
        {
            CancellationToken token;
            lock (_disposeSync)
            {
                if (_disposeTask != null)
                    throw new ObjectDisposedException(nameof(SteamTransport));
                token = _stop.Token;
            }
            var pump = Task.Run(async () =>
            {
                var manager = new CallbackManager(client);
                using var connected = manager.Subscribe<SteamClient.ConnectedCallback>(_ => callbacks.Connected());
                using var disconnected = manager.Subscribe<SteamClient.DisconnectedCallback>(c => callbacks.Disconnected(c.UserInitiated));
                using var loggedOn = manager.Subscribe<SteamUser.LoggedOnCallback>(c => callbacks.LoggedOn(c.Result, c.CellID));
                using var loggedOff = manager.Subscribe<SteamUser.LoggedOffCallback>(c => callbacks.LoggedOff(c.Result));
                while (!token.IsCancellationRequested)
                {
                    try { await manager.RunWaitCallbackAsync(token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                }
            });
            Volatile.Write(ref _pump, pump);
            client.Connect(server);
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource? started = null;
            Task task;
            lock (_disposeSync)
            {
                if (_disposeTask != null)
                {
                    task = _disposeTask;
                }
                else
                {
                    started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _disposeTask = task = started.Task;
                }
            }
            if (started != null)
                _ = RunDisposeCoreAsync(started);
            return new ValueTask(task);
        }

        private async Task RunDisposeCoreAsync(TaskCompletionSource completion)
        {
            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        private async Task DisposeCoreAsync()
        {
            try { _stop.Cancel(); }
            catch { /* Swallow callback exceptions so transport shutdown always completes. */ }
            var pump = Volatile.Read(ref _pump);
            if (pump != null)
            {
                try { await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { /* The retired queue can no longer affect another generation. */ }
            }
            _stop.Dispose();
        }

        public void Disconnect() => client.Disconnect();
        public void LogOn(SteamAuthService.PreparedLogOn? prepared)
        {
            if (prepared == null) client.GetHandler<SteamUser>()!.LogOnAnonymous();
            else SteamAuthService.LogOnWithToken(client, prepared);
        }
        public void LogOff() => client.GetHandler<SteamUser>()?.LogOff();
    }

    public WorkshopVaultClient(WorkshopOptions? options = null, ICredentialStore? credentialStore = null)
        : this(options, credentialStore, null) { }

    internal WorkshopVaultClient(WorkshopOptions? options, ICredentialStore? credentialStore, ISessionTransport? transport)
    {
        _options = options ?? new WorkshopOptions();
        _authService = new SteamAuthService(_options, credentialStore);
        _directoryCache = new DirectoryCache(_options.DirectoryCachePath, _options.DirectoryCacheTtl);
        _historyCache = new HistoryCache(
            _options.HistoryCacheDirectory,
            _options.HistoryCacheTtl,
            _options.MaxHistoryEntries,
            _options.MaxHistoryIndexBytes);
        _cdnTiming = new CdnTiming(_options.ProxyUrl);
        var legacyHandler = ProxyHelper.CreateSocketsHandler(_options.ProxyUrl);
        legacyHandler.AllowAutoRedirect = false;
        _legacyHttp = new HttpClient(legacyHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var defaults = SteamConfiguration.Create(_ => { });
        _steamConfig = SteamConfiguration.Create(builder =>
            builder.WithHttpClientFactory(purpose => purpose switch
            {
                HttpClientPurpose.CDN => _cdnTiming.CreateClient(),
                HttpClientPurpose.WebAPI => DirectoryCache.CreateWebApiClient(_options.DirectoryRequestTimeout, _options.ProxyUrl),
                _ => defaults.HttpClientFactory(purpose)
            }));

        _steamClient = new SteamClient(_steamConfig);
        _transport = transport ?? new SteamTransport(_steamClient, _directoryCache);
    }

    public static WorkshopVaultClient CreateDefault(WorkshopOptions? options = null) => new(options);

    public WorkshopOptions Options => _options;
    public HistoryCache HistoryCache => _historyCache;
    public SteamAuthService AuthService => _authService;

    /// <summary>
    /// In-memory status of the committed session. Saved login fields describe the credentials
    /// used or successfully saved by this session, without querying the credential store.
    /// </summary>
    public SteamAuthStatus SessionStatus
    {
        get
        {
            lock (_sessionSync)
            {
                var saved = _activeSavedCredentials is { } active && active.Generation == _sessionGeneration
                    ? active.Credentials : null;
                return new SteamAuthStatus(_isLoggedIn, _isAnonymous, _accountName, _steamId, _cellId,
                    HasSavedLogin: saved != null, SavedAccountName: saved?.AccountName);
            }
        }
    }

    public SteamAuthStatus AuthStatus
    {
        get
        {
            var session = SessionStatus;
            var saved = _authService.CredentialStore.Load();
            return session with { HasSavedLogin = saved != null, SavedAccountName = saved?.AccountName };
        }
    }

    public bool HasSavedLogin() => _authService.HasSavedLogin();
    public string? GetSavedAccountName() => _authService.GetSavedAccountName();
    public bool ForgetSavedLogin() => _authService.ForgetLogin();

    private static Task<SteamAuthService.PreparedLogOn?> PrepareAnonymous(CancellationToken _) =>
        Task.FromResult<SteamAuthService.PreparedLogOn?>(null);

    public Task ConnectAnonymousAsync(CancellationToken ct = default) =>
        ConnectAndLoginAsync(PrepareAnonymous, ct);

    public Task LoginWithSavedAsync(CancellationToken ct = default) =>
        LoginWithSavedAsync(expectedAccount: null, ct);

    public Task LoginWithSavedAsync(string? expectedAccount, CancellationToken ct = default) =>
        ConnectAndLoginAsync(_ => Task.FromResult<SteamAuthService.PreparedLogOn?>(
            _authService.PrepareSavedLogin(expectedAccount)), ct, expectedAccount);

    public async Task LoginWithQrAsync(ILoginPrompt prompt, bool remember = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var login = _authService.BeginInteractiveLogin(remember);
        await ConnectAndLoginAsync(async token =>
            await _authService.PrepareQrLoginAsync(_steamClient, prompt, login, token).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember = false, CancellationToken ct = default) =>
        LoginWithPasswordPromptAsync(username, () => password, prompt, remember, ct);

    /// <summary>Validate storage before requesting the password, outside the connection lock.</summary>
    public async Task LoginWithPasswordPromptAsync(string username, Func<string> readPassword, ILoginPrompt prompt,
        bool remember = false, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        var login = _authService.BeginInteractiveLogin(remember);
        ct.ThrowIfCancellationRequested();
        var password = readPassword();
        await ConnectAndLoginAsync(async token =>
            await _authService.PrepareCredentialLoginAsync(_steamClient, username, password, prompt, login, token)
                .ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        using var linked = CreateLinkedDisposeToken(ct);
        try
        {
            await _connectLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposing) != 0)
        {
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }
        try
        {
            ThrowIfDisposed();
            LogOffAndDisconnectLocked();
            lock (_sessionSync)
            {
                _isConnected = false;
                _isLoggedIn = false;
                _isAnonymous = true;
                _authenticatedSessionLost = false;
                _accountName = null;
                _activeSavedCredentials = null;
                _steamId = 0;
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<WorkshopItemDetails> GetDetailsAsync(ulong publishedFileId, CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        return await GetDetailsAsync(lease.Session, publishedFileId, ct);
    }

    private async Task<WorkshopItemDetails> GetDetailsAsync(SessionHandle session, ulong publishedFileId, CancellationToken ct)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        var list = await GetDetailsBatchAsync(session, [publishedFileId], includeChildren: true, ct);
        if (!list.TryGetValue(publishedFileId, out var details))
            throw new WorkshopException(
                WorkshopErrorKind.NotFound,
                $"Workshop item {publishedFileId} was not returned by Steam.",
                publishedFileId: publishedFileId);
        return details;
    }

    public async Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(
        IReadOnlyCollection<ulong> publishedFileIds,
        bool includeChildren = false,
        CancellationToken ct = default)
    {
        var uniqueIds = ValidateUniqueIds(publishedFileIds);
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        return await GetDetailsBatchAsync(lease.Session, uniqueIds, includeChildren, ct);
    }

    private static ulong[] ValidateUniqueIds(IReadOnlyCollection<ulong> publishedFileIds)
    {
        var uniqueIds = publishedFileIds.Where(WorkshopUrlParser.IsValidId).Distinct().ToArray();
        if (uniqueIds.Length == 0)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "At least one valid Workshop ID is required.");
        return uniqueIds;
    }

    private async Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(
        SessionHandle session,
        ulong[] uniqueIds,
        bool includeChildren,
        CancellationToken ct)
    {
        var results = new Dictionary<ulong, WorkshopItemDetails>(uniqueIds.Length);

        foreach (var batch in uniqueIds.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            var service = session.CreatePublishedFileService();
            var request = new CPublishedFile_GetDetails_Request { includechildren = includeChildren, includetags = true };
            request.publishedfileids.AddRange(batch);

            var response = await service.GetDetails(request).ToTask().WaitAsync(_options.RequestTimeout, ct);
            if (response.Result != EResult.OK)
                throw WorkshopException.FromSteamResult(response.Result, "PublishedFile.GetDetails", isAnonymous: session.IsAnonymous);

            foreach (var d in response.Body.publishedfiledetails)
                results[d.publishedfileid] = MapDetails(d);
        }

        return results;
    }

    public async Task<CollectionDetails> GetCollectionDetailsAsync(
        ulong collectionId,
        bool includeItemDetails = true,
        CancellationToken ct = default)
    {
        EnsureValidId(collectionId, nameof(collectionId));
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, collectionId, ct);
        ValidateCollectionDetails(details, session.IsAnonymous);

        IReadOnlyDictionary<ulong, WorkshopItemDetails> map = new Dictionary<ulong, WorkshopItemDetails>();
        if (includeItemDetails && details.Children.Count > 0)
            map = await GetDetailsBatchAsync(session, ValidateUniqueIds(details.Children), includeChildren: false, ct);

        return BuildCollectionDetails(details, map, session.IsAnonymous);
    }

    internal void ValidateCollectionDetails(WorkshopItemDetails details) =>
        ValidateCollectionDetails(details, IsCurrentlyAnonymous());

    private static void ValidateCollectionDetails(WorkshopItemDetails details, bool isAnonymous)
    {
        EnsureItemAccessible(details, isAnonymous);
        if (!details.IsCollection && details.Children.Count == 0)
        {
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                $"Workshop ID {details.PublishedFileId} is not a collection (file_type={details.FileType}).",
                publishedFileId: details.PublishedFileId);
        }
    }

    internal CollectionDetails BuildCollectionDetails(
        WorkshopItemDetails details,
        IReadOnlyDictionary<ulong, WorkshopItemDetails> childMap) =>
        BuildCollectionDetails(details, childMap, IsCurrentlyAnonymous());

    private static CollectionDetails BuildCollectionDetails(
        WorkshopItemDetails details,
        IReadOnlyDictionary<ulong, WorkshopItemDetails> childMap,
        bool isAnonymous)
    {
        ValidateCollectionDetails(details, isAnonymous);
        var childItems = details.Children
            .Where(id => childMap.TryGetValue(id, out var child) && child.ResultCode == (int)EResult.OK)
            .Select(id => childMap[id])
            .ToArray();

        return new CollectionDetails(
            details.PublishedFileId,
            details.ConsumerAppId,
            details.Title,
            details.Description,
            details.CreatorSteamId,
            details.TimeCreated,
            details.TimeUpdated,
            details.Visibility,
            details.PreviewUrl,
            details.Children,
            childItems);
    }

    public async Task<WorkshopHistoryPage> GetChangeHistoryPageAsync(
        ulong publishedFileId,
        uint offset = 0,
        uint count = HistoryCache.DefaultPageSize,
        CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, publishedFileId, ct);
        EnsureItemAccessible(details, session.IsAnonymous);
        var (rows, total) = await session.ReadHistoryPageAsync(publishedFileId, offset, count, ct);

        var marked = MarkCurrent(rows, details.HContentFile);
        uint? next = offset + (uint)marked.Count < total ? offset + (uint)marked.Count : null;
        return new WorkshopHistoryPage(
            publishedFileId,
            details.HContentFile,
            details.TimeUpdated,
            offset,
            next,
            total,
            marked,
            DateTimeOffset.UtcNow,
            FromCache: false,
            Indexed: false,
            Stale: false);
    }

    public async Task<WorkshopHistoryPage> GetFullChangeHistoryAsync(
        ulong publishedFileId,
        bool forceRefresh = false,
        IProgress<(uint Fetched, uint Total)>? progress = null,
        CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        if (!forceRefresh)
        {
            var cached = _historyCache.Read(publishedFileId);
            if (cached != null && !cached.Stale)
                return cached;
        }

        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, publishedFileId, ct);
        EnsureItemAccessible(details, session.IsAnonymous);

        return await _historyCache.UpdateIncrementalAsync(
            publishedFileId,
            details.HContentFile,
            details.TimeUpdated,
            (offset, count, token) => session.ReadHistoryPageAsync(publishedFileId, offset, count, token),
            token => VersionResolver.FetchAllAsync(
                publishedFileId,
                (off, cnt, t) => session.ReadHistoryPageAsync(publishedFileId, off, cnt, t),
                VersionResolver.MaxPageCount,
                _options.MaxHistoryEntries,
                progress,
                token),
            pageSize: HistoryCache.DefaultPageSize,
            ct: ct);
    }

    public HistorySearchResult SearchCachedHistory(ulong publishedFileId, HistorySearchQuery query) =>
        _historyCache.Search(publishedFileId, query);

    public async Task<WorkshopRevision> ResolveManifestAsync(
        ulong publishedFileId,
        ulong manifestId,
        IProgress<uint>? progress = null,
        CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        if (!WorkshopUrlParser.IsValidId(manifestId))
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                "A valid non-zero manifest ID is required for pinned resolution.",
                publishedFileId: publishedFileId,
                manifestId: manifestId);

        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, publishedFileId, ct);
        EnsureItemAccessible(details, session.IsAnonymous);
        var current = new WorkshopRevision(
            details.HContentFile,
            details.TimeUpdated,
            ToUnixSeconds(details.TimeUpdated),
            "",
            "",
            IsCurrent: true);

        return await VersionResolver.ResolvePinnedAsync(
            publishedFileId,
            manifestId,
            current,
            (offset, token) => session.ReadHistoryPageAsync(publishedFileId, offset, VersionResolver.MaxPageCount, token),
            _options.MaxHistoryEntries,
            progress,
            ct);
    }

    public async Task<ManifestDelta> CompareManifestsAsync(
        ulong publishedFileId,
        ulong baseManifestId,
        ulong targetManifestId,
        uint? appIdOverride = null,
        int? maxPaths = null,
        CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        EnsureValidId(baseManifestId, nameof(baseManifestId));
        EnsureValidId(targetManifestId, nameof(targetManifestId));

        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, publishedFileId, ct);
        EnsureItemAccessible(details, session.IsAnonymous);
        if (!details.HasDepotManifest || details.IsLegacyUgc)
            throw new WorkshopException(
                WorkshopErrorKind.LegacyNoUrl,
                "Manifest comparison is not supported for legacy non-depot UGC items.",
                publishedFileId: publishedFileId);

        var current = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "");
        Task<(IReadOnlyList<WorkshopRevision>, uint)> Read(uint off, CancellationToken t) =>
            session.ReadHistoryPageAsync(publishedFileId, off, t);

        await VersionResolver.ResolvePinnedAsync(publishedFileId, baseManifestId, current, Read, _options.MaxHistoryEntries, ct: ct);
        if (targetManifestId != baseManifestId)
            await VersionResolver.ResolvePinnedAsync(publishedFileId, targetManifestId, current, Read, _options.MaxHistoryEntries, ct: ct);

        var appId = ResolveAppId(details, appIdOverride);
        var depot = await GetDepotContextAsync(session, appId, ct);
        var pool = depot.Pool.Fork();
        var baseManifest = await LoadManifestAsync(depot, baseManifestId, pool, publishedFileId, ct);
        var targetManifest = targetManifestId == baseManifestId
            ? baseManifest
            : await LoadManifestAsync(depot, targetManifestId, pool, publishedFileId, ct);

        var comparison = FileMaterializer.CompareManifests(baseManifest.Files!, targetManifest.Files!, _options);
        var pathLimit = maxPaths ?? _options.DefaultCompareMaxPaths;
        var truncated = pathLimit > 0 && comparison.Paths.Count > pathLimit;
        var paths = truncated ? comparison.Paths.Take(pathLimit).ToArray() : comparison.Paths.ToArray();

        return new ManifestDelta(
            publishedFileId,
            baseManifestId,
            targetManifestId,
            comparison.Added,
            comparison.Modified,
            comparison.Removed,
            comparison.EstimatedDownloadBytes,
            paths,
            truncated);
    }

    public async Task<DownloadResult> DownloadRevisionAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var results = await DownloadBatchAsync([request], progress, ct);
        return results[0];
    }

    public async Task<IReadOnlyList<DownloadResult>> DownloadBatchAsync(
        IReadOnlyCollection<DownloadRequest> requests,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (requests.Count == 0)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "At least one download request is required.");

        var reqList = requests.ToArray();
        var uniqueIds = ValidateUniqueIds(reqList.Select(r => r.PublishedFileId).ToArray());
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var detailsMap = await GetDetailsBatchAsync(session, uniqueIds, includeChildren: false, ct);

        // Separate legacy items from depot items while preserving order via dictionary.
        var results = new Dictionary<int, DownloadResult>(reqList.Length);
        var depotJobs = new List<(int Index, DownloadRequest Request, WorkshopItemDetails Details, WorkshopRevision Selected, uint AppId)>();

        for (var i = 0; i < reqList.Length; i++)
        {
            var req = reqList[i];
            if (!detailsMap.TryGetValue(req.PublishedFileId, out var details))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"Workshop item {req.PublishedFileId} was not found.", publishedFileId: req.PublishedFileId);

            EnsureItemAccessible(details, session.IsAnonymous);
            var appId = ResolveAppId(details, req.AppIdOverride);

            if (TryValidateLegacyDownload(details, req.ManifestId))
            {
                session.EnsureCurrent();
                var legacyResult = await DownloadLegacyItemAsync(req, details, appId, progress, ct);
                results[i] = legacyResult;
                continue;
            }

            if (!details.HasDepotManifest)
                throw new WorkshopException(
                    WorkshopErrorKind.LegacyNoUrl,
                    $"Workshop item {req.PublishedFileId} has neither a depot manifest nor a legacy file_url.",
                    publishedFileId: req.PublishedFileId);

            WorkshopRevision selected;
            if (req.ManifestId.HasValue && req.ManifestId.Value != 0 && req.ManifestId.Value != details.HContentFile)
            {
                var current = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "");
                selected = await VersionResolver.ResolvePinnedAsync(
                    req.PublishedFileId,
                    req.ManifestId.Value,
                    current,
                    (off, t) => session.ReadHistoryPageAsync(req.PublishedFileId, off, t),
                    _options.MaxHistoryEntries,
                    ct: ct);
            }
            else
            {
                selected = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "", IsCurrent: true);
            }

            depotJobs.Add((i, req, details, selected, appId));
        }

        if (depotJobs.Count > 0)
        {
            await ExecuteDepotJobsAsync(session, depotJobs, results, progress, ct);
        }

        return Enumerable.Range(0, reqList.Length).Select(i => results[i]).ToArray();
    }

    public async Task<VerifyResult> VerifyRevisionAsync(
        ulong publishedFileId,
        ulong manifestId,
        string folderPath,
        uint? appIdOverride = null,
        bool checkExtraFiles = true,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        EnsureValidId(manifestId, nameof(manifestId));
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, $"Verification folder does not exist: '{folderPath}'.", publishedFileId: publishedFileId);

        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct);
        var session = lease.Session;
        var details = await GetDetailsAsync(session, publishedFileId, ct);
        return await VerifyRevisionWithSessionAsync(session, details, manifestId, folderPath, appIdOverride, checkExtraFiles, progress, ct);
    }

    internal async Task<VerifyResult> VerifyRevisionAsync(
        WorkshopItemDetails details, ulong manifestId, string folderPath,
        uint? appIdOverride = null, bool checkExtraFiles = true,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        ValidateVerifyDetails(details, IsCurrentlyAnonymous());
        using var lease = AcquireSessionOrThrow();
        return await VerifyRevisionWithSessionAsync(lease.Session, details, manifestId, folderPath, appIdOverride, checkExtraFiles, progress, ct);
    }

    private static void ValidateVerifyDetails(WorkshopItemDetails details, bool isAnonymous)
    {
        EnsureItemAccessible(details, isAnonymous);
        if (!details.HasDepotManifest || details.IsLegacyUgc)
            throw new WorkshopException(
                WorkshopErrorKind.LegacyNoUrl,
                "Manifest verification is not supported for legacy non-depot UGC items.",
                publishedFileId: details.PublishedFileId);
    }

    private async Task<VerifyResult> VerifyRevisionWithSessionAsync(
        SessionHandle session,
        WorkshopItemDetails details, ulong manifestId, string folderPath,
        uint? appIdOverride = null, bool checkExtraFiles = true,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var publishedFileId = details.PublishedFileId;
        ValidateVerifyDetails(details, session.IsAnonymous);

        var current = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "");

        await VersionResolver.ResolvePinnedAsync(
            publishedFileId,
            manifestId,
            current,
            (off, t) => session.ReadHistoryPageAsync(publishedFileId, off, t),
            _options.MaxHistoryEntries,
            ct: ct);

        var appId = ResolveAppId(details, appIdOverride);
        var depot = await GetDepotContextAsync(session, appId, ct);
        var manifest = await LoadManifestAsync(depot, manifestId, depot.Pool.Fork(), publishedFileId, ct);
        var wanted = manifest.Files!;
        var fileCount = wanted.Count(f => !f.Flags.HasFlag(EDepotFileFlag.Directory));

        progress?.Report(new DownloadProgress(publishedFileId, "verify", 0, 0, 0, 0, 0, fileCount, 0, 0, 0, null));
        var stopwatch = Stopwatch.StartNew();
        var inspection = await FileMaterializer.InspectAsync(
            Path.Combine(Path.GetTempPath(), "wv-verify-" + Guid.NewGuid().ToString("N")),
            wanted,
            Path.GetFullPath(folderPath),
            _options,
            checkExtraFiles,
            ct);

        progress?.Report(new DownloadProgress(
            publishedFileId, "verified", inspection.TotalBytes, inspection.TotalBytes,
            inspection.ReusedBytes, 0, fileCount, fileCount, stopwatch.ElapsedMilliseconds, 0, 0, null));

        return new VerifyResult(
            publishedFileId,
            manifestId,
            Path.GetFullPath(folderPath),
            fileCount,
            inspection.TotalBytes,
            inspection.ReusedBytes,
            inspection.DamagedOrMissing,
            inspection.ExtraFiles,
            inspection.Differences);
    }

    public string ResolveOutputDirectory(
        WorkshopItemDetails details,
        ulong manifestId,
        DateTimeOffset updatedAt,
        string baseDirectory,
        string? folderTemplate = null)
    {
        var folderName = OutputNaming.FormatFolderName(
            folderTemplate ?? _options.DefaultFolderTemplate,
            details.PublishedFileId,
            details.ConsumerAppId,
            manifestId,
            details.Title,
            updatedAt);
        return Path.Combine(Path.GetFullPath(baseDirectory), folderName);
    }

    private async Task ExecuteDepotJobsAsync(
        SessionHandle session,
        List<(int Index, DownloadRequest Request, WorkshopItemDetails Details, WorkshopRevision Selected, uint AppId)> jobs,
        Dictionary<int, DownloadResult> results,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        session.EnsureCurrent();
        // Group by AppId so each game resolves its own workshop depot & key cleanly.
        foreach (var group in jobs.GroupBy(j => j.AppId))
        {
            var appId = group.Key;
            var groupJobs = group.ToArray();
            var depot = await GetDepotContextAsync(session, appId, ct);
            var templatePool = depot.Pool.Fork();
            var prefetchPool = templatePool.Fork();

            var lookahead = CreateIndexedLookahead(
                groupJobs.Length,
                async nextIndex =>
                {
                    _cdnTiming.Speculative.Value = true;
                    var nextJob = groupJobs[nextIndex];
                    return await LoadManifestAsync(depot, nextJob.Selected.ManifestId, prefetchPool, nextJob.Request.PublishedFileId, ct);
                });

            using var budget = new TransferWindow(_options.EffectiveParallelism);
            using var manifestTurn = new SemaphoreSlim(1, 1);
            var cursor = 0;

            async Task RunLaneAsync(CdnPool lane)
            {
                while (true)
                {
                    await manifestTurn.WaitAsync(ct);
                    int pos;
                    if (cursor == groupJobs.Length)
                    {
                        manifestTurn.Release();
                        return;
                    }
                    pos = cursor++;
                    var job = groupJobs[pos];
                    var elapsed = Stopwatch.StartNew();
                    lane.ResetCounters();
                    _cdnTiming.BeginItem();
                    DepotManifest manifest;
                    bool prefetched = false;

                    try
                    {
                        var prepared = pos > 0 ? await lookahead.TakeAsync((ulong)pos) : null;
                        prefetched = prepared != null;
                        ct.ThrowIfCancellationRequested();
                        manifest = prepared ?? await LoadManifestAsync(depot, job.Selected.ManifestId, lane, job.Request.PublishedFileId, ct);

                        if (pos + 1 < groupJobs.Length)
                            lookahead.Start((ulong)(pos + 1));

                        progress?.Report(new DownloadProgress(
                            job.Request.PublishedFileId, "manifest", 0, 0, 0, 0, 0, 0,
                            elapsed.ElapsedMilliseconds, lane.Retries, lane.Switches, _cdnTiming.ReadyMs, prefetched));
                    }
                    finally
                    {
                        manifestTurn.Release();
                    }

                    var wanted = manifest.Files!;
                    var fileEntries = wanted.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory)).ToArray();
                    var totalBytes = fileEntries.Sum(f => (long)f.TotalSize);
                    var totalChunks = fileEntries.Sum(f => f.Chunks.Count);

                    var destination = job.Request.UseExactOutputPath
                        ? Path.GetFullPath(job.Request.OutputDirectory)
                        : ResolveOutputDirectory(
                            job.Details,
                            manifest.ManifestGID,
                            job.Selected.UpdatedAt,
                            job.Request.OutputDirectory,
                            job.Request.FolderTemplate);

                    var reuseFolders = new List<string>();
                    if (!string.IsNullOrWhiteSpace(job.Request.BasisFolder) && Directory.Exists(job.Request.BasisFolder))
                        reuseFolders.Add(Path.GetFullPath(job.Request.BasisFolder));
                    if (job.Request.ReuseSiblingVersions && !job.Request.UseExactOutputPath)
                        reuseFolders.AddRange(FileMaterializer.FindSiblingVersionFolders(job.Request.OutputDirectory, job.Request.PublishedFileId, destination));

                    using var partial = new PartialStore(destination, job.Request.PublishedFileId, job.Request.Resume);
                    if (partial.ResumeSources.Length > 0)
                        reuseFolders.AddRange(partial.ResumeSources);

                    var tracker = new ChunkProgressTracker();
                    long lastEmitMs = -1;
                    var sync = new object();

                    void ReportChunk(int len)
                    {
                        lock (sync)
                        {
                            tracker.RecordWritten(len);
                            var snap = tracker.GetProgressSnapshot();
                            var ms = elapsed.ElapsedMilliseconds;
                            if (progress == null || (lastEmitMs >= 0 && ms - lastEmitMs < 250 && snap.ChunksCompleted < totalChunks))
                                return;
                            lastEmitMs = ms;
                            progress.Report(new DownloadProgress(
                                job.Request.PublishedFileId, "chunks",
                                snap.BytesDownloaded, totalBytes, snap.BytesReused, snap.BytesRepeated,
                                snap.ChunksCompleted, totalChunks, ms, lane.Retries, lane.Switches, _cdnTiming.ReadyMs, prefetched));
                        }
                    }

                    var targetTimestamp = ResolveDepotTimestamp(
                        job.Request.PreserveTimestamps,
                        job.Selected.UpdatedAt,
                        manifest.CreationTime);

                    try
                    {
                        await FileMaterializer.MaterializeAsync(
                            partial.OutputPath,
                            wanted,
                            (chunk, data) =>
                            {
                                var tries = 0;
                                return lane.FetchAsync(server =>
                                {
                                    if (++tries > 1)
                                    {
                                        budget.Retry();
                                        lock (sync) tracker.RecordRepeated(data.Length);
                                    }
                                    return depot.Access.RequestAsync(
                                        server.Host!,
                                        token => session.CdnClient.DownloadDepotChunkAsync(depot.DepotId, chunk, server, data, depot.DepotKey, cdnAuthToken: token),
                                        ct);
                                }, ct);
                            },
                            ReportChunk,
                            ct,
                            _options,
                            reuseFolders,
                            n => { lock (sync) tracker.RecordReused(n); },
                            budget,
                            repairNames: null,
                            cache: session.Cache,
                            lastWriteTimeUtc: targetTimestamp);

                        ct.ThrowIfCancellationRequested();
                        partial.Publish(overwriteExisting: job.Request.UseExactOutputPath || Directory.Exists(destination));
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new WorkshopException(
                            WorkshopErrorKind.IntegrityFailed,
                            $"Integrity check failed while downloading item {job.Request.PublishedFileId}: {ex.Message}",
                            ex, publishedFileId: job.Request.PublishedFileId, manifestId: manifest.ManifestGID, appId: appId);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw new WorkshopException(
                            WorkshopErrorKind.Cancelled,
                            $"Download cancelled for item {job.Request.PublishedFileId}. Partial progress was preserved for resume.",
                            publishedFileId: job.Request.PublishedFileId, manifestId: manifest.ManifestGID, appId: appId);
                    }

                    string? metadataPath = null;
                    if (job.Request.WriteMetadataSidecar)
                    {
                        var sidecar = new WorkshopMetadataSidecar(
                            WorkshopMetadataSidecarStore.CurrentSchemaVersion,
                            job.Request.PublishedFileId,
                            appId,
                            depot.DepotId,
                            manifest.ManifestGID,
                            job.Details.Title,
                            job.Details.CreatorSteamId,
                            job.Selected.UpdatedAt,
                            DateTimeOffset.UtcNow,
                            totalBytes,
                            fileEntries.Length,
                            IsLegacyUgc: false);
                        metadataPath = await WorkshopMetadataSidecarStore.WriteAsync(destination, sidecar, ct, targetTimestamp);
                    }

                    if (targetTimestamp.HasValue)
                        FileMaterializer.TrySetDirectoryLastWriteTimeUtc(destination, targetTimestamp.Value);

                    if (job.Request.VerifyAfterDownload)
                    {
                        var verify = await FileMaterializer.InspectAsync(
                            Path.Combine(Path.GetTempPath(), "wv-postverify-" + Guid.NewGuid().ToString("N")),
                            wanted, destination, _options, checkExtraFiles: false, ct);
                        if (verify.DamagedOrMissing > 0)
                            throw new WorkshopException(
                                WorkshopErrorKind.IntegrityFailed,
                                $"Post-download verification failed for item {job.Request.PublishedFileId} ({verify.DamagedOrMissing} file(s) mismatch).",
                                publishedFileId: job.Request.PublishedFileId, manifestId: manifest.ManifestGID, appId: appId);
                    }

                    var finalStats = tracker.GetFinalSnapshot();
                    var finalResult = new DownloadResult(
                        job.Request.PublishedFileId,
                        appId,
                        depot.DepotId,
                        manifest.ManifestGID,
                        job.Details.Title,
                        job.Selected.UpdatedAt,
                        destination,
                        metadataPath,
                        totalBytes,
                        finalStats.BytesDownloaded,
                        finalStats.BytesReused,
                        finalStats.BytesRepeated,
                        fileEntries.Length,
                        finalStats.ChunksCompleted,
                        elapsed.ElapsedMilliseconds,
                        lane.Retries,
                        lane.Switches,
                        _cdnTiming.ReadyMs,
                        IsLegacyUgc: false);

                    lock (results) results[job.Index] = finalResult;

                    progress?.Report(new DownloadProgress(
                        job.Request.PublishedFileId, "complete",
                        finalResult.DownloadedBytes, finalResult.TotalBytes, finalResult.ReusedBytes,
                        finalResult.RepeatedBytes, finalResult.ChunkCount, totalChunks,
                        finalResult.ElapsedMs, finalResult.Retries, finalResult.Switches, finalResult.ConnectMs, prefetched));
                }
            }

            if (groupJobs.Length > 1)
                await Task.WhenAll(RunLaneAsync(templatePool), RunLaneAsync(templatePool.Fork()));
            else
                await RunLaneAsync(templatePool);
        }
    }

    private async Task<DownloadResult> DownloadLegacyItemAsync(
        DownloadRequest request,
        WorkshopItemDetails details,
        uint appId,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        var manifestId = details.HasDepotManifest ? details.HContentFile : 0UL;
        var destination = request.UseExactOutputPath
            ? Path.GetFullPath(request.OutputDirectory)
            : ResolveOutputDirectory(details, manifestId, details.TimeUpdated, request.OutputDirectory, request.FolderTemplate);

        var maxBytes = _options.MaxLegacyFileBytes ?? _options.MaxTotalBytes;
        var (filePath, downloaded, reused, elapsedMs, appliedLastModified) = await LegacyDownloader.DownloadInternalAsync(
            _legacyHttp,
            details.PublishedFileId,
            details.FileUrl,
            destination,
            details.FileName,
            maxBytes,
            request.Resume,
            openLock: null,
            allowHttpForTesting: false,
            progress,
            ct,
            fallbackLastModifiedUtc: details.TimeUpdated,
            preserveTimestamps: request.PreserveTimestamps);

        string? metaPath = null;
        if (request.WriteMetadataSidecar)
        {
            var sidecar = new WorkshopMetadataSidecar(
                WorkshopMetadataSidecarStore.CurrentSchemaVersion,
                details.PublishedFileId,
                appId,
                DepotId: 0,
                ManifestId: manifestId,
                details.Title,
                details.CreatorSteamId,
                details.TimeUpdated,
                DateTimeOffset.UtcNow,
                downloaded + reused,
                FileCount: 1,
                IsLegacyUgc: true,
                SourceUrl: null);
            metaPath = await WorkshopMetadataSidecarStore.WriteAsync(destination, sidecar, ct, appliedLastModified);
        }

        if (!request.UseExactOutputPath && appliedLastModified.HasValue)
            FileMaterializer.TrySetDirectoryLastWriteTimeUtc(destination, appliedLastModified.Value);

        return new DownloadResult(
            details.PublishedFileId,
            appId,
            DepotId: 0,
            ManifestId: manifestId,
            details.Title,
            details.TimeUpdated,
            destination,
            metaPath,
            downloaded + reused,
            downloaded,
            reused,
            RepeatedBytes: 0,
            FileCount: 1,
            ChunkCount: 1,
            elapsedMs,
            Retries: 0,
            Switches: 0,
            ConnectMs: null,
            IsLegacyUgc: true);
    }

    internal static DateTimeOffset? ResolveDepotTimestamp(
        bool preserveTimestamps,
        DateTimeOffset revisionUpdatedAt,
        DateTime manifestCreationTimeUtc)
    {
        if (!preserveTimestamps)
            return null;
        if (revisionUpdatedAt > DateTimeOffset.UnixEpoch)
            return revisionUpdatedAt.ToUniversalTime();
        var utc = manifestCreationTimeUtc.Kind == DateTimeKind.Local
            ? manifestCreationTimeUtc.ToUniversalTime()
            : DateTime.SpecifyKind(manifestCreationTimeUtc, DateTimeKind.Utc);
        return utc > DateTime.UnixEpoch ? new DateTimeOffset(utc) : null;
    }

    internal static bool TryValidateLegacyDownload(WorkshopItemDetails details, ulong? requestedManifestId)
    {
        if (!details.IsLegacyUgc)
            return false;

        if (requestedManifestId is > 0)
        {
            var matchesCurrentHandle =
                details.HasDepotManifest &&
                requestedManifestId.Value == details.HContentFile &&
                details.FileUrlMatchesHandle(requestedManifestId.Value);
            if (!matchesCurrentHandle)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.PurgedOrUnavailableManifest,
                    "Legacy non-depot Workshop items do not support pinned historical manifest IDs.",
                    publishedFileId: details.PublishedFileId,
                    manifestId: requestedManifestId);
            }
        }

        return true;
    }

    internal sealed class ChunkProgressTracker
    {
        private long _bytesWritten;
        private long _bytesReused;
        private long _bytesRepeated;
        private long _maxBytesDownloaded;
        private int _chunksDone;

        public void RecordWritten(int bytes)
        {
            if (bytes > 0) _bytesWritten += bytes;
            _chunksDone++;
        }

        public void RecordReused(int bytes)
        {
            if (bytes > 0) _bytesReused += bytes;
        }

        public void RecordRepeated(int bytes)
        {
            if (bytes > 0) _bytesRepeated += bytes;
        }

        public (long BytesDownloaded, long BytesReused, long BytesRepeated, int ChunksCompleted) GetProgressSnapshot()
        {
            var rawDownloaded = Math.Max(0, _bytesWritten - _bytesReused);
            if (rawDownloaded > _maxBytesDownloaded)
                _maxBytesDownloaded = rawDownloaded;
            var reportedReused = Math.Min(_bytesReused, Math.Max(0, _bytesWritten - _maxBytesDownloaded));
            return (_maxBytesDownloaded, reportedReused, _bytesRepeated, _chunksDone);
        }

        public (long BytesDownloaded, long BytesReused, long BytesRepeated, int ChunksCompleted) GetFinalSnapshot() =>
            (Math.Max(0, _bytesWritten - _bytesReused), _bytesReused, _bytesRepeated, _chunksDone);
    }

    internal static Lookahead<T> CreateIndexedLookahead<T>(int count, Func<int, Task<T>> loadByIndex) where T : class =>
        new(index =>
        {
            if (index >= (ulong)count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return loadByIndex((int)index);
        });

    internal static async Task<TValue> GetOrFetchCachedAsync<TKey, TValue>(
        ConcurrentDictionary<TKey, Lazy<Task<TValue>>> cache,
        TKey key,
        Func<Task<TValue>> factory,
        CancellationToken ct)
        where TKey : notnull
    {
        var lazy = cache.GetOrAdd(key, _ => new Lazy<Task<TValue>>(factory));
        Task<TValue> task;
        try
        {
            task = lazy.Value;
        }
        catch
        {
            cache.TryRemove(new KeyValuePair<TKey, Lazy<Task<TValue>>>(key, lazy));
            throw;
        }

        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (task.IsFaulted || task.IsCanceled)
                cache.TryRemove(new KeyValuePair<TKey, Lazy<Task<TValue>>>(key, lazy));
            throw;
        }
    }

    private async Task<DepotContext> GetDepotContextAsync(SessionHandle session, uint appId, CancellationToken ct)
    {
        session.EnsureCurrent();
        var depotId = await GetOrFetchCachedAsync(
            session.WorkshopDepotIds,
            appId,
            () => ResolveWorkshopDepotIdAsync(session, appId, CancellationToken.None),
            ct).ConfigureAwait(false);

        session.EnsureCurrent();
        return await GetOrFetchCachedAsync(
            session.Depots,
            (appId, depotId),
            () => BuildDepotContextAsync(session, appId, depotId, CancellationToken.None),
            ct).ConfigureAwait(false);
    }

    private async Task<uint> ResolveWorkshopDepotIdAsync(SessionHandle session, uint appId, CancellationToken ct)
    {
        var apps = session.GetHandler<SteamApps>();
        var product = await apps.PICSGetProductInfo(new SteamApps.PICSRequest(appId), null)
            .ToTask().WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);
        var info = product.Results?.SelectMany(r => r.Apps.Values).FirstOrDefault(a => a.ID == appId);
        var depotId = info?.KeyValues["depots"]["workshopdepot"].AsUnsignedInteger() ?? 0;
        return depotId == 0 ? appId : depotId;
    }

    private async Task<DepotContext> BuildDepotContextAsync(SessionHandle session, uint appId, uint depotId, CancellationToken ct)
    {
        var serversTask = session.GetHandler<SteamContent>().GetServersForSteamPipe(session.CellId, 20);
        var apps = session.GetHandler<SteamApps>();
        var keyResponse = await apps.GetDepotDecryptionKey(depotId, appId).ToTask().WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);

        if (keyResponse.Result != EResult.OK || keyResponse.DepotKey.Length != 32)
        {
            if (keyResponse.Result is EResult.AccessDenied or EResult.InsufficientPrivilege)
            {
                throw new WorkshopException(
                    session.IsAnonymous ? WorkshopErrorKind.RequiresLogin : WorkshopErrorKind.GameNotOwned,
                    session.IsAnonymous
                        ? $"App {appId} (depot {depotId}) requires a Steam account login that owns the game."
                        : $"Signed-in account does not appear to own app {appId} (depot {depotId} key denied: EResult.{keyResponse.Result}).",
                    steamResultCode: (int)keyResponse.Result,
                    appId: appId);
            }
            throw WorkshopException.FromSteamResult(keyResponse.Result, $"Depot key lookup (app {appId}, depot {depotId})", appId: appId, isAnonymous: session.IsAnonymous);
        }

        var servers = await serversTask.WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);
        var pool = new CdnPool(servers
            .Where(s => !string.IsNullOrEmpty(s.Host) && !s.UseAsProxy &&
                        s.Type is "SteamCache" or "CDN" &&
                        (s.AllowedAppIds is not { Length: > 0 } || s.AllowedAppIds.Contains(appId)))
            .OrderByDescending(s => s.Protocol == Server.ConnectionProtocol.HTTPS)
            .ThenBy(s => s.WeightedLoad)
            .Select(CdnPool.ToHttpsOnly)
            .OfType<Server>()
            .DistinctBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToArray());

        return new DepotContext(session, appId, depotId, keyResponse.DepotKey, pool);
    }

    internal async Task<DepotManifest> LoadManifestAsync(
        DepotContext depot,
        ulong manifestGid,
        CdnPool pool,
        ulong publishedFileId,
        CancellationToken ct)
    {
        var session = depot.Session;
        if (session.Cache?.FindManifest(depot.DepotId, manifestGid) is { } hit)
            return hit;

        var requestCode = await session.GetHandler<SteamContent>().GetManifestRequestCode(depot.DepotId, depot.AppId, manifestGid)
            .WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);

        if (requestCode == 0)
        {
            throw new WorkshopException(
                WorkshopErrorKind.PurgedOrUnavailableManifest,
                $"Steam returned request code 0 for manifest {manifestGid} (depot {depot.DepotId}). The manifest may be purged, private, or require game ownership.",
                publishedFileId: publishedFileId,
                manifestId: manifestGid,
                appId: depot.AppId);
        }

        var manifest = await pool.FetchAsync(
            server => depot.Access.RequestAsync(
                server.Host!,
                token => session.CdnClient.DownloadManifestAsync(depot.DepotId, manifestGid, requestCode, server, depot.DepotKey, cdnAuthToken: token),
                ct),
            ct).ConfigureAwait(false);

        if (session.Cache == null)
            PublicCache.CheckIdentity(depot.DepotId, manifestGid, manifest);
        else
            session.Cache.RememberManifest(depot.DepotId, manifestGid, manifest, _options);

        return manifest;
    }

    internal SessionLease AcquireSessionOrThrow()
    {
        bool isAnonymous;
        lock (_sessionSync)
        {
            if (_isConnected && _isLoggedIn && _activeSession != null && _activeSession.TryAcquire())
                return new SessionLease(_activeSession);
            isAnonymous = _isAnonymous && !_authenticatedSessionLost;
        }
        throw new WorkshopException(
            isAnonymous ? WorkshopErrorKind.NetworkError : WorkshopErrorKind.RequiresLogin,
            isAnonymous
                ? "Steam session ended before the CDN transfer could begin. Please retry."
                : "Your Steam session ended before the transfer could begin. Please sign in again.");
    }

    // Direct state-machine events for the in-memory engine tests. Transport subscriptions
    // always use the generation captured in SessionCallbacks.
    internal void HandleConnected() => HandleConnected(Volatile.Read(ref _sessionGeneration));
    internal void HandleDisconnected(bool userInitiated) => HandleDisconnected(Volatile.Read(ref _sessionGeneration), userInitiated);
    internal void HandleLoggedOff(EResult result) => HandleLoggedOff(Volatile.Read(ref _sessionGeneration), result);
    internal void HandleLoggedOn(EResult result, uint cellId) => HandleLoggedOn(Volatile.Read(ref _sessionGeneration), result, cellId);

    private void HandleConnected(long generation)
    {
        lock (_sessionSync)
        {
            if (generation != _sessionGeneration || generation != _pendingConnectGen || _phase != ConnectionPhase.Connecting)
                return;
            _expectingDisconnect = false;
            _isConnected = true;
            _phase = ConnectionPhase.ConnectedAwaitingAuth;
            _connectedTcs?.TrySetResult();
        }
    }

    private void HandleDisconnected(long generation, bool userInitiated)
    {
        lock (_sessionSync)
        {
            if (generation != _sessionGeneration) return;
            if (userInitiated)
            {
                _disconnectTcs?.TrySetResult();
                return;
            }
            if (_expectingDisconnect || _phase == ConnectionPhase.Disconnected)
                return;
            _isConnected = false;
            _isLoggedIn = false;
            _phase = ConnectionPhase.Disconnected;
            if (!_isAnonymous)
                _authenticatedSessionLost = true;
            _connectedTcs?.TrySetException(new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam."));
            _logOnAttempt?.Tcs.TrySetException(new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam during sign-in."));
        }
    }

    private static bool IsDefinitiveCredentialRejection(EResult result) =>
        result is EResult.Expired or EResult.Revoked or EResult.InvalidPassword;

    private void HandleLoggedOff(long generation, EResult result)
    {
        lock (_sessionSync)
        {
            // Ignore queued LoggedOff callbacks from retired generations or local teardown.
            if (generation != _sessionGeneration || _expectingDisconnect)
                return;

            var inActiveAuthPhase = _phase is ConnectionPhase.LoggedOn or ConnectionPhase.LoggingOn;
            // Ignore callbacks while connecting or waiting on interactive QR/Guard approval
            // before LogOn* is sent. Same-generation Disconnected sessions remain eligible for
            // definitive credential rejection so an interrupted save/session cannot keep a revoked token.
            if (!inActiveAuthPhase && _phase != ConnectionPhase.Disconnected)
                return;

            var attempt = _logOnAttempt is { } att && att.Generation == generation ? att : null;
            if (_logOnAttempt != null && attempt == null) return;
            var activeSaved = _activeSavedCredentials is { } saved && saved.Generation == generation
                ? saved.Credentials
                : null;
            var ack = _acknowledgedLogOn is { } a && a.Generation == generation ? a : null;

            CredentialRecord? credentials = null;
            Task? afterSave = null;
            var fromAttempt = false;
            if (activeSaved != null)
            {
                credentials = activeSaved;
            }
            else if (attempt?.SavedAuth is { IsSavedToken: true } savedAttempt)
            {
                credentials = savedAttempt.Credentials;
                fromAttempt = true;
            }
            else if (ack?.Credentials != null)
            {
                if (!ack.HasDeferredSave)
                {
                    credentials = ack.Credentials;
                }
                else if (ack.DeferredSaveDone != null)
                {
                    // DeferredSave has started (or completed): wait for it to finish before
                    // running ForgetMatching so cleanup never races ahead of persistence.
                    credentials = ack.Credentials;
                    afterSave = ack.DeferredSaveDone.Task;
                }
                // Otherwise DeferredSave has not started yet and will be skipped because
                // _phase is already Disconnected or leaving LoggingOn right here under _sessionSync.
            }

            if (!inActiveAuthPhase)
            {
                if (credentials == null || !IsDefinitiveCredentialRejection(result))
                    return;

                _activeSavedCredentials = null;
                _acknowledgedLogOn = null;
                if (fromAttempt)
                    _logOnAttempt = null;
                QueueSavedLoginRejectionLocked(credentials, result, afterSave);
                return;
            }

            _isLoggedIn = false;
            _phase = _isConnected ? ConnectionPhase.ConnectedAwaitingAuth : ConnectionPhase.Disconnected;
            _activeSavedCredentials = null;
            _acknowledgedLogOn = null;
            if (!_isAnonymous)
                _authenticatedSessionLost = true;
            attempt?.Tcs.TrySetException(WorkshopException.FromSteamResult(result, "Steam session ended"));
            if (credentials != null)
                QueueSavedLoginRejectionLocked(credentials, result, afterSave);
        }
    }

    private void HandleLoggedOn(long generation, EResult result, uint cellId)
    {
        lock (_sessionSync)
        {
            if (generation != _sessionGeneration || _phase != ConnectionPhase.LoggingOn ||
                _logOnAttempt is not { } attempt || attempt.Generation != generation)
                return;
            _logOnAttempt = null;
            if (result == EResult.OK)
            {
                // Keep the acknowledgement and remembered credentials through the commit window
                // even if the waiter has already timed out and is about to roll back.
                _acknowledgedLogOn = new AcknowledgedLogOn(
                    generation,
                    attempt.SavedAuth is { Remember: true } remembered ? remembered.Credentials : null,
                    HasDeferredSave: attempt.SavedAuth?.DeferredSave != null);
                _cellId = cellId;
                attempt.Tcs.TrySetResult(cellId);
                return;
            }
            attempt.Tcs.TrySetException(WorkshopException.FromSteamResult(result, "Steam sign-in"));
            if (attempt.SavedAuth is { IsSavedToken: true } saved)
                QueueSavedLoginRejectionLocked(saved.Credentials, result);
        }
    }

    private void QueueSavedLoginRejectionLocked(CredentialRecord credentials, EResult result, Task? afterSave = null)
    {
        if (!IsDefinitiveCredentialRejection(result))
            return;
        // Never block the single callback pump on a keyring helper or in-flight DeferredSave.
        // ForgetMatching rechecks the exact record under the store lock, even if another login has since completed.
        var cleanup = Task.Run(async () =>
        {
            if (afterSave != null)
            {
                try { await afterSave.ConfigureAwait(false); }
                catch { /* Still attempt matching cleanup in case save persisted before throwing. */ }
            }
            try { _authService.RejectSavedIfDefinitive(credentials, result); }
            catch { /* Best effort. Preserve the original Steam failure. */ }
        });
        _credentialCleanups.Add(cleanup);
        _ = cleanup.ContinueWith(completed =>
        {
            lock (_sessionSync) _credentialCleanups.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal void EnsureLoggingOnOrThrow(long expectedGeneration)
    {
        lock (_sessionSync)
        {
            ThrowIfDisposed();
            if (!_isConnected || _phase != ConnectionPhase.LoggingOn || _sessionGeneration != expectedGeneration)
            {
                throw new WorkshopException(
                    WorkshopErrorKind.NetworkError,
                    "Steam session disconnected or ended before sign-in could finish.");
            }
        }
    }

    internal void CommitSessionOrThrow(
        long expectedGeneration,
        bool isAccount,
        CredentialRecord? credentials,
        ulong steamId,
        SessionHandle nextSession,
        bool remember = true)
    {
        var committed = false;
        try
        {
            lock (_sessionSync)
            {
                ThrowIfDisposed();
                if (!_isConnected || _phase != ConnectionPhase.LoggingOn || _sessionGeneration != expectedGeneration ||
                    nextSession.Generation != expectedGeneration || nextSession.Steam != _steamClient)
                {
                    throw new WorkshopException(
                        WorkshopErrorKind.NetworkError,
                        "Steam session disconnected or ended before sign-in could complete.");
                }
                _isLoggedIn = true;
                _phase = ConnectionPhase.LoggedOn;
                _isAnonymous = !isAccount;
                _authenticatedSessionLost = false;
                _accountName = isAccount ? credentials!.AccountName : null;
                _activeSavedCredentials = isAccount && remember ? new ActiveSavedCredentials(expectedGeneration, credentials!) : null;
                _acknowledgedLogOn = null;
                _steamId = steamId;
                _activeSession = nextSession;
                committed = true;
            }
        }
        finally
        {
            if (!committed)
                nextSession.Release();
        }
    }

    internal async Task EnsureLoggedInAsync(CancellationToken ct)
    {
        using var lease = await EnsureLoggedInAndAcquireSessionAsync(ct).ConfigureAwait(false);
    }

    internal async Task<SessionLease> EnsureLoggedInAndAcquireSessionAsync(CancellationToken ct)
    {
        lock (_sessionSync)
        {
            ThrowIfDisposed();
            if (_isLoggedIn && _isConnected && _activeSession != null && _activeSession.TryAcquire())
                return new SessionLease(_activeSession);
        }

        using var linked = CreateLinkedDisposeToken(ct);
        try
        {
            await _connectLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposing) != 0)
        {
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }

        try
        {
            ThrowIfDisposed();
            bool isAuthenticated;
            string? expectedAccount;
            lock (_sessionSync)
            {
                // Re-check after acquiring lock so concurrent callers share one connection.
                if (_isLoggedIn && _isConnected && _activeSession != null && _activeSession.TryAcquire())
                    return new SessionLease(_activeSession);
                isAuthenticated = !_isAnonymous || _authenticatedSessionLost;
                expectedAccount = _accountName;
            }

            if (isAuthenticated)
            {
                var saved = _authService.CredentialStore.Load();
                if (saved != null &&
                    (string.IsNullOrEmpty(expectedAccount) ||
                     saved.AccountName.Equals(expectedAccount, StringComparison.OrdinalIgnoreCase)))
                {
                    await ConnectAndLoginLockedAsync(_ => Task.FromResult<SteamAuthService.PreparedLogOn?>(
                        _authService.PrepareSavedLogin(expectedAccount)), ct, expectedAccount: expectedAccount).ConfigureAwait(false);
                    return AcquireSessionOrThrow();
                }

                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    "Your signed-in Steam session was disconnected. Please sign in again instead of falling back to anonymous access.");
            }

            await ConnectAndLoginLockedAsync(PrepareAnonymous, ct).ConfigureAwait(false);
            return AcquireSessionOrThrow();
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task ConnectAndLoginAsync(
        Func<CancellationToken, Task<SteamAuthService.PreparedLogOn?>> prepare,
        CancellationToken ct,
        string? expectedAccount = null)
    {
        ThrowIfDisposed();
        using var linked = CreateLinkedDisposeToken(ct);
        try
        {
            await _connectLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposing) != 0)
        {
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }

        try
        {
            ThrowIfDisposed();
            await ConnectAndLoginLockedAsync(prepare, ct, expectedAccount: expectedAccount).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    internal const int MaxCmConnectAttempts = 4;

    internal static bool IsRetryableCmDisconnect(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is WorkshopException
        {
            Kind: WorkshopErrorKind.NetworkError or WorkshopErrorKind.Timeout
        };

    internal static string CmServerKey(ServerRecord server) =>
        $"{server.ProtocolTypes}:{server.GetHost()}:{server.GetPort()}";

    internal static ServerRecord? SelectNextCmCandidate(
        IReadOnlyList<ServerRecord> availableServers,
        ProtocolTypes allowedProtocols,
        ServerRecord? preferredCandidate,
        ISet<string> triedKeys,
        bool preferAlternateProtocol,
        ProtocolTypes lastProtocol)
    {
        if (preferredCandidate != null &&
            (preferredCandidate.ProtocolTypes & allowedProtocols) != 0 &&
            (!preferAlternateProtocol || (preferredCandidate.ProtocolTypes & lastProtocol) == 0) &&
            triedKeys.Add(CmServerKey(preferredCandidate)))
        {
            return preferredCandidate;
        }

        var compatible = availableServers
            .Where(s => (s.ProtocolTypes & allowedProtocols) != 0 && !triedKeys.Contains(CmServerKey(s)))
            .ToArray();
        if (compatible.Length == 0)
        {
            if (preferredCandidate != null &&
                (preferredCandidate.ProtocolTypes & allowedProtocols) != 0 &&
                triedKeys.Add(CmServerKey(preferredCandidate)))
            {
                return preferredCandidate;
            }
            return null;
        }

        var chosen = preferAlternateProtocol
            ? compatible.FirstOrDefault(s => (s.ProtocolTypes & lastProtocol) == 0) ?? compatible[0]
            : compatible[0];
        triedKeys.Add(CmServerKey(chosen));
        return chosen;
    }

    internal static async Task ExecuteWithCmRetryAsync(
        int maxAttempts,
        Func<int, CancellationToken, Task> connectAttemptAsync,
        Func<int, TimeSpan>? retryDelay,
        CancellationToken ct,
        Func<Exception, bool>? shouldRetry = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0 && retryDelay != null)
            {
                var delay = retryDelay(attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            try
            {
                await connectAttemptAsync(attempt, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (
                attempt + 1 < maxAttempts &&
                IsRetryableCmDisconnect(ex, ct) &&
                (shouldRetry == null || shouldRetry(ex)))
            {
                // A transient CM disconnect or timeout can be retried on another endpoint.
            }
        }
    }

    private async Task<long> ConnectCmWithRetryLockedAsync(CancellationToken ct)
    {
        LogOffAndDisconnectLocked();

        var triedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedCachedDirectory = false;
        var preparedDirectory = false;
        var exhaustedCandidates = false;
        var lastProtocol = default(ProtocolTypes);
        Exception? lastError = null;
        long winningGeneration = 0;

        await ExecuteWithCmRetryAsync(
            MaxCmConnectAttempts,
            async (attempt, token) =>
            {
                await DrainDisconnectAsync(token).ConfigureAwait(false);
                if (!preparedDirectory)
                {
                    usedCachedDirectory = await _transport.PrepareDirectoryAsync(_steamConfig, token).ConfigureAwait(false);
                    preparedDirectory = true;
                }
                else if (attempt == 1 && usedCachedDirectory)
                {
                    // Refresh a potentially stale steam-cm-v1.bin once across the retry sequence.
                    usedCachedDirectory = false;
                    await _transport.PrepareDirectoryAsync(_steamConfig, token).ConfigureAwait(false);
                }

                var endpoints = _steamConfig.ServerList.GetAllEndPoints();
                var preferred = endpoints.Length > 0
                    ? _steamConfig.ServerList.GetNextServerCandidate(_steamConfig.ProtocolTypes)
                    : null;
                var candidate = SelectNextCmCandidate(
                    endpoints,
                    _steamConfig.ProtocolTypes,
                    preferred,
                    triedKeys,
                    preferAlternateProtocol: attempt == 2 && lastProtocol != default,
                    lastProtocol);

                if (attempt > 0 && candidate == null)
                {
                    exhaustedCandidates = true;
                    throw lastError ?? new WorkshopException(
                        WorkshopErrorKind.NetworkError,
                        "Disconnected from Steam.");
                }

                if (candidate != null)
                    lastProtocol = candidate.ProtocolTypes;

                token.ThrowIfCancellationRequested();
                if (_sessionGeneration != 0)
                {
                    if (_transport is SteamTransport previous)
                        await previous.DisposeAsync().ConfigureAwait(false);
                    _steamClient = new SteamClient(_steamConfig);
                    if (_transport is SteamTransport)
                        _transport = new SteamTransport(_steamClient, _directoryCache);
                }

                token.ThrowIfCancellationRequested();
                long generation;
                TaskCompletionSource connectedTcs;
                lock (_sessionSync)
                {
                    _pendingConnectGen = generation = ++_sessionGeneration;
                    _connectedTcs = connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _phase = ConnectionPhase.Connecting;
                    _expectingDisconnect = false;
                }

                try
                {
                    _transport.Connect(candidate, new SessionCallbacks(this, generation));
                    await WaitForSteamAsync(connectedTcs.Task, "connecting to Steam", token).ConfigureAwait(false);
                    winningGeneration = generation;
                }
                catch (Exception ex)
                {
                    // Retire a pending (blackholed) transport too, and drain it before the next attempt.
                    LogOffAndDisconnectLocked();
                    if (IsRetryableCmDisconnect(ex, token))
                    {
                        lastError = ex;
                        exhaustedCandidates = endpoints.Length > 0 &&
                            endpoints.All(e => (e.ProtocolTypes & _steamConfig.ProtocolTypes) == 0 || triedKeys.Contains(CmServerKey(e))) &&
                            !(attempt == 0 && usedCachedDirectory);
                        if (usedCachedDirectory || exhaustedCandidates || attempt + 1 == MaxCmConnectAttempts)
                            _directoryCache.Invalidate();
                    }
                    throw;
                }
            },
            attempt => TimeSpan.FromMilliseconds(150 * attempt),
            ct,
            _ => !exhaustedCandidates).ConfigureAwait(false);

        return winningGeneration;
    }

    internal Task ConnectAndLoginLockedAsync(
        Func<Task<SteamAuthService.PreparedLogOn?>> prepare,
        CancellationToken ct,
        Action? beforeRollback = null,
        string? expectedAccount = null) =>
        ConnectAndLoginLockedAsync(_ => prepare(), ct, beforeRollback, expectedAccount);

    private async Task ConnectAndLoginLockedAsync(
        Func<CancellationToken, Task<SteamAuthService.PreparedLogOn?>> prepare,
        CancellationToken ct,
        Action? beforeRollback = null,
        string? expectedAccount = null)
    {
        ThrowIfDisposed();
        using var linked = CreateLinkedDisposeToken(ct);
        var token = linked.Token;

        long generation;
        try
        {
            generation = await ConnectCmWithRetryLockedAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref _disposing) != 0)
        {
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }

        try
        {
            var prepared = await prepare(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();

            if (!string.IsNullOrEmpty(expectedAccount))
            {
                if (prepared == null)
                {
                    throw new WorkshopException(
                        WorkshopErrorKind.RequiresLogin,
                        $"Expected Steam account '{expectedAccount}' instead of anonymous sign-in. Please sign in again.");
                }
                SteamAuthService.ValidateExpectedAccount(prepared.Credentials, expectedAccount);
            }

            var attempt = new LogOnAttempt(
                generation,
                new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously),
                prepared is { Remember: true } ? prepared : null);

            lock (_sessionSync)
            {
                ThrowIfDisposed();
                if (!_isConnected || _phase != ConnectionPhase.ConnectedAwaitingAuth || _sessionGeneration != generation)
                    throw new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam before sign-in could start.");
                _logOnAttempt = attempt;
                _phase = ConnectionPhase.LoggingOn;
            }

            _transport.LogOn(prepared);
            await WaitForSteamAsync(attempt.Tcs.Task, "signing in to Steam", token).ConfigureAwait(false);
            EnsureLoggingOnOrThrow(generation);
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();

            if (prepared?.DeferredSave != null)
            {
                TaskCompletionSource saveDone;
                lock (_sessionSync)
                {
                    ThrowIfDisposed();
                    if (!_isConnected || _phase != ConnectionPhase.LoggingOn || _sessionGeneration != generation)
                    {
                        throw new WorkshopException(
                            WorkshopErrorKind.NetworkError,
                            "Steam session disconnected or ended before sign-in could finish.");
                    }
                    token.ThrowIfCancellationRequested();
                    saveDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (_acknowledgedLogOn is { } ack && ack.Generation == generation)
                        _acknowledgedLogOn = ack with { DeferredSaveDone = saveDone };
                }

                try
                {
                    prepared.DeferredSave();
                }
                finally
                {
                    saveDone.TrySetResult();
                }
            }

            EnsureLoggingOnOrThrow(generation);
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();

            var isAccount = prepared != null;
            var nextSession = new SessionHandle(this, generation, isAccount);
            CommitSessionOrThrow(
                generation,
                isAccount,
                prepared?.Credentials,
                _steamClient.SteamID?.ConvertToUInt64() ?? 0,
                nextSession,
                remember: prepared?.Remember ?? false);
        }
        catch (Exception ex) when (
            !ct.IsCancellationRequested &&
            Volatile.Read(ref _disposing) != 0 &&
            ex is OperationCanceledException or WorkshopException { Kind: WorkshopErrorKind.AuthCancelled })
        {
            try { beforeRollback?.Invoke(); }
            finally { LogOffAndDisconnectLocked(); }
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }
        catch
        {
            // Even before commit, a successful LogOn followed by a failed save is a live session.
            try { beforeRollback?.Invoke(); }
            finally { LogOffAndDisconnectLocked(); }
            throw;
        }
    }

    private async Task WaitForSteamAsync(Task completion, string operation, CancellationToken ct)
    {
        try { await completion.WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            ObserveFaulted(completion);
            ct.ThrowIfCancellationRequested();
            throw new WorkshopException(WorkshopErrorKind.Timeout, $"Timed out {operation}.", ex);
        }
        catch (OperationCanceledException)
        {
            ObserveFaulted(completion);
            throw;
        }
    }

    private static void ObserveFaulted(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted) _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void RetireTcs(TaskCompletionSource? tcs)
    {
        if (tcs == null) return;
        tcs.TrySetCanceled();
        if (tcs.Task.IsFaulted)
            _ = tcs.Task.Exception;
    }

    private static void RetireTcs<T>(TaskCompletionSource<T>? tcs)
    {
        if (tcs == null) return;
        tcs.TrySetCanceled();
        if (tcs.Task.IsFaulted)
            _ = tcs.Task.Exception;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposing) != 0, this);
    }

    private CancellationTokenSource CreateLinkedDisposeToken(CancellationToken ct)
    {
        ThrowIfDisposed();
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(typeof(WorkshopVaultClient).FullName);
        }
    }

    private async Task DrainDisconnectAsync(CancellationToken ct)
    {
        TaskCompletionSource? pending;
        lock (_sessionSync) pending = _disconnectTcs;
        if (pending == null) return;

        // SteamKit may have already lost the transport and never issue a local disconnect callback.
        try { await pending.Task.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
        catch (TimeoutException) { ct.ThrowIfCancellationRequested(); }
        lock (_sessionSync)
        {
            if (ReferenceEquals(_disconnectTcs, pending))
                _disconnectTcs = null;
        }
    }

    private void LogOffAndDisconnectLocked()
    {
        bool shouldLogOff;
        bool shouldDisconnect;
        SessionHandle? retiredSession;
        TaskCompletionSource? retiredConnectedTcs;
        LogOnAttempt? retiredAttempt;
        lock (_sessionSync)
        {
            shouldLogOff = (!_isAnonymous && _isLoggedIn) || _acknowledgedLogOn?.Generation == _sessionGeneration;
            shouldDisconnect = _isConnected || _phase == ConnectionPhase.Connecting;
            if (shouldDisconnect)
                _disconnectTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _expectingDisconnect = _disconnectTcs != null;
            _isLoggedIn = false;
            _isConnected = false;
            _phase = ConnectionPhase.Disconnected;
            retiredConnectedTcs = _connectedTcs;
            _connectedTcs = null;
            retiredAttempt = _logOnAttempt;
            _logOnAttempt = null;
            _acknowledgedLogOn = null;
            _activeSavedCredentials = null;
            retiredSession = _activeSession;
            _activeSession = null;
        }

        RetireTcs(retiredConnectedTcs);
        RetireTcs(retiredAttempt?.Tcs);

        if (shouldLogOff)
        {
            try { _transport.LogOff(); }
            catch { }
        }
        if (shouldDisconnect)
        {
            try { _transport.Disconnect(); }
            catch { }
        }

        // Release only the session owner's reference; in-flight downloads finish before CdnClient.Dispose runs.
        retiredSession?.Release();
    }

    private bool IsCurrentlyAnonymous()
    {
        lock (_sessionSync) return _isAnonymous;
    }

    private static uint ResolveAppId(WorkshopItemDetails details, uint? overrideAppId)
    {
        var appId = overrideAppId is > 0 ? overrideAppId.Value : details.ConsumerAppId;
        if (appId == 0)
            throw new WorkshopException(
                WorkshopErrorKind.InvalidArgument,
                $"Could not determine Steam AppID for item {details.PublishedFileId}. Specify an explicit AppID override.",
                publishedFileId: details.PublishedFileId);
        return appId;
    }

    private static void EnsureItemAccessible(WorkshopItemDetails details, bool isAnonymous)
    {
        if ((EResult)details.ResultCode != EResult.OK)
            throw WorkshopException.FromSteamResult((EResult)details.ResultCode, "Workshop item lookup", details.PublishedFileId, isAnonymous: isAnonymous);
        if (details.Banned)
            throw new WorkshopException(WorkshopErrorKind.AccessDenied, $"Workshop item {details.PublishedFileId} is banned/removed by Steam.", publishedFileId: details.PublishedFileId);
        if (details.Visibility != WorkshopVisibility.Public && isAnonymous)
            throw new WorkshopException(
                WorkshopErrorKind.RequiresLogin,
                $"Workshop item {details.PublishedFileId} is {details.Visibility}. Sign in with an authorized Steam account to access it.",
                publishedFileId: details.PublishedFileId);
    }

    private static WorkshopItemDetails MapDetails(PublishedFileDetails d) =>
        new(
            d.publishedfileid,
            d.consumer_appid,
            d.creator_appid,
            d.title ?? "",
            d.file_description ?? "",
            d.creator,
            d.file_size,
            DateTimeOffset.FromUnixTimeSeconds(d.time_created),
            DateTimeOffset.FromUnixTimeSeconds(d.time_updated),
            (WorkshopVisibility)d.visibility,
            d.banned,
            d.file_type,
            d.tags?.Select(t => t.tag).Where(t => !string.IsNullOrEmpty(t)).ToArray() ?? [],
            d.children?.Select(c => c.publishedfileid).Where(id => id != 0).ToArray() ?? [],
            d.preview_url ?? "",
            d.hcontent_file,
            d.file_url ?? "",
            d.filename ?? "",
            (int)d.result);

    private static IReadOnlyList<WorkshopRevision> MarkCurrent(IReadOnlyList<WorkshopRevision> rows, ulong currentManifest)
    {
        if (currentManifest == 0) return rows;
        var marked = false;
        var list = new List<WorkshopRevision>(rows.Count);
        foreach (var r in rows)
        {
            var isCur = !marked && r.ManifestId == currentManifest;
            if (isCur) marked = true;
            list.Add(r with { IsCurrent = isCur });
        }
        return list;
    }

    private static uint ToUnixSeconds(DateTimeOffset dt) =>
        dt == DateTimeOffset.MinValue ? 0u : (uint)Math.Max(0, dt.ToUnixTimeSeconds());

    private static void EnsureValidId(ulong id, string paramName)
    {
        if (!WorkshopUrlParser.IsValidId(id))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, $"Invalid {paramName}: must be a positive 64-bit Steam ID.");
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? started = null;
        Task task;
        lock (_sessionSync)
        {
            if (_disposeTask != null)
            {
                task = _disposeTask;
            }
            else
            {
                Volatile.Write(ref _disposing, 1);
                started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = task = started.Task;
            }
        }
        if (started != null)
            _ = RunDisposeCoreAsync(started);
        return new ValueTask(task);
    }

    private async Task RunDisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Cancel outside _sessionSync and swallow arbitrary callback exceptions so
        // final transport retirement and cleanup always complete.
        try { _disposeCts.Cancel(); }
        catch { }

        await _connectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            LogOffAndDisconnectLocked();
            lock (_sessionSync)
            {
                _isConnected = false;
                _isLoggedIn = false;
                _isAnonymous = true;
                _authenticatedSessionLost = false;
                _accountName = null;
                _activeSavedCredentials = null;
                _steamId = 0;
            }
            if (_transport is SteamTransport transport)
                await transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }

        Task cleanup;
        lock (_sessionSync) cleanup = Task.WhenAll(_credentialCleanups);
        try { await cleanup.WaitAsync(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false); }
        catch (TimeoutException) { /* A blocked keyring must not prevent application shutdown. */ }
        _legacyHttp.Dispose();
        _disposeCts.Dispose();
    }
}
