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
    private readonly SteamClient _steamClient;
    private readonly CallbackManager _callbacks;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<(uint AppId, uint DepotId), Lazy<Task<DepotContext>>> _depotCache = new();
    private readonly ConcurrentDictionary<uint, Lazy<Task<uint>>> _workshopDepotIds = new();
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

    private Task? _callbackPump;
    private long _sessionGeneration;
    private long _pendingConnectGen;
    private bool _expectingDisconnect;
    private ConnectionPhase _phase = ConnectionPhase.Disconnected;
    private TaskCompletionSource? _connectedTcs;
    private LogOnAttempt? _logOnAttempt;
    private CredentialRecord? _activeSavedCredentials;
    private SessionHandle? _activeSession;
    private bool _isConnected;
    private bool _isLoggedIn;
    private bool _isAnonymous = true;
    private bool _authenticatedSessionLost;
    private string? _accountName;
    private ulong _steamId;
    private uint _cellId;
    private bool _disposed;

    private sealed record DepotContext(uint AppId, uint DepotId, byte[] DepotKey, CdnPool Pool, ServerAccess Access);

    internal sealed class SessionHandle(Client cdnClient, PublicCache? cache)
    {
        private int _refCount = 1;
        public Client CdnClient { get; } = cdnClient;
        public PublicCache? Cache { get; } = cache;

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
                try { CdnClient.Dispose(); } catch { }
            }
        }
    }

    internal readonly struct SessionLease(SessionHandle handle) : IDisposable
    {
        public Client CdnClient => handle.CdnClient;
        public PublicCache? Cache => handle.Cache;
        public void Dispose() => handle.Release();
    }

    public WorkshopVaultClient(WorkshopOptions? options = null, ICredentialStore? credentialStore = null)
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
        _callbacks = new CallbackManager(_steamClient);

        _callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => HandleConnected());

        _callbacks.Subscribe<SteamClient.DisconnectedCallback>(callback => HandleDisconnected(callback.UserInitiated));

        _callbacks.Subscribe<SteamUser.LoggedOffCallback>(callback => HandleLoggedOff(callback.Result));

        _callbacks.Subscribe<SteamUser.LoggedOnCallback>(callback => HandleLoggedOn(callback.Result, callback.CellID));
    }

    public static WorkshopVaultClient CreateDefault(WorkshopOptions? options = null) => new(options);

    public WorkshopOptions Options => _options;
    public HistoryCache HistoryCache => _historyCache;
    public SteamAuthService AuthService => _authService;

    public SteamAuthStatus AuthStatus
    {
        get
        {
            bool loggedIn, anon;
            string? account;
            ulong steamId;
            uint cellId;
            lock (_sessionSync)
            {
                loggedIn = _isLoggedIn;
                anon = _isAnonymous;
                account = _accountName;
                steamId = _steamId;
                cellId = _cellId;
            }
            return new SteamAuthStatus(
                IsLoggedIn: loggedIn,
                IsAnonymous: anon,
                AccountName: account,
                SteamId: steamId,
                CellId: cellId,
                HasSavedLogin: _authService.HasSavedLogin(),
                SavedAccountName: _authService.GetSavedAccountName());
        }
    }

    public bool HasSavedLogin() => _authService.HasSavedLogin();
    public string? GetSavedAccountName() => _authService.GetSavedAccountName();
    public bool ForgetSavedLogin() => _authService.ForgetLogin();

    public Task ConnectAnonymousAsync(CancellationToken ct = default) =>
        ConnectAndLoginAsync(SteamLoginMode.Anonymous, null, null, null, remember: false, ct);

    public Task LoginWithSavedAsync(CancellationToken ct = default) =>
        ConnectAndLoginAsync(SteamLoginMode.SavedToken, null, null, null, remember: true, ct);

    public Task LoginWithQrAsync(ILoginPrompt prompt, bool remember = false, CancellationToken ct = default) =>
        ConnectAndLoginAsync(SteamLoginMode.QrCode, null, null, prompt, remember, ct);

    public Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember = false, CancellationToken ct = default) =>
        ConnectAndLoginAsync(SteamLoginMode.Credentials, username, password, prompt, remember, ct);

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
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
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<WorkshopItemDetails> GetDetailsAsync(ulong publishedFileId, CancellationToken ct = default)
    {
        EnsureValidId(publishedFileId, nameof(publishedFileId));
        var list = await GetDetailsBatchAsync([publishedFileId], includeChildren: true, ct);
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
        await EnsureLoggedInAsync(ct);
        var uniqueIds = publishedFileIds.Where(WorkshopUrlParser.IsValidId).Distinct().ToArray();
        if (uniqueIds.Length == 0)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "At least one valid Workshop ID is required.");

        var service = CreatePublishedFileService();
        var results = new Dictionary<ulong, WorkshopItemDetails>(uniqueIds.Length);

        foreach (var batch in uniqueIds.Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            var request = new CPublishedFile_GetDetails_Request { includechildren = includeChildren, includetags = true };
            request.publishedfileids.AddRange(batch);

            var response = await service.GetDetails(request).ToTask().WaitAsync(_options.RequestTimeout, ct);
            if (response.Result != EResult.OK)
                throw WorkshopException.FromSteamResult(response.Result, "PublishedFile.GetDetails", isAnonymous: _isAnonymous);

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
        var details = await GetDetailsAsync(collectionId, ct);
        ValidateCollectionDetails(details);

        IReadOnlyDictionary<ulong, WorkshopItemDetails> map = new Dictionary<ulong, WorkshopItemDetails>();
        if (includeItemDetails && details.Children.Count > 0)
            map = await GetDetailsBatchAsync(details.Children, includeChildren: false, ct);

        return BuildCollectionDetails(details, map);
    }

    internal void ValidateCollectionDetails(WorkshopItemDetails details)
    {
        EnsureItemAccessible(details);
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
        IReadOnlyDictionary<ulong, WorkshopItemDetails> childMap)
    {
        ValidateCollectionDetails(details);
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
        var details = await GetDetailsAsync(publishedFileId, ct);
        EnsureItemAccessible(details);
        var service = CreatePublishedFileService();
        var (rows, total) = await VersionResolver.ReadPageAsync(
            service, publishedFileId, offset, count, _options.RequestTimeout, _isAnonymous, ct);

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

        var details = await GetDetailsAsync(publishedFileId, ct);
        EnsureItemAccessible(details);
        var service = CreatePublishedFileService();

        return await _historyCache.UpdateIncrementalAsync(
            publishedFileId,
            details.HContentFile,
            details.TimeUpdated,
            (offset, count, token) => VersionResolver.ReadPageAsync(
                service, publishedFileId, offset, count, _options.RequestTimeout, _isAnonymous, token),
            token => VersionResolver.FetchAllAsync(
                publishedFileId,
                (off, cnt, t) => VersionResolver.ReadPageAsync(
                    service, publishedFileId, off, cnt, _options.RequestTimeout, _isAnonymous, t),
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
        var details = await GetDetailsAsync(publishedFileId, ct);
        EnsureItemAccessible(details);
        var current = new WorkshopRevision(
            details.HContentFile,
            details.TimeUpdated,
            ToUnixSeconds(details.TimeUpdated),
            "",
            "",
            IsCurrent: true);

        var service = CreatePublishedFileService();
        return await VersionResolver.ResolvePinnedAsync(
            publishedFileId,
            manifestId,
            current,
            (offset, token) => VersionResolver.ReadPageAsync(
                service, publishedFileId, offset, VersionResolver.MaxPageCount, _options.RequestTimeout, _isAnonymous, token),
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
        EnsureValidId(baseManifestId, nameof(baseManifestId));
        EnsureValidId(targetManifestId, nameof(targetManifestId));

        var details = await GetDetailsAsync(publishedFileId, ct);
        EnsureItemAccessible(details);
        if (!details.HasDepotManifest || details.IsLegacyUgc)
            throw new WorkshopException(
                WorkshopErrorKind.LegacyNoUrl,
                "Manifest comparison is not supported for legacy non-depot UGC items.",
                publishedFileId: publishedFileId);

        var service = CreatePublishedFileService();
        var current = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "");
        Task<(IReadOnlyList<WorkshopRevision>, uint)> Read(uint off, CancellationToken t) =>
            VersionResolver.ReadPageAsync(service, publishedFileId, off, VersionResolver.MaxPageCount, _options.RequestTimeout, _isAnonymous, t);

        await VersionResolver.ResolvePinnedAsync(publishedFileId, baseManifestId, current, Read, _options.MaxHistoryEntries, ct: ct);
        if (targetManifestId != baseManifestId)
            await VersionResolver.ResolvePinnedAsync(publishedFileId, targetManifestId, current, Read, _options.MaxHistoryEntries, ct: ct);

        var appId = ResolveAppId(details, appIdOverride);
        var depot = await GetDepotContextAsync(appId, ct);
        var pool = depot.Pool.Fork();

        using var session = AcquireSessionOrThrow();
        var baseManifest = await LoadManifestAsync(depot, session, baseManifestId, pool, publishedFileId, ct);
        var targetManifest = targetManifestId == baseManifestId
            ? baseManifest
            : await LoadManifestAsync(depot, session, targetManifestId, pool, publishedFileId, ct);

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

        await EnsureLoggedInAsync(ct);
        var reqList = requests.ToArray();
        var detailsMap = await GetDetailsBatchAsync(reqList.Select(r => r.PublishedFileId).ToArray(), includeChildren: false, ct);

        // Separate legacy items from depot items while preserving order via dictionary.
        var results = new Dictionary<int, DownloadResult>(reqList.Length);
        var depotJobs = new List<(int Index, DownloadRequest Request, WorkshopItemDetails Details, WorkshopRevision Selected, uint AppId)>();
        var service = CreatePublishedFileService();

        for (var i = 0; i < reqList.Length; i++)
        {
            var req = reqList[i];
            if (!detailsMap.TryGetValue(req.PublishedFileId, out var details))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"Workshop item {req.PublishedFileId} was not found.", publishedFileId: req.PublishedFileId);

            EnsureItemAccessible(details);
            var appId = ResolveAppId(details, req.AppIdOverride);

            if (TryValidateLegacyDownload(details, req.ManifestId))
            {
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
                    (off, t) => VersionResolver.ReadPageAsync(service, req.PublishedFileId, off, VersionResolver.MaxPageCount, _options.RequestTimeout, _isAnonymous, t),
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
            await ExecuteDepotJobsAsync(depotJobs, results, progress, ct);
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

        var details = await GetDetailsAsync(publishedFileId, ct);
        EnsureItemAccessible(details);
        var current = new WorkshopRevision(details.HContentFile, details.TimeUpdated, ToUnixSeconds(details.TimeUpdated), "", "");
        var service = CreatePublishedFileService();

        await VersionResolver.ResolvePinnedAsync(
            publishedFileId,
            manifestId,
            current,
            (off, t) => VersionResolver.ReadPageAsync(service, publishedFileId, off, VersionResolver.MaxPageCount, _options.RequestTimeout, _isAnonymous, t),
            _options.MaxHistoryEntries,
            ct: ct);

        var appId = ResolveAppId(details, appIdOverride);
        var depot = await GetDepotContextAsync(appId, ct);
        using var session = AcquireSessionOrThrow();
        var manifest = await LoadManifestAsync(depot, session, manifestId, depot.Pool.Fork(), publishedFileId, ct);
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
        List<(int Index, DownloadRequest Request, WorkshopItemDetails Details, WorkshopRevision Selected, uint AppId)> jobs,
        Dictionary<int, DownloadResult> results,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        // Group by AppId so each game resolves its own workshop depot & key cleanly.
        foreach (var group in jobs.GroupBy(j => j.AppId))
        {
            var appId = group.Key;
            var groupJobs = group.ToArray();
            var depot = await GetDepotContextAsync(appId, ct);
            using var session = AcquireSessionOrThrow();
            var templatePool = depot.Pool.Fork();
            var prefetchPool = templatePool.Fork();

            var lookahead = CreateIndexedLookahead(
                groupJobs.Length,
                async nextIndex =>
                {
                    _cdnTiming.Speculative.Value = true;
                    var nextJob = groupJobs[nextIndex];
                    return await LoadManifestAsync(depot, session, nextJob.Selected.ManifestId, prefetchPool, nextJob.Request.PublishedFileId, ct);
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
                        manifest = prepared ?? await LoadManifestAsync(depot, session, job.Selected.ManifestId, lane, job.Request.PublishedFileId, ct);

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
                            cache: session.Cache);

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
                        metadataPath = await WorkshopMetadataSidecarStore.WriteAsync(destination, sidecar, ct);
                    }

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
        var (filePath, downloaded, reused, elapsedMs) = await LegacyDownloader.DownloadAsync(
            _legacyHttp,
            details.PublishedFileId,
            details.FileUrl,
            destination,
            details.FileName,
            maxBytes,
            request.Resume,
            allowHttpForTesting: false,
            progress,
            ct);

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
            metaPath = await WorkshopMetadataSidecarStore.WriteAsync(destination, sidecar, ct);
        }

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

    private async Task<DepotContext> GetDepotContextAsync(uint appId, CancellationToken ct)
    {
        var depotId = await GetOrFetchCachedAsync(
            _workshopDepotIds,
            appId,
            () => ResolveWorkshopDepotIdAsync(appId, CancellationToken.None),
            ct).ConfigureAwait(false);

        return await GetOrFetchCachedAsync(
            _depotCache,
            (appId, depotId),
            () => BuildDepotContextAsync(appId, depotId, CancellationToken.None),
            ct).ConfigureAwait(false);
    }

    private async Task<uint> ResolveWorkshopDepotIdAsync(uint appId, CancellationToken ct)
    {
        var apps = _steamClient.GetHandler<SteamApps>()!;
        var product = await apps.PICSGetProductInfo(new SteamApps.PICSRequest(appId), null)
            .ToTask().WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);
        var info = product.Results?.SelectMany(r => r.Apps.Values).FirstOrDefault(a => a.ID == appId);
        var depotId = info?.KeyValues["depots"]["workshopdepot"].AsUnsignedInteger() ?? 0;
        return depotId == 0 ? appId : depotId;
    }

    private async Task<DepotContext> BuildDepotContextAsync(uint appId, uint depotId, CancellationToken ct)
    {
        var apps = _steamClient.GetHandler<SteamApps>()!;
        var content = _steamClient.GetHandler<SteamContent>()!;
        var serversTask = content.GetServersForSteamPipe(_cellId, 20);
        var keyResponse = await apps.GetDepotDecryptionKey(depotId, appId).ToTask().WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);

        if (keyResponse.Result != EResult.OK || keyResponse.DepotKey.Length != 32)
        {
            if (keyResponse.Result is EResult.AccessDenied or EResult.InsufficientPrivilege)
            {
                throw new WorkshopException(
                    _isAnonymous ? WorkshopErrorKind.RequiresLogin : WorkshopErrorKind.GameNotOwned,
                    _isAnonymous
                        ? $"App {appId} (depot {depotId}) requires a Steam account login that owns the game."
                        : $"Signed-in account does not appear to own app {appId} (depot {depotId} key denied: EResult.{keyResponse.Result}).",
                    steamResultCode: (int)keyResponse.Result,
                    appId: appId);
            }
            throw WorkshopException.FromSteamResult(keyResponse.Result, $"Depot key lookup (app {appId}, depot {depotId})", appId: appId, isAnonymous: _isAnonymous);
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

        return new DepotContext(
            appId,
            depotId,
            keyResponse.DepotKey,
            pool,
            new ServerAccess(host => content.GetCDNAuthToken(appId, depotId, host)));
    }

    private async Task<DepotManifest> LoadManifestAsync(
        DepotContext depot,
        SessionLease session,
        ulong manifestGid,
        CdnPool pool,
        ulong publishedFileId,
        CancellationToken ct)
    {
        if (session.Cache?.FindManifest(depot.DepotId, manifestGid) is { } hit)
            return hit;

        var content = _steamClient.GetHandler<SteamContent>()!;
        var requestCode = await content.GetManifestRequestCode(depot.DepotId, depot.AppId, manifestGid)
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

    private SessionLease AcquireSessionOrThrow()
    {
        lock (_sessionSync)
        {
            if (_activeSession != null && _activeSession.TryAcquire())
                return new SessionLease(_activeSession);
        }
        throw new WorkshopException(
            _isAnonymous ? WorkshopErrorKind.NetworkError : WorkshopErrorKind.RequiresLogin,
            _isAnonymous
                ? "Steam session ended before the CDN transfer could begin. Please retry."
                : "Your Steam session ended before the transfer could begin. Please sign in again.");
    }

    internal void HandleConnected()
    {
        lock (_sessionSync)
        {
            if (_phase != ConnectionPhase.Connecting ||
                Volatile.Read(ref _pendingConnectGen) != Volatile.Read(ref _sessionGeneration))
                return;
            _expectingDisconnect = false;
            _isConnected = true;
            _phase = ConnectionPhase.ConnectedAwaitingAuth;
            _connectedTcs?.TrySetResult();
        }
    }

    internal void HandleDisconnected(bool userInitiated)
    {
        if (userInitiated)
            return;

        lock (_sessionSync)
        {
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

    internal void HandleLoggedOff(EResult result)
    {
        CredentialRecord? activeCreds = null;
        lock (_sessionSync)
        {
            // Ignore queued LoggedOff callbacks from retired sessions while disconnected,
            // connecting, or waiting on interactive QR/Guard approval before LogOn* is sent.
            if (_expectingDisconnect || _phase is not (ConnectionPhase.LoggedOn or ConnectionPhase.LoggingOn))
                return;
            _isLoggedIn = false;
            _phase = _isConnected ? ConnectionPhase.ConnectedAwaitingAuth : ConnectionPhase.Disconnected;
            activeCreds = _activeSavedCredentials;
            _activeSavedCredentials = null;
            if (!_isAnonymous)
                _authenticatedSessionLost = true;
            _logOnAttempt?.Tcs.TrySetException(WorkshopException.FromSteamResult(result, "Steam session ended"));
        }

        if (activeCreds != null)
        {
            try { _authService.RejectSavedIfDefinitive(activeCreds, result); }
            catch { }
        }
    }

    internal void HandleLoggedOn(EResult result, uint cellId)
    {
        LogOnAttempt? attempt;
        lock (_sessionSync)
        {
            if (_phase != ConnectionPhase.LoggingOn || _logOnAttempt == null)
                return;
            attempt = _logOnAttempt;
            _logOnAttempt = null;
            if (result == EResult.OK)
            {
                _cellId = cellId;
                attempt.Tcs.TrySetResult(cellId);
                return;
            }
        }

        if (attempt.SavedAuth is { IsSavedToken: true } saved)
        {
            try { _authService.RejectSavedIfDefinitive(saved.Credentials, result); }
            catch { /* Keep reporting auth error cleanly. */ }
        }

        attempt.Tcs.TrySetException(WorkshopException.FromSteamResult(result, "Steam sign-in"));
    }

    internal void EnsureLoggingOnOrThrow(long expectedGeneration)
    {
        lock (_sessionSync)
        {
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
        SessionHandle nextSession)
    {
        var committed = false;
        try
        {
            lock (_sessionSync)
            {
                if (!_isConnected || _phase != ConnectionPhase.LoggingOn || _sessionGeneration != expectedGeneration)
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
                _activeSavedCredentials = isAccount ? credentials : null;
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

    private async Task EnsureLoggedInAsync(CancellationToken ct)
    {
        lock (_sessionSync)
        {
            if (_isLoggedIn && _isConnected && _activeSession != null)
                return;
        }

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool isAuthenticated;
            string? expectedAccount;
            lock (_sessionSync)
            {
                // Re-check after acquiring lock so concurrent callers share one connection.
                if (_isLoggedIn && _isConnected && _activeSession != null)
                    return;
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
                    await ConnectAndLoginLockedAsync(SteamLoginMode.SavedToken, null, null, null, remember: true, ct).ConfigureAwait(false);
                    return;
                }

                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    "Your signed-in Steam session was disconnected. Please sign in again instead of falling back to anonymous access.");
            }

            await ConnectAndLoginLockedAsync(SteamLoginMode.Anonymous, null, null, null, remember: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task ConnectAndLoginAsync(
        SteamLoginMode mode,
        string? username,
        string? password,
        ILoginPrompt? prompt,
        bool remember,
        CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ConnectAndLoginLockedAsync(mode, username, password, prompt, remember, ct).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    internal const int MaxCmConnectAttempts = 4;

    internal static bool IsRetryableCmDisconnect(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is WorkshopException { Kind: WorkshopErrorKind.NetworkError };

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
                // Transient immediate CM disconnect: retry on another endpoint.
            }
        }
    }

    private async Task<long> ConnectCmWithRetryLockedAsync(CancellationToken ct)
    {
        var hadPriorConnection = LogOffAndDisconnectLocked();
        StartCallbackPump();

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
                if (!preparedDirectory)
                {
                    usedCachedDirectory = await _directoryCache.PrepareAsync(_steamConfig, token).ConfigureAwait(false);
                    preparedDirectory = true;
                }
                else if (attempt == 1 && usedCachedDirectory)
                {
                    // Refresh a potentially stale steam-cm-v1.bin once across the retry sequence.
                    usedCachedDirectory = false;
                    await _directoryCache.PrepareAsync(_steamConfig, token).ConfigureAwait(false);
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

                var generation = Interlocked.Increment(ref _sessionGeneration);
                Interlocked.Exchange(ref _pendingConnectGen, generation);

                TaskCompletionSource connectedTcs;
                lock (_sessionSync)
                {
                    _connectedTcs = connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _phase = ConnectionPhase.Connecting;
                    // Suppress stale non-user-initiated disconnects while a prior connection is still draining.
                    // Immediate disconnect retry covers initial connects (hadPriorConnection == false) and
                    // subsequent attempts after HandleDisconnected(false) clears _expectingDisconnect.
                    _expectingDisconnect = hadPriorConnection;
                }

                try
                {
                    _steamClient.Connect(candidate);
                    await connectedTcs.Task.WaitAsync(_options.RequestTimeout, token).ConfigureAwait(false);
                    winningGeneration = generation;
                }
                catch (Exception ex)
                {
                    bool wasConnected;
                    lock (_sessionSync)
                    {
                        wasConnected = _isConnected;
                        _isConnected = false;
                        _phase = ConnectionPhase.Disconnected;
                        _connectedTcs = null;
                        _expectingDisconnect = false;
                    }

                    if (IsRetryableCmDisconnect(ex, token))
                    {
                        lastError = ex;
                        _directoryCache.Invalidate();
                        if (wasConnected || !connectedTcs.Task.IsFaulted)
                        {
                            try { _steamClient.Disconnect(); } catch { }
                        }
                        hadPriorConnection = wasConnected;
                        if (endpoints.Length > 0 &&
                            endpoints.All(e => (e.ProtocolTypes & _steamConfig.ProtocolTypes) == 0 || triedKeys.Contains(CmServerKey(e))) &&
                            !(attempt == 0 && usedCachedDirectory))
                        {
                            exhaustedCandidates = true;
                        }
                        throw;
                    }

                    if (ex is TimeoutException && !token.IsCancellationRequested)
                        _directoryCache.Invalidate();

                    try { _steamClient.Disconnect(); } catch { }
                    throw;
                }
            },
            attempt => TimeSpan.FromMilliseconds(150 * attempt),
            ct,
            _ => !exhaustedCandidates).ConfigureAwait(false);

        return winningGeneration;
    }

    private async Task ConnectAndLoginLockedAsync(
        SteamLoginMode mode,
        string? username,
        string? password,
        ILoginPrompt? prompt,
        bool remember,
        CancellationToken ct)
    {
        var generation = await ConnectCmWithRetryLockedAsync(ct).ConfigureAwait(false);

        SteamAuthService.PreparedLogOn? prepared = null;
        bool isAccount = mode != SteamLoginMode.Anonymous;

        switch (mode)
        {
            case SteamLoginMode.Anonymous:
                break;
            case SteamLoginMode.SavedToken:
                prepared = _authService.PrepareSavedLogin();
                break;
            case SteamLoginMode.QrCode:
                prepared = await _authService.PrepareQrLoginAsync(_steamClient, prompt!, remember, ct).ConfigureAwait(false);
                break;
            case SteamLoginMode.Credentials:
                prepared = await _authService.PrepareCredentialLoginAsync(_steamClient, username!, password!, prompt!, remember, ct).ConfigureAwait(false);
                break;
        }

        var attempt = new LogOnAttempt(
            generation,
            new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously),
            mode == SteamLoginMode.SavedToken ? prepared : null);

        lock (_sessionSync)
        {
            if (!_isConnected || _phase != ConnectionPhase.ConnectedAwaitingAuth)
                throw new WorkshopException(WorkshopErrorKind.NetworkError, "Disconnected from Steam before sign-in could start.");
            _logOnAttempt = attempt;
            _phase = ConnectionPhase.LoggingOn;
        }

        try
        {
            if (mode == SteamLoginMode.Anonymous)
                _steamClient.GetHandler<SteamUser>()!.LogOnAnonymous();
            else
                SteamAuthService.LogOnWithToken(_steamClient, prepared!);

            await attempt.Tcs.Task.WaitAsync(_options.RequestTimeout, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_sessionSync)
            {
                if (ReferenceEquals(_logOnAttempt, attempt))
                    _logOnAttempt = null;
            }
        }

        EnsureLoggingOnOrThrow(generation);
        prepared?.DeferredSave?.Invoke();
        EnsureLoggingOnOrThrow(generation);

        var nextSession = new SessionHandle(new Client(_steamClient), PublicCache.ForSession(isAuthenticated: isAccount, _options));
        CommitSessionOrThrow(
            generation,
            isAccount,
            isAccount ? prepared!.Credentials : null,
            _steamClient.SteamID?.ConvertToUInt64() ?? 0,
            nextSession);
    }

    private void StartCallbackPump()
    {
        if (_callbackPump != null) return;
        var token = _lifetimeCts.Token;
        _callbackPump = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await _callbacks.RunWaitCallbackAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, token);
    }

    private bool LogOffAndDisconnectLocked()
    {
        bool shouldLogOff;
        bool shouldDisconnect;
        SessionHandle? retiredSession;
        lock (_sessionSync)
        {
            _expectingDisconnect = true;
            shouldLogOff = !_isAnonymous && _isLoggedIn;
            shouldDisconnect = _isConnected;
            _isLoggedIn = false;
            _isConnected = false;
            _phase = ConnectionPhase.Disconnected;
            _connectedTcs = null;
            _logOnAttempt = null;
            _activeSavedCredentials = null;
            retiredSession = _activeSession;
            _activeSession = null;
        }

        _depotCache.Clear();
        _workshopDepotIds.Clear();

        if (shouldLogOff)
        {
            try { _steamClient.GetHandler<SteamUser>()?.LogOff(); }
            catch { }
        }
        if (shouldDisconnect)
        {
            try { _steamClient.Disconnect(); }
            catch { }
        }

        // Release only the session owner's reference; in-flight downloads finish before CdnClient.Dispose runs.
        retiredSession?.Release();
        return shouldDisconnect;
    }

    private PublishedFile CreatePublishedFileService() =>
        _steamClient.GetHandler<SteamUnifiedMessages>()!.CreateService<PublishedFile>();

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

    private void EnsureItemAccessible(WorkshopItemDetails details)
    {
        if ((EResult)details.ResultCode != EResult.OK)
            throw WorkshopException.FromSteamResult((EResult)details.ResultCode, "Workshop item lookup", details.PublishedFileId, isAnonymous: _isAnonymous);
        if (details.Banned)
            throw new WorkshopException(WorkshopErrorKind.AccessDenied, $"Workshop item {details.PublishedFileId} is banned/removed by Steam.", publishedFileId: details.PublishedFileId);
        if (details.Visibility != WorkshopVisibility.Public && _isAnonymous)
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await LogoutAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { }
        _lifetimeCts.Cancel();
        if (_callbackPump != null)
        {
            try { await _callbackPump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }
        _lifetimeCts.Dispose();
        _legacyHttp.Dispose();
        _connectLock.Dispose();
    }
}
