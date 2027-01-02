using System.Diagnostics;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;

namespace WorkshopVault.App.ViewModels;

/// <summary>ViewModel backing the dual-tab Steam login modal (QR + Credentials / Steam Guard).</summary>
public sealed class LoginViewModel : ObservableObject, ILoginPrompt
{
    private readonly IWorkshopBackend _backend;
    private readonly IUiDispatcher _dispatcher;
    private CancellationTokenSource? _activeCts;
    private TaskCompletionSource<string>? _codeTcs;

    private string _username = "";
    private bool _remember = true;
    private bool _isBusy;
    private byte[]? _qrPngBytes;
    private string _qrStatusText = "点击“生成二维码”开始使用 Steam 手机 App 扫码登录";
    private string _credStatusText = "输入 Steam 账号和密码（仅直连 Steam 服务器，不会保存明文密码）";
    private bool _needsGuardCode;
    private string _guardPromptText = "";
    private string _guardCodeInput = "";
    private bool _loginSucceeded;

    public LoginViewModel(IWorkshopBackend backend, IUiDispatcher? dispatcher = null)
    {
        _backend = backend;
        _dispatcher = dispatcher ?? ImmediateDispatcher.Instance;
    }

    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    public bool Remember
    {
        get => _remember;
        set => SetProperty(ref _remember, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public byte[]? QrPngBytes
    {
        get => _qrPngBytes;
        private set => SetProperty(ref _qrPngBytes, value);
    }

    public string QrStatusText
    {
        get => _qrStatusText;
        private set => SetProperty(ref _qrStatusText, value);
    }

    public string CredStatusText
    {
        get => _credStatusText;
        private set => SetProperty(ref _credStatusText, value);
    }

    public bool NeedsGuardCode
    {
        get => _needsGuardCode;
        private set => SetProperty(ref _needsGuardCode, value);
    }

    public string GuardPromptText
    {
        get => _guardPromptText;
        private set => SetProperty(ref _guardPromptText, value);
    }

    public string GuardCodeInput
    {
        get => _guardCodeInput;
        set => SetProperty(ref _guardCodeInput, value);
    }

    public bool LoginSucceeded
    {
        get => _loginSucceeded;
        private set => SetProperty(ref _loginSucceeded, value);
    }

    public async Task StartQrLoginAsync()
    {
        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        QrPngBytes = null;
        QrStatusText = "正在向 Steam 请求登录二维码…";
        try
        {
            await _backend.LoginWithQrAsync(this, Remember, cts.Token);
            QrStatusText = $"登录成功：{_backend.AuthStatus.AccountName}";
            LoginSucceeded = true;
        }
        catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.AuthCancelled)
        {
            QrStatusText = "已取消扫码登录";
        }
        catch (Exception ex)
        {
            QrStatusText = "扫码登录失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            if (ReferenceEquals(_activeCts, cts)) _activeCts = null;
            cts.Dispose();
        }
    }

    public async Task StartCredentialLoginAsync(string password)
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(password))
        {
            CredStatusText = "请输入 Steam 用户名和密码。";
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        NeedsGuardCode = false;
        CredStatusText = "正在验证账号密码…";
        try
        {
            await _backend.LoginWithCredentialsAsync(Username.Trim(), password, this, Remember, cts.Token);
            CredStatusText = $"登录成功：{_backend.AuthStatus.AccountName}";
            LoginSucceeded = true;
        }
        catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.AuthCancelled)
        {
            CredStatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            CredStatusText = "登录失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            NeedsGuardCode = false;
            if (ReferenceEquals(_activeCts, cts)) _activeCts = null;
            cts.Dispose();
        }
    }

    public void SubmitGuardCode()
    {
        var code = GuardCodeInput.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code)) return;
        GuardCodeInput = "";
        NeedsGuardCode = false;
        _codeTcs?.TrySetResult(code);
    }

    public void CancelActive()
    {
        _codeTcs?.TrySetCanceled();
        _codeTcs = null;
        NeedsGuardCode = false;
        try { _activeCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    Task ILoginPrompt.OnQrCodeAsync(string challengeUrl, CancellationToken ct)
    {
        var png = QrRenderer.RenderPng(challengeUrl, 8);
        _dispatcher.Post(() =>
        {
            QrPngBytes = png;
            QrStatusText = "请使用 Steam 手机 App 扫描二维码并确认登录…";
        });
        return Task.CompletedTask;
    }

    Task ILoginPrompt.OnQrClosedAsync(CancellationToken ct) => Task.CompletedTask;

    Task<string> ILoginPrompt.GetDeviceCodeAsync(bool previousCodeWasIncorrect, CancellationToken ct) =>
        WaitForCodeAsync(previousCodeWasIncorrect
            ? "验证码不正确，请重新输入手机令牌 5 位验证码："
            : "请输入 Steam 手机令牌（TOTP）5 位验证码：", ct);

    Task<string> ILoginPrompt.GetEmailCodeAsync(string emailHint, bool previousCodeWasIncorrect, CancellationToken ct) =>
        WaitForCodeAsync(previousCodeWasIncorrect
            ? $"验证码不正确，请重新输入发送至 {emailHint} 的邮箱验证码："
            : $"请输入发送至 {emailHint} 的 Steam 邮箱验证码：", ct);

    Task<bool> ILoginPrompt.AcceptDeviceConfirmationAsync(CancellationToken ct)
    {
        _dispatcher.Post(() => CredStatusText = "请在 Steam 手机 App 中批准本次登录确认请求…");
        return Task.FromResult(true);
    }

    private async Task<string> WaitForCodeAsync(string prompt, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _codeTcs = tcs;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        _dispatcher.Post(() =>
        {
            GuardPromptText = prompt;
            CredStatusText = prompt;
            NeedsGuardCode = true;
        });
        return await tcs.Task;
    }
}

/// <summary>ViewModel backing the Settings modal (with live folder template preview & validation).</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly IWorkshopBackend _backend;
    private readonly AppSettings _original;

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
    private string _cacheStatusText = "";

    public SettingsViewModel(SettingsStore store, IWorkshopBackend backend, AppSettings current)
    {
        _store = store;
        _backend = backend;
        _original = current.Clone();
        _outputDirectory = current.OutputDirectory;
        _folderTemplate = current.FolderTemplate;
        _concurrentDownloads = current.ConcurrentDownloads;
        _maxDownloadGb = current.MaxDownloadGb;
        _maxFileCount = current.MaxFileCount;
        _proxyUrl = current.ProxyUrl ?? "";
        _basisDirectory = current.BasisDirectory ?? "";
        _writeMetadataSidecar = current.WriteMetadataSidecar;
        _preserveTimestamps = current.PreserveTimestamps;
        _autoLoginWithSavedAccount = current.AutoLoginWithSavedAccount;
    }

    public const string RepositoryName = "Zhu555o/WorkshopVault";
    public const string RepositoryUrl = "https://github.com/Zhu555o/WorkshopVault";
    public const string AppDescription = "Standalone Steam Workshop historical version browser, diff viewer, and downloader — WPF Material Design 3 GUI + CLI, .NET 10 / SteamKit2";

    public IReadOnlyList<string> TemplatePresets => AppSettings.TemplatePresets;
    public string SettingsFilePath => _store.FilePath;
    public string LicensesSummary => LicenseText.Summary;
    public string FullLicensesText => LicenseText.Full();
    public string AppVersion => LicenseText.Version;
    public string RepositoryLabel => RepositoryName;
    public string RepositoryLink => RepositoryUrl;
    public Uri RepositoryUri => new(RepositoryUrl);
    public string Description => AppDescription;

    internal bool TryCopyRepositoryLink(IUiServices ui, out string message)
    {
        var copied = ui.CopyText(RepositoryLink);
        message = copied ? $"已复制仓库链接：{RepositoryLink}" : "复制失败，请稍后重试或手动复制仓库链接。";
        return copied;
    }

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

    public static bool TryOpenExternalHttpsUrl(string? url, out string? error, Action<ProcessStartInfo>? starter = null)
    {
        if (!TryValidateHttpsUrl(url, out var uri, out error) || uri == null)
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            };
            if (starter != null) starter(psi);
            else
            {
                using var process = Process.Start(psi);
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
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
        private set => SetProperty(ref _validationError, value);
    }

    public string CacheStatusText
    {
        get => _cacheStatusText;
        private set => SetProperty(ref _cacheStatusText, value);
    }

    public string TemplatePreview => OutputPathPlanner.Preview(
        string.IsNullOrWhiteSpace(OutputDirectory) ? AppSettings.GetDefaultOutputDirectory() : OutputDirectory,
        FolderTemplate,
        2009463077,
        294100,
        1234567890123456789,
        "Harmony",
        new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero));

    public bool TrySave()
    {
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
        var updated = new AppSettings
        {
            OutputDirectory = OutputDirectory,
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
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ValidationError = "保存设置失败：" + ex.Message;
            return false;
        }
    }

    public void ClearHistoryCache()
    {
        var removed = _backend.ClearHistoryCache();
        CacheStatusText = removed > 0 ? $"已清理 {removed} 项历史缓存索引。" : "当前没有历史缓存文件。";
    }
}
