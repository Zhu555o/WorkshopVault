using WorkshopVault.Mobile.Core.Storage;

namespace WorkshopVault.Mobile.Core.ViewModels;

/// <summary>
/// Async-first UI and platform services injected into mobile ViewModels so all presentation logic
/// runs and tests cleanly on pure <c>net10.0</c> without MAUI or Android runtime dependencies.
/// </summary>
public interface IMobileUiServices
{
    void RunOnUiThread(Action action);
    Task ShowAlertAsync(string title, string message, string cancel = "确定");
    Task<bool> ConfirmAsync(string title, string message, string accept = "确定", string cancel = "取消");
    Task<string?> PromptAsync(string title, string message, string? placeholder = null, bool isPassword = false);
    Task CopyTextAsync(string text);
    Task<bool> OpenExternalHttpsUrlAsync(string url);
    Task<ISafDocumentTree?> PickExportFolderAsync(CancellationToken ct = default);
    string GetDefaultPrivateDownloadDirectory();
    string GetDefaultAppDataDirectory();
    string GetPlatformStorageNote();
}
