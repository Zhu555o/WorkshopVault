using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Mobile.Core.Auth;
using WorkshopVault.Mobile.Core.Services;

namespace WorkshopVault.Mobile.Core.ViewModels;

/// <summary>
/// Async ViewModel backing mobile Settings, Storage Info, Embedded Licenses, and About sections.
/// </summary>
public sealed class MobileSettingsViewModel : MobileObservable
{
    public const string RepositoryName = "Zhu555o/WorkshopVault";
    public const string RepositoryUrl = "https://github.com/Zhu555o/WorkshopVault";
    public const string AppDescription = "独立 Steam 创意工坊历史版本浏览、差异对比与高速下载工具 — .NET 10 MAUI Material Design 3 / SteamKit2";

    private readonly SettingsStore _store;
    private readonly IWorkshopBackend _backend;
    private readonly IMobileUiServices _ui;
    private AppSettings _original;

    private string _outputDirectory;
    private string _folderTemplate;
    private int _concurrentDownloads;
    private double _maxDownloadGb;
    private int _maxFileCount;
    private string _proxyUrl;
    private string _basisDirectory;
    private bool _writeMetadataSidecar;
    private bool _preserveTimestamps;
    private bool _autoLoginWithSavedAccount;
    private string? _validationError;
    private string _statusMessage = "";
    private string _cacheStatusText = "";
    private int _selectedSectionIndex;

    public MobileSettingsViewModel(
        SettingsStore store,
        IWorkshopBackend backend,
        AppSettings current,
        IMobileUiServices ui)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _original = (current ?? throw new ArgumentNullException(nameof(current))).Clone().Normalize();

        _outputDirectory = string.IsNullOrWhiteSpace(_original.OutputDirectory)
            ? _ui.GetDefaultPrivateDownloadDirectory()
            : _original.OutputDirectory;
        _folderTemplate = _original.FolderTemplate;
        _concurrentDownloads = _original.ConcurrentDownloads;
        _maxDownloadGb = _original.MaxDownloadGb;
        _maxFileCount = _original.MaxFileCount;
        _proxyUrl = _original.ProxyUrl ?? "";
        _basisDirectory = _original.BasisDirectory ?? "";
        _writeMetadataSidecar = _original.WriteMetadataSidecar;
        _preserveTimestamps = _original.PreserveTimestamps;
        _autoLoginWithSavedAccount = _original.AutoLoginWithSavedAccount;

        SaveCommand = new MobileAsyncCommand(SaveAsync, onError: ex => ValidationError = "保存设置失败：" + ex.Message);
        ClearHistoryCacheCommand = new MobileRelayCommand(ClearHistoryCache);
        ResetOutputDirectoryCommand = new MobileRelayCommand(() => OutputDirectory = _ui.GetDefaultPrivateDownloadDirectory());
        OpenRepositoryUrlCommand = new MobileAsyncCommand(() => TryOpenExternalHttpsUrlAsync(RepositoryLink), onError: ex => ValidationError = ex.Message);
        CopyRepositoryUrlCommand = new MobileAsyncCommand(CopyRepositoryLinkAsync, onError: ex => ValidationError = ex.Message);
    }

    public event EventHandler<AppSettings>? SettingsSaved;

    public IReadOnlyList<string> TemplatePresets => AppSettings.TemplatePresets;
    public string SettingsFilePath => _store.FilePath;
    public string PlatformStorageNote => _ui.GetPlatformStorageNote();
    public string DefaultPrivateDownloadDirectory => _ui.GetDefaultPrivateDownloadDirectory();
    public string AppDataDirectory => _ui.GetDefaultAppDataDirectory();
    public string CredentialBackendName =>
        string.IsNullOrWhiteSpace(_backend.CredentialBackendName)
            ? AndroidKeystoreCredentialStore.DefaultBackendName
            : _backend.CredentialBackendName;

    public string LicensesSummary => LicenseTextProvider.Summary;
    public string FullLicensesText => LicenseTextProvider.Full();
    public string AppVersion => LicenseTextProvider.Version;
    public string RepositoryLabel => RepositoryName;
    public string RepositoryLink => RepositoryUrl;
    public string Description => AppDescription;

    public MobileAsyncCommand SaveCommand { get; }
    public MobileRelayCommand ClearHistoryCacheCommand { get; }
    public MobileRelayCommand ResetOutputDirectoryCommand { get; }
    public MobileAsyncCommand OpenRepositoryUrlCommand { get; }
    public MobileAsyncCommand CopyRepositoryUrlCommand { get; }

    public int SelectedSectionIndex
    {
        get => _selectedSectionIndex;
        set => SetProperty(ref _selectedSectionIndex, value);
    }

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value))
                OnPropertyChanged(nameof(TemplatePreview));
        }
    }

    public string FolderTemplate
    {
        get => _folderTemplate;
        set
        {
            if (SetProperty(ref _folderTemplate, value))
                OnPropertyChanged(nameof(TemplatePreview));
        }
    }

    public int ConcurrentDownloads
    {
        get => _concurrentDownloads;
        set => SetProperty(ref _concurrentDownloads, Math.Clamp(value, AppSettings.MinConcurrency, AppSettings.MaxConcurrency));
    }

    public double MaxDownloadGb
    {
        get => _maxDownloadGb;
        set => SetProperty(ref _maxDownloadGb, value);
    }

    public int MaxFileCount
    {
        get => _maxFileCount;
        set => SetProperty(ref _maxFileCount, value);
    }

    public string ProxyUrl
    {
        get => _proxyUrl;
        set => SetProperty(ref _proxyUrl, value);
    }

    public string BasisDirectory
    {
        get => _basisDirectory;
        set => SetProperty(ref _basisDirectory, value);
    }

    public bool WriteMetadataSidecar
    {
        get => _writeMetadataSidecar;
        set => SetProperty(ref _writeMetadataSidecar, value);
    }

    public bool PreserveTimestamps
    {
        get => _preserveTimestamps;
        set => SetProperty(ref _preserveTimestamps, value);
    }

    public bool AutoLoginWithSavedAccount
    {
        get => _autoLoginWithSavedAccount;
        set => SetProperty(ref _autoLoginWithSavedAccount, value);
    }

    public string? ValidationError
    {
        get => _validationError;
        private set
        {
            if (SetProperty(ref _validationError, value))
                OnPropertyChanged(nameof(HasValidationError));
        }
    }

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string CacheStatusText
    {
        get => _cacheStatusText;
        private set => SetProperty(ref _cacheStatusText, value);
    }

    public string TemplatePreview => OutputPathPlanner.Preview(
        string.IsNullOrWhiteSpace(OutputDirectory) ? _ui.GetDefaultPrivateDownloadDirectory() : OutputDirectory,
        FolderTemplate,
        2009463077,
        294100,
        1234567890123456789,
        "Harmony",
        new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero));

    public static bool TryValidateHttpsUrl(string? url, out Uri? uri, out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "链接地址为空。";
            return false;
        }

        if (url.Any(char.IsControl))
        {
            error = "链接地址包含无效控制字符。";
            return false;
        }

        var trimmed = url.Trim();
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "出于安全考虑，仅允许打开有效的 https:// 链接。";
            return false;
        }

        uri = parsed;
        error = null;
        return true;
    }

    public async Task<bool> TryOpenExternalHttpsUrlAsync(string? url)
    {
        if (!TryValidateHttpsUrl(url, out var uri, out var error) || uri == null)
        {
            ValidationError = error;
            return false;
        }

        ValidationError = null;
        try
        {
            var opened = await _ui.OpenExternalHttpsUrlAsync(uri.AbsoluteUri);
            if (!opened)
                ValidationError = "无法打开外部浏览器，请稍后重试或复制链接手动访问。";
            return opened;
        }
        catch (Exception ex)
        {
            ValidationError = "打开外部链接失败：" + ex.Message;
            return false;
        }
    }

    public async Task CopyRepositoryLinkAsync()
    {
        await _ui.CopyTextAsync(RepositoryLink);
        StatusMessage = $"已复制仓库链接：{RepositoryLink}";
    }

    public bool TrySave(out AppSettings? savedSettings)
    {
        savedSettings = null;
        var proxyErr = AppSettings.ValidateProxy(ProxyUrl);
        if (proxyErr != null)
        {
            ValidationError = proxyErr;
            return false;
        }
        if (MaxDownloadGb <= 0 || double.IsNaN(MaxDownloadGb) || double.IsInfinity(MaxDownloadGb))
        {
            ValidationError = "最大下载容量必须是正数（GB）。";
            return false;
        }
        if (MaxFileCount <= 0)
        {
            ValidationError = "最大文件数量必须是正整数。";
            return false;
        }

        ValidationError = null;
        var effectiveOut = string.IsNullOrWhiteSpace(OutputDirectory)
            ? _ui.GetDefaultPrivateDownloadDirectory()
            : OutputDirectory.Trim();

        var updated = new AppSettings
        {
            OutputDirectory = effectiveOut,
            FolderTemplate = FolderTemplate,
            ConcurrentDownloads = ConcurrentDownloads,
            MaxDownloadGb = MaxDownloadGb,
            MaxFileCount = MaxFileCount,
            ProxyUrl = ProxyUrl,
            BasisDirectory = BasisDirectory,
            WriteMetadataSidecar = WriteMetadataSidecar,
            PreserveTimestamps = PreserveTimestamps,
            AutoLoginWithSavedAccount = AutoLoginWithSavedAccount,
            DataDirectory = _original.DataDirectory,
            RecentQueries = [.. _original.RecentQueries]
        }.Normalize();

        try
        {
            _store.Save(updated);
            _original = updated.Clone();
            savedSettings = updated;
            StatusMessage = "设置已保存（代理更改将在下次重启后完全生效）";
            SettingsSaved?.Invoke(this, updated);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ValidationError = "保存设置失败：" + ex.Message;
            return false;
        }
    }

    public Task<bool> SaveAsync() => Task.FromResult(TrySave(out _));

    public void ClearHistoryCache()
    {
        var removed = _backend.ClearHistoryCache();
        CacheStatusText = removed > 0 ? $"已清理 {removed} 项历史缓存索引。" : "当前没有历史缓存文件。";
    }
}
