using WorkshopVault.App.Services;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Mobile.Core.Auth;

namespace WorkshopVault.Mobile.Core.ViewModels;

/// <summary>
/// Async ViewModel backing the mobile Steam login page (QR code + Password/Steam Guard + Logout).
/// </summary>
public sealed class MobileLoginViewModel : MobileObservable, ILoginPrompt
{
    private readonly IWorkshopBackend _backend;
    private readonly IMobileUiServices _ui;
    private CancellationTokenSource? _activeCts;

    private bool _isQrMode = true;
    private string _username = "";
    private string _password = "";
    private bool _rememberMe = true;
    private bool _isBusy;
    private bool _isAccountLoggedIn;
    private string _currentAccountText = "当前为匿名模式";
    private byte[]? _qrPngBytes;
    private string _statusText = "点击“生成二维码”开始使用 Steam 手机 App 扫码登录";
    private string? _errorText;
    private bool _loginSucceeded;

    public MobileLoginViewModel(IWorkshopBackend backend, IMobileUiServices ui)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));

        StartQrLoginCommand = new MobileAsyncCommand(StartQrLoginAsync, () => !IsBusy, ex => SetError("扫码登录失败", ex));
        StartCredentialLoginCommand = new MobileAsyncCommand(StartCredentialLoginAsync, () => !IsBusy, ex => SetError("账密登录失败", ex));
        LogoutCommand = new MobileAsyncCommand(LogoutAsync, () => !IsBusy, ex => SetError("退出登录失败", ex));
        CancelActiveCommand = new MobileRelayCommand(CancelActive, () => IsBusy);
        SelectQrModeCommand = new MobileRelayCommand(() => SwitchMode(isQr: true));
        SelectCredentialModeCommand = new MobileRelayCommand(() => SwitchMode(isQr: false));

        RefreshAuthState();
    }

    public event EventHandler? AuthStateChanged;

    public string CredentialBackendName =>
        string.IsNullOrWhiteSpace(_backend.CredentialBackendName)
            ? AndroidKeystoreCredentialStore.DefaultBackendName
            : _backend.CredentialBackendName;

    public string RememberLabel => $"记住登录（{CredentialBackendName}）";

    public bool IsQrMode
    {
        get => _isQrMode;
        set
        {
            if (!SetProperty(ref _isQrMode, value))
                return;
            OnPropertyChanged(nameof(IsCredentialMode));
        }
    }

    public bool IsCredentialMode
    {
        get => !_isQrMode;
        set => IsQrMode = !value;
    }

    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    public bool RememberMe
    {
        get => _rememberMe;
        set => SetProperty(ref _rememberMe, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;
            StartQrLoginCommand.RaiseCanExecuteChanged();
            StartCredentialLoginCommand.RaiseCanExecuteChanged();
            LogoutCommand.RaiseCanExecuteChanged();
            CancelActiveCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsAccountLoggedIn
    {
        get => _isAccountLoggedIn;
        private set
        {
            if (!SetProperty(ref _isAccountLoggedIn, value))
                return;
            OnPropertyChanged(nameof(LogoutActionText));
            LogoutCommand.RaiseCanExecuteChanged();
        }
    }

    public string LogoutActionText => IsAccountLoggedIn ? "退出登录" : "清除已保存凭据";

    public string CurrentAccountText
    {
        get => _currentAccountText;
        private set => SetProperty(ref _currentAccountText, value);
    }

    public byte[]? QrPngBytes
    {
        get => _qrPngBytes;
        private set
        {
            if (SetProperty(ref _qrPngBytes, value))
                OnPropertyChanged(nameof(HasQrImage));
        }
    }

    public bool HasQrImage => _qrPngBytes is { Length: > 0 };

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public bool LoginSucceeded
    {
        get => _loginSucceeded;
        private set => SetProperty(ref _loginSucceeded, value);
    }

    public MobileAsyncCommand StartQrLoginCommand { get; }
    public MobileAsyncCommand StartCredentialLoginCommand { get; }
    public MobileAsyncCommand LogoutCommand { get; }
    public MobileRelayCommand CancelActiveCommand { get; }
    public MobileRelayCommand SelectQrModeCommand { get; }
    public MobileRelayCommand SelectCredentialModeCommand { get; }

    public void SwitchMode(bool isQr)
    {
        if (IsBusy)
            CancelActive();
        IsQrMode = isQr;
        ErrorText = null;
        StatusText = isQr
            ? "点击“生成二维码”开始使用 Steam 手机 App 扫码登录"
            : "输入 Steam 账号和密码（仅直连 Steam 服务器，绝不保存明文密码）";
    }

    public void RefreshAuthState()
    {
        var st = _backend.AuthStatus;
        if (st.IsLoggedIn && !st.IsAnonymous)
        {
            IsAccountLoggedIn = true;
            CurrentAccountText = $"当前已登录：{st.AccountName ?? "Steam 账号"}";
        }
        else if (st.HasSavedLogin)
        {
            IsAccountLoggedIn = false;
            CurrentAccountText = $"匿名模式（已保存凭据：{st.SavedAccountName ?? "Steam 账号"}）";
        }
        else
        {
            IsAccountLoggedIn = false;
            CurrentAccountText = "当前为匿名模式";
        }

        OnPropertyChanged(nameof(CredentialBackendName));
        OnPropertyChanged(nameof(RememberLabel));
        OnPropertyChanged(nameof(LogoutActionText));
        LogoutCommand.RaiseCanExecuteChanged();
    }

    public async Task StartQrLoginAsync()
    {
        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        ErrorText = null;
        LoginSucceeded = false;
        QrPngBytes = null;
        StatusText = "正在向 Steam 请求登录二维码…";
        try
        {
            await _backend.LoginWithQrAsync(this, RememberMe, cts.Token);
            StatusText = $"登录成功：{_backend.AuthStatus.AccountName}";
            LoginSucceeded = true;
            RefreshAuthState();
            AuthStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusText = "已取消扫码登录";
        }
        catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.AuthCancelled)
        {
            StatusText = "已取消扫码登录";
        }
        catch (Exception ex)
        {
            SetError("扫码登录失败", ex);
        }
        finally
        {
            IsBusy = false;
            if (ReferenceEquals(_activeCts, cts))
                _activeCts = null;
            cts.Dispose();
        }
    }

    public async Task StartCredentialLoginAsync()
    {
        var username = Username.Trim();
        var password = Password;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            ErrorText = "请输入 Steam 用户名和密码。";
            StatusText = ErrorText;
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        IsBusy = true;
        ErrorText = null;
        LoginSucceeded = false;
        StatusText = "正在验证账号密码…";
        try
        {
            await _backend.LoginWithCredentialsAsync(username, password, this, RememberMe, cts.Token);
            StatusText = $"登录成功：{_backend.AuthStatus.AccountName}";
            LoginSucceeded = true;
            RefreshAuthState();
            AuthStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusText = "已取消登录";
        }
        catch (WorkshopException ex) when (ex.Kind == WorkshopErrorKind.AuthCancelled)
        {
            StatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            SetError("登录失败", ex);
        }
        finally
        {
            Password = "";
            IsBusy = false;
            if (ReferenceEquals(_activeCts, cts))
                _activeCts = null;
            cts.Dispose();
        }
    }

    public async Task LogoutAsync()
    {
        var wasLoggedIn = IsAccountLoggedIn;
        var confirmed = await _ui.ConfirmAsync(
            wasLoggedIn ? "退出 Steam 账号" : "清除已保存凭据",
            wasLoggedIn
                ? $"是否清除本机保存的登录凭据（{CredentialBackendName}）并切换回匿名模式？"
                : $"是否清除本机保存或已损坏的登录凭据（{CredentialBackendName}）？",
            wasLoggedIn ? "退出并清除" : "确认清除",
            "取消");
        if (!confirmed)
            return;

        CancelActive();
        IsBusy = true;
        ErrorText = null;
        try
        {
            _backend.ForgetSavedLogin();
            await _backend.LogoutAsync();
            QrPngBytes = null;
            LoginSucceeded = false;
            StatusText = wasLoggedIn
                ? $"已退出 Steam 登录并清除本机凭据（{CredentialBackendName}）"
                : $"已清除本机保存的登录凭据（{CredentialBackendName}）";
            RefreshAuthState();
            AuthStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SetError("退出登录失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void CancelActive()
    {
        try { _activeCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    Task ILoginPrompt.OnQrCodeAsync(string challengeUrl, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var png = QrRenderer.RenderPng(challengeUrl, 8);
        _ui.RunOnUiThread(() =>
        {
            QrPngBytes = png;
            StatusText = "请使用 Steam 手机 App 扫描二维码并确认登录…";
        });
        return Task.CompletedTask;
    }

    Task ILoginPrompt.OnQrClosedAsync(CancellationToken ct) => Task.CompletedTask;

    async Task<string> ILoginPrompt.GetDeviceCodeAsync(bool previousCodeWasIncorrect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prompt = previousCodeWasIncorrect
            ? "验证码不正确，请重新输入 Steam 手机令牌（TOTP）5 位验证码："
            : "请输入 Steam 手机令牌（TOTP）5 位验证码：";
        return await PromptCodeAsync("Steam Guard 令牌", prompt, ct);
    }

    async Task<string> ILoginPrompt.GetEmailCodeAsync(string emailHint, bool previousCodeWasIncorrect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prompt = previousCodeWasIncorrect
            ? $"验证码不正确，请重新输入发送至 {emailHint} 的邮箱验证码："
            : $"请输入发送至 {emailHint} 的 Steam 邮箱验证码：";
        return await PromptCodeAsync("Steam Guard 邮箱验证", prompt, ct);
    }

    async Task<bool> ILoginPrompt.AcceptDeviceConfirmationAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var useApp = await _ui.ConfirmAsync(
            "Steam 手机确认",
            "是否直接在 Steam 手机 App 中批准本次登录？（选择“输入验证码”可改用 5 位动态码）",
            "App 确认",
            "输入验证码");
        if (useApp)
            _ui.RunOnUiThread(() => StatusText = "请在 Steam 手机 App 中批准本次登录确认请求…");
        return useApp;
    }

    private async Task<string> PromptCodeAsync(string title, string message, CancellationToken ct)
    {
        _ui.RunOnUiThread(() => StatusText = message);
        var input = await _ui.PromptAsync(title, message, placeholder: "5 位验证码", isPassword: false);
        ct.ThrowIfCancellationRequested();
        var code = input?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code))
            throw new WorkshopException(WorkshopErrorKind.AuthCancelled, "用户已取消 Steam Guard 验证。");
        return code;
    }

    private void SetError(string title, Exception ex)
    {
        ErrorText = $"{title}：{ex.Message}";
        StatusText = ErrorText;
    }
}
