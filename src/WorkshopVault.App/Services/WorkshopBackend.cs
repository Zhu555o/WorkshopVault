using WorkshopVault.Core;
using WorkshopVault.Core.Auth;

namespace WorkshopVault.App.Services;

/// <summary>
/// Thin seam over <see cref="WorkshopVaultClient"/> so the CLI runner and GUI view models can be
/// exercised with synthetic fakes in tests (no Steam network access).
/// </summary>
public interface IWorkshopBackend : IAsyncDisposable
{
    WorkshopOptions Options { get; }
    SteamAuthStatus AuthStatus { get; }
    SteamAuthStatus SessionStatus { get; }
    string? CredentialBackendName { get; }

    bool HasSavedLogin();
    string? GetSavedAccountName();
    bool ForgetSavedLogin();

    Task ConnectAnonymousAsync(CancellationToken ct = default);
    Task LoginWithSavedAsync(CancellationToken ct = default);
    Task LoginWithQrAsync(ILoginPrompt prompt, bool remember, CancellationToken ct = default);
    /// <summary>Validate the configured store before reading a password when remembering a login.</summary>
    Task LoginWithPasswordPromptAsync(string username, Func<string> readPassword, ILoginPrompt prompt, bool remember, CancellationToken ct = default);
    Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember, CancellationToken ct = default);
    Task LogoutAsync(CancellationToken ct = default);

    Task<WorkshopItemDetails> GetDetailsAsync(ulong id, CancellationToken ct = default);
    Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(IReadOnlyCollection<ulong> ids, bool includeChildren = false, CancellationToken ct = default);
    Task<CollectionDetails> GetCollectionDetailsAsync(ulong collectionId, bool includeItemDetails = true, CancellationToken ct = default);

    Task<WorkshopHistoryPage> GetChangeHistoryPageAsync(ulong id, uint offset, uint count, CancellationToken ct = default);
    Task<WorkshopHistoryPage> GetFullChangeHistoryAsync(ulong id, bool forceRefresh, IProgress<(uint Fetched, uint Total)>? progress = null, CancellationToken ct = default);
    HistorySearchResult SearchCachedHistory(ulong id, HistorySearchQuery query);

    Task<ManifestDelta> CompareManifestsAsync(ulong id, ulong baseManifestId, ulong targetManifestId, uint? appIdOverride = null, int? maxPaths = null, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadResult>> DownloadBatchAsync(IReadOnlyCollection<DownloadRequest> requests, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default);
    Task<VerifyResult> VerifyRevisionAsync(ulong id, ulong manifestId, string folderPath, uint? appIdOverride = null, bool checkExtraFiles = true, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default);

    /// <summary>Deletes the cached history index of every item. Returns the number of removed indexes.</summary>
    int ClearHistoryCache();
}

/// <summary>Production backend that forwards to a real <see cref="WorkshopVaultClient"/>.</summary>
public sealed class WorkshopClientBackend(WorkshopVaultClient client) : IWorkshopBackend
{
    public WorkshopClientBackend(WorkshopOptions options) : this(WorkshopVaultClient.CreateDefault(options)) { }

    public WorkshopVaultClient Client { get; } = client;
    public WorkshopOptions Options => Client.Options;
    public SteamAuthStatus AuthStatus => Client.AuthStatus;
    public SteamAuthStatus SessionStatus => Client.SessionStatus;
    public string? CredentialBackendName => CredentialStoreFactory.GetBackendName(Client.AuthService.CredentialStore);

    public bool HasSavedLogin() => Client.HasSavedLogin();
    public string? GetSavedAccountName() => Client.GetSavedAccountName();
    public bool ForgetSavedLogin() => Client.ForgetSavedLogin();

    public Task ConnectAnonymousAsync(CancellationToken ct = default) => Client.ConnectAnonymousAsync(ct);
    public Task LoginWithSavedAsync(CancellationToken ct = default) => Client.LoginWithSavedAsync(ct);
    public Task LoginWithQrAsync(ILoginPrompt prompt, bool remember, CancellationToken ct = default) => Client.LoginWithQrAsync(prompt, remember, ct);
    public Task LoginWithPasswordPromptAsync(string username, Func<string> readPassword, ILoginPrompt prompt, bool remember, CancellationToken ct = default) =>
        Client.LoginWithPasswordPromptAsync(username, readPassword, prompt, remember, ct);
    public Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember, CancellationToken ct = default) =>
        Client.LoginWithCredentialsAsync(username, password, prompt, remember, ct);
    public Task LogoutAsync(CancellationToken ct = default) => Client.LogoutAsync(ct);

    public Task<WorkshopItemDetails> GetDetailsAsync(ulong id, CancellationToken ct = default) => Client.GetDetailsAsync(id, ct);
    public Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(IReadOnlyCollection<ulong> ids, bool includeChildren = false, CancellationToken ct = default) =>
        Client.GetDetailsBatchAsync(ids, includeChildren, ct);
    public Task<CollectionDetails> GetCollectionDetailsAsync(ulong collectionId, bool includeItemDetails = true, CancellationToken ct = default) =>
        Client.GetCollectionDetailsAsync(collectionId, includeItemDetails, ct);

    public Task<WorkshopHistoryPage> GetChangeHistoryPageAsync(ulong id, uint offset, uint count, CancellationToken ct = default) =>
        Client.GetChangeHistoryPageAsync(id, offset, count, ct);
    public Task<WorkshopHistoryPage> GetFullChangeHistoryAsync(ulong id, bool forceRefresh, IProgress<(uint Fetched, uint Total)>? progress = null, CancellationToken ct = default) =>
        Client.GetFullChangeHistoryAsync(id, forceRefresh, progress, ct);
    public HistorySearchResult SearchCachedHistory(ulong id, HistorySearchQuery query) => Client.SearchCachedHistory(id, query);

    public Task<ManifestDelta> CompareManifestsAsync(ulong id, ulong baseManifestId, ulong targetManifestId, uint? appIdOverride = null, int? maxPaths = null, CancellationToken ct = default) =>
        Client.CompareManifestsAsync(id, baseManifestId, targetManifestId, appIdOverride, maxPaths, ct);
    public Task<IReadOnlyList<DownloadResult>> DownloadBatchAsync(IReadOnlyCollection<DownloadRequest> requests, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) =>
        Client.DownloadBatchAsync(requests, progress, ct);
    public Task<VerifyResult> VerifyRevisionAsync(ulong id, ulong manifestId, string folderPath, uint? appIdOverride = null, bool checkExtraFiles = true, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) =>
        Client.VerifyRevisionAsync(id, manifestId, folderPath, appIdOverride, checkExtraFiles, progress, ct);

    public int ClearHistoryCache()
    {
        var dir = Path.Combine(Options.DataDirectory, "history");
        if (!Directory.Exists(dir)) return 0;
        var removed = 0;
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (ulong.TryParse(name, out var id) && Client.HistoryCache.Delete(id))
                removed++;
        }
        return removed;
    }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}
