using WorkshopVault.Mobile.Core.Storage;
using WorkshopVault.Mobile.Core.ViewModels;
using AndroidApp = Android.App.Application;
using AndroidEnv = Android.OS.Environment;

namespace WorkshopVault.Mobile.Platforms.Android;

/// <summary>
/// Android MAUI implementation of <see cref="IMobileUiServices"/>.
/// </summary>
public sealed class AndroidMobileUiServices : IMobileUiServices
{
    public void RunOnUiThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (MainThread.IsMainThread)
            action();
        else
            MainThread.BeginInvokeOnMainThread(action);
    }

    public Task ShowAlertAsync(string title, string message, string cancel = "确定") =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = ResolveActivePage();
            if (page != null)
                await page.DisplayAlertAsync(title, message, cancel);
        });

    public Task<bool> ConfirmAsync(string title, string message, string accept = "确定", string cancel = "取消") =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = ResolveActivePage();
            return page != null && await page.DisplayAlertAsync(title, message, accept, cancel);
        });

    public Task<string?> PromptAsync(string title, string message, string? placeholder = null, bool isPassword = false) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = ResolveActivePage();
            if (page == null)
                return null;

            return await page.DisplayPromptAsync(
                title,
                message,
                accept: "确定",
                cancel: "取消",
                placeholder: placeholder,
                keyboard: Keyboard.Text);
        });

    public Task CopyTextAsync(string text) =>
        MainThread.InvokeOnMainThreadAsync(() => Clipboard.Default.SetTextAsync(text ?? string.Empty));

    public async Task<bool> OpenExternalHttpsUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(char.IsControl))
            return false;

        var trimmed = url.Trim();
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() => Launcher.Default.OpenAsync(uri));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<ISafDocumentTree?> PickExportFolderAsync(CancellationToken ct = default)
    {
        var treeUri = await SafPickerBridge.PickTreeUriAsync(ct).ConfigureAwait(false);
        if (treeUri == null)
            return null;

        return AndroidSafDocumentTree.FromTreeUri(AndroidApp.Context, treeUri);
    }

    public string GetDefaultPrivateDownloadDirectory()
    {
        var downloadsDir = AndroidApp.Context.GetExternalFilesDir(AndroidEnv.DirectoryDownloads)?.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(downloadsDir))
            return Path.Combine(downloadsDir, "WorkshopVault");

        return Path.Combine(GetDefaultAppDataDirectory(), "downloads");
    }

    public string GetDefaultAppDataDirectory()
    {
        var filesDir = AndroidApp.Context.FilesDir?.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(filesDir))
            return Path.Combine(filesDir, "WorkshopVault");

        return Path.Combine(FileSystem.AppDataDirectory, "WorkshopVault");
    }

    public string GetPlatformStorageNote() =>
        "Android 11+ 分区存储模式：下载任务先落盘至应用私有目录（支持断点续传、增量 Chunk 复用与 SHA-1 校验，无需存储权限）；完成后可在「队列」页点击「导出到共享目录 (SAF)」通过系统目录选择器导出至 Download 或 SD 卡。";

    private static Page? ResolveActivePage()
    {
        if (Shell.Current != null)
            return Shell.Current;

        var windows = Application.Current?.Windows;
        if (windows != null && windows.Count > 0)
            return windows[0].Page;

        return null;
    }
}
