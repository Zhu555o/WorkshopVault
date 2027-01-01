using WorkshopVault.App.Services;
using WorkshopVault.App.ViewModels;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;

namespace WorkshopVault.App.Tests;

internal sealed class FakeWorkshopBackend : IWorkshopBackend
{
    public WorkshopOptions Options { get; set; } = new() { DataDirectory = Path.Combine(Path.GetTempPath(), "wv-test-" + Guid.NewGuid().ToString("N")) };
    public SteamAuthStatus SessionStatus { get; private set; } = new(false, true, null, 0, 0, false, null);
    public string? CredentialBackendName { get; set; }
    public ICredentialStore? CredentialStore { get; set; }
    public SteamAuthStatus? LoginResult { get; set; }
    public int AuthStatusReads { get; private set; }
    public SteamAuthStatus AuthStatus
    {
        get { AuthStatusReads++; return SessionStatus; }
        set => SessionStatus = value;
    }
    public bool SavedLogin { get; set; }
    public string? SavedAccount { get; set; }
    public int ClearedCacheCount { get; set; } = 3;
    public int ConnectAnonymousCalls { get; set; }
    public int LoginSavedCalls { get; set; }
    public int LoginQrCalls { get; set; }
    public int LoginCredCalls { get; set; }
    public int LogoutCalls { get; set; }
    public bool ForgetCalled { get; set; }

    public Dictionary<ulong, WorkshopItemDetails> Items { get; } = [];
    public Dictionary<ulong, CollectionDetails> Collections { get; } = [];
    public Dictionary<ulong, WorkshopHistoryPage> Histories { get; } = [];
    public ManifestDelta? NextDelta { get; set; }
    public VerifyResult? NextVerify { get; set; }
    public List<DownloadRequest> DownloadRequests { get; } = [];
    public Exception? NextError { get; set; }
    public Func<DownloadRequest, IProgress<DownloadProgress>?, CancellationToken, Task<DownloadResult>>? DownloadHandler { get; set; }
    public Func<CancellationToken, Task>? ConnectHandler { get; set; }

    public bool HasSavedLogin() => SavedLogin;
    public string? GetSavedAccountName() => SavedAccount;
    public bool ForgetSavedLogin() { ForgetCalled = true; var had = SavedLogin; SavedLogin = false; SavedAccount = null; return had; }

    public async Task ConnectAnonymousAsync(CancellationToken ct = default)
    {
        ConnectAnonymousCalls++;
        if (ConnectHandler != null) await ConnectHandler(ct);
        AuthStatus = AuthStatus with { IsLoggedIn = true, IsAnonymous = true, AccountName = null };
    }

    public Task LoginWithSavedAsync(CancellationToken ct = default)
    {
        LoginSavedCalls++;
        if (NextError != null) throw NextError;
        AuthStatus = new(true, false, SavedAccount ?? "saveduser", 76561198000000001, 1, true, SavedAccount ?? "saveduser");
        return Task.CompletedTask;
    }

    public async Task LoginWithQrAsync(ILoginPrompt prompt, bool remember, CancellationToken ct = default)
    {
        if (remember && CredentialStore != null) CredentialStoreFactory.VerifyRememberAvailable(CredentialStore);
        LoginQrCalls++;
        await prompt.OnQrCodeAsync("https://s.team/q/1/123456", ct);
        await prompt.OnQrClosedAsync(ct);
        AuthStatus = LoginResult ?? new(true, false, "qruser", 76561198000000002, 1, remember, remember ? "qruser" : null);
        if (remember) { SavedLogin = true; SavedAccount = "qruser"; }
    }

    public Task LoginWithPasswordPromptAsync(string username, Func<string> readPassword, ILoginPrompt prompt, bool remember, CancellationToken ct = default)
    {
        if (remember && CredentialStore != null) CredentialStoreFactory.VerifyRememberAvailable(CredentialStore);
        return LoginWithCredentialsAsync(username, readPassword(), prompt, remember, ct);
    }

    public async Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember, CancellationToken ct = default)
    {
        LoginCredCalls++;
        _ = await prompt.GetDeviceCodeAsync(false, ct);
        AuthStatus = LoginResult ?? new(true, false, username, 76561198000000003, 1, remember, remember ? username : null);
        if (remember) { SavedLogin = true; SavedAccount = username; }
    }

    public Task LogoutAsync(CancellationToken ct = default)
    {
        LogoutCalls++;
        AuthStatus = new(false, true, null, 0, 0, SavedLogin, SavedAccount);
        return Task.CompletedTask;
    }

    public Task<WorkshopItemDetails> GetDetailsAsync(ulong id, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        if (!Items.TryGetValue(id, out var d))
            throw new WorkshopException(WorkshopErrorKind.NotFound, $"Item {id} not found.", publishedFileId: id);
        return Task.FromResult(d);
    }

    public Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(IReadOnlyCollection<ulong> ids, bool includeChildren = false, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        var map = new Dictionary<ulong, WorkshopItemDetails>();
        foreach (var id in ids)
            if (Items.TryGetValue(id, out var d)) map[id] = d;
        return Task.FromResult<IReadOnlyDictionary<ulong, WorkshopItemDetails>>(map);
    }

    public Task<CollectionDetails> GetCollectionDetailsAsync(ulong collectionId, bool includeItemDetails = true, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        if (!Collections.TryGetValue(collectionId, out var col))
            throw new WorkshopException(WorkshopErrorKind.NotFound, $"Collection {collectionId} not found.", publishedFileId: collectionId);
        return Task.FromResult(col);
    }

    public Task<WorkshopHistoryPage> GetChangeHistoryPageAsync(ulong id, uint offset, uint count, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        if (!Histories.TryGetValue(id, out var page))
            throw new WorkshopException(WorkshopErrorKind.NotFound, $"History {id} not found.", publishedFileId: id);
        return Task.FromResult(HistoryCache.SlicePage(page, offset, count));
    }

    public Task<WorkshopHistoryPage> GetFullChangeHistoryAsync(ulong id, bool forceRefresh, IProgress<(uint Fetched, uint Total)>? progress = null, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        if (!Histories.TryGetValue(id, out var page))
            throw new WorkshopException(WorkshopErrorKind.NotFound, $"History {id} not found.", publishedFileId: id);
        progress?.Report(((uint)page.Rows.Count, page.Total));
        return Task.FromResult(page with { Indexed = true, FromCache = !forceRefresh });
    }

    public HistorySearchResult SearchCachedHistory(ulong id, HistorySearchQuery query)
    {
        var page = Histories[id];
        var filtered = HistoryCache.FilterRows(page.Rows, query);
        var slice = filtered.Skip(query.Offset).Take(query.Limit).ToArray();
        return new HistorySearchResult(id, filtered.Count, query.Offset, slice, page.FetchedAt, false);
    }

    public Task<ManifestDelta> CompareManifestsAsync(ulong id, ulong baseManifestId, ulong targetManifestId, uint? appIdOverride = null, int? maxPaths = null, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        return Task.FromResult(NextDelta ?? new ManifestDelta(id, baseManifestId, targetManifestId, 1, 1, 1, 4096, ["+ new.xml", "~ Assemblies/Mod.dll", "- old.txt"], false));
    }

    public async Task<IReadOnlyList<DownloadResult>> DownloadBatchAsync(IReadOnlyCollection<DownloadRequest> requests, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        var list = new List<DownloadResult>(requests.Count);
        foreach (var req in requests)
        {
            DownloadRequests.Add(req);
            if (DownloadHandler != null)
            {
                list.Add(await DownloadHandler(req, progress, ct));
                continue;
            }
            var manifest = req.ManifestId ?? (Items.TryGetValue(req.PublishedFileId, out var d) ? d.HContentFile : 999UL);
            progress?.Report(new DownloadProgress(req.PublishedFileId, "chunks", 512, 1024, 256, 0, 1, 2, 100, 0, 0, 10));
            progress?.Report(new DownloadProgress(req.PublishedFileId, "complete", 768, 1024, 256, 0, 2, 2, 200, 0, 0, 10));
            list.Add(new DownloadResult(req.PublishedFileId, 294100, 294100, manifest, Items.TryGetValue(req.PublishedFileId, out var item) ? item.Title : "Item", DateTimeOffset.UtcNow, Path.Combine(req.OutputDirectory, $"{req.PublishedFileId}-{manifest}"), null, 1024, 768, 256, 0, 2, 2, 200, 0, 0, 10, false));
        }
        return list;
    }

    public Task<VerifyResult> VerifyRevisionAsync(ulong id, ulong manifestId, string folderPath, uint? appIdOverride = null, bool checkExtraFiles = true, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (NextError != null) throw NextError;
        return Task.FromResult(NextVerify ?? new VerifyResult(id, manifestId, folderPath, 2, 1024, 1024, 0, 0, []));
    }

    public int ClearHistoryCache() => ClearedCacheCount;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static WorkshopItemDetails MakeItem(ulong id, string title = "Harmony", ulong manifest = 111222333444555666, uint appId = 294100) =>
        new(id, appId, appId, title, "[b]Bold[/b] desc", 76561198000000000, 123456,
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
            WorkshopVisibility.Public, false, 0, ["Mod"], [], "", manifest, "", "", 1);
}

internal sealed class FakeUiServices : IUiServices
{
    public string? NextFolder { get; set; }
    public string? NextSaveFile { get; set; }
    public bool ConfirmResult { get; set; } = true;
    public bool LoginDialogResult { get; set; } = true;
    public bool SettingsDialogResult { get; set; } = true;
    public List<string> Messages { get; } = [];
    public string? CopiedText { get; set; }
    public bool CopySucceeds { get; set; } = true;

    public string? PickFolder(string title, string? initialDirectory) => NextFolder;
    public string? PickSaveJsonFile(string defaultFileName) => NextSaveFile;
    public void OpenFolder(string path) { }
    public void OpenUrl(string url) { }
    public bool CopyText(string text)
    {
        if (!CopySucceeds) return false;
        CopiedText = text;
        return true;
    }
    public void ShowMessage(string title, string message, bool isError = false) => Messages.Add($"{title}: {message}");
    public bool Confirm(string title, string message) => ConfirmResult;
    public Task<bool> ShowLoginDialogAsync() => Task.FromResult(LoginDialogResult);
    public Task<bool> ShowSettingsDialogAsync() => Task.FromResult(SettingsDialogResult);
}
