using System.Collections.ObjectModel;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;
using WorkshopVault.Mobile.Core.Auth;
using WorkshopVault.Mobile.Core.Storage;

namespace WorkshopVault.Mobile.Core.ViewModels;

/// <summary>
/// Main async ViewModel backing the mobile WorkshopVault experience across
/// History, Compare, Collection, Queue (including SAF shared-folder export), Login, and Settings.
/// </summary>
public sealed class MobileMainViewModel : MobileObservable, IAsyncDisposable
{
    private readonly IWorkshopBackend _backend;
    private readonly SettingsStore _settingsStore;
    private readonly IMobileUiServices _ui;
    private readonly SafExportService _safExportService;
    private AppSettings _settings;
    private SemaphoreSlim _queueGate;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private int _disposed;

    private string _queryInput = "";
    private bool _isBusy;
    private string _statusMessage = "就绪 — 输入 Steam 创意工坊链接、物品 ID 或合集 ID 开始查询";
    private string? _errorBannerText;
    private string _outputDirectory;

    // Details & History
    private WorkshopItemDetails? _currentItem;
    private string _historySearchText = "";
    private MobileRevisionRow? _selectedRevision;
    private string _historySummaryText = "尚未加载历史版本";
    private List<MobileRevisionRow> _allRevisions = [];

    // Compare
    private string _diffBaseManifest = "";
    private string _diffTargetManifest = "";
    private string _diffFilterText = "";
    private string _diffSummaryText = "选择或输入两个 Manifest ID 后点击“开始对比”";
    private int _diffAddedCount;
    private int _diffModifiedCount;
    private int _diffRemovedCount;
    private string _diffEstimatedBytesText = "—";
    private bool _hasDiffResults;
    private List<MobileDiffFileRow> _allDiffRows = [];
    private bool _isDiffBusy;

    // Collection
    private CollectionDetails? _currentCollection;
    private string _collectionSummaryText = "输入合集链接或 ID 后加载合集条目";

    // Auth
    private bool _isAccountLoggedIn;
    private string _authBadgeText = "匿名模式";
    private string _authActionText = "登录";

    // Queue
    private int _activeDownloadCount;

    public MobileMainViewModel(
        IWorkshopBackend backend,
        SettingsStore settingsStore,
        AppSettings settings,
        IMobileUiServices ui,
        SafExportService? safExportService = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _safExportService = safExportService ?? new SafExportService();

        _settings = (settings ?? throw new ArgumentNullException(nameof(settings))).Clone().Normalize();
        if (string.IsNullOrWhiteSpace(settings.OutputDirectory))
            _settings.OutputDirectory = _ui.GetDefaultPrivateDownloadDirectory();

        _outputDirectory = _settings.OutputDirectory;
        _queueGate = new SemaphoreSlim(_settings.ConcurrentDownloads, _settings.ConcurrentDownloads);

        Revisions = [];
        AvailableManifestIds = [];
        RecentQueries = new ObservableCollection<string>(_settings.RecentQueries.Take(6));
        DiffRows = [];
        CollectionItems = [];
        DownloadQueue = [];

        Revisions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRevisions));
        CollectionItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCollectionItems));
        DownloadQueue.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(DownloadQueueCount));
            OnPropertyChanged(nameof(HasDownloadTasks));
        };

        Login = new MobileLoginViewModel(_backend, _ui);
        Login.AuthStateChanged += (_, _) => RefreshAuthDisplay();

        SettingsViewModel = new MobileSettingsViewModel(_settingsStore, _backend, _settings, _ui);
        SettingsViewModel.SettingsSaved += (_, updated) => ApplyUpdatedSettings(updated);

        QueryCommand = new MobileAsyncCommand(QueryAsync, () => !IsBusy, ex => HandleError("查询失败", ex));
        ClearQueryCommand = new MobileRelayCommand(() => QueryInput = "");
        DismissErrorBannerCommand = new MobileRelayCommand(() => ErrorBannerText = null);
        UseRecentQueryCommand = new MobileAsyncCommand(
            async p =>
            {
                if (p is string q && !string.IsNullOrWhiteSpace(q))
                {
                    QueryInput = q;
                    await QueryAsync();
                }
            },
            _ => !IsBusy,
            ex => HandleError("查询失败", ex));

        FetchAllHistoryCommand = new MobileAsyncCommand(() => LoadHistoryAsync(forceRefresh: false, full: true), () => HasCurrentItem, ex => HandleError("加载历史版本失败", ex));
        RefreshHistoryCommand = new MobileAsyncCommand(() => LoadHistoryAsync(forceRefresh: true, full: true), () => HasCurrentItem, ex => HandleError("刷新历史版本失败", ex));
        DownloadSelectedRevisionsCommand = new MobileAsyncCommand(EnqueueSelectedRevisionsAsync, () => HasCurrentItem, ex => HandleError("加入队列失败", ex));
        DownloadSingleRevisionCommand = new MobileAsyncCommand(
            p => EnqueueSingleRevisionAsync(p as MobileRevisionRow ?? _selectedRevision),
            p => HasCurrentItem && (p is MobileRevisionRow || _selectedRevision != null),
            ex => HandleError("加入队列失败", ex));
        DownloadLatestCommand = new MobileRelayCommand(EnqueueLatest, () => _currentItem?.IsLegacyUgc == true);
        CompareSelectedRevisionsCommand = new MobileAsyncCommand(CompareSelectedTwoAsync, () => HasCurrentItem, ex => HandleError("差异对比失败", ex));
        VerifyLocalDownloadCommand = new MobileAsyncCommand(
            p => VerifyRevisionAsync(p as MobileRevisionRow),
            _ => HasCurrentItem,
            ex => HandleError("校验失败", ex));

        CopyItemIdCommand = new MobileAsyncCommand(() => CopyIdAsync(_currentItem?.PublishedFileId, "物品 ID"), () => HasCurrentItem, ex => HandleError("复制失败", ex));
        CopyManifestCommand = new MobileAsyncCommand(() => CopyIdAsync(_currentItem?.HContentFile, "最新 Manifest ID"), () => _currentItem?.HasDepotManifest == true, ex => HandleError("复制失败", ex));
        CopySelectedManifestCommand = new MobileAsyncCommand(() => CopyIdAsync(_selectedRevision?.ManifestId, "所选版本 Manifest ID"), () => _selectedRevision?.HasManifest == true, ex => HandleError("复制失败", ex));
        OpenItemUrlCommand = new MobileAsyncCommand(OpenCurrentItemUrlAsync, () => HasCurrentItem, ex => HandleError("打开链接失败", ex));
        SelectAllRevisionsCommand = new MobileRelayCommand(() => { foreach (var r in Revisions) r.IsSelected = true; });
        ClearRevisionSelectionCommand = new MobileRelayCommand(() => { foreach (var r in _allRevisions) r.IsSelected = false; });

        RunDiffCommand = new MobileAsyncCommand(RunDiffAsync, () => HasCurrentItem || WorkshopUrlParser.TryParseId(_queryInput, out _), ex => HandleError("差异对比失败", ex));
        SwapDiffManifestsCommand = new MobileRelayCommand(() =>
        {
            var prev = DiffBaseManifest;
            DiffBaseManifest = DiffTargetManifest;
            DiffTargetManifest = prev;
        });

        LoadCollectionCommand = new MobileAsyncCommand(LoadCollectionFromInputAsync, onError: ex => HandleError("加载合集失败", ex));
        InspectCollectionItemCommand = new MobileAsyncCommand(
            async p =>
            {
                if (p is MobileCollectionItemRow row)
                    await InspectItemAsync(row.ItemId);
            },
            onError: ex => HandleError("查询失败", ex));
        EnqueueCollectionSelectedCommand = new MobileAsyncCommand(EnqueueSelectedCollectionItemsAsync, () => CollectionItems.Count > 0, ex => HandleError("加入队列失败", ex));
        SelectAllCollectionCommand = new MobileRelayCommand(() => { foreach (var c in CollectionItems) c.IsSelected = true; });
        UnselectAllCollectionCommand = new MobileRelayCommand(() => { foreach (var c in CollectionItems) c.IsSelected = false; });

        CancelDownloadCommand = new MobileRelayCommand(p => CancelTask(p as MobileDownloadTaskRow));
        RetryDownloadCommand = new MobileRelayCommand(p => RetryTask(p as MobileDownloadTaskRow));
        ClearCompletedDownloadsCommand = new MobileRelayCommand(ClearDoneTasks);
        ExportTaskCommand = new MobileAsyncCommand(
            p => ExportTaskAsync(p as MobileDownloadTaskRow),
            p => p is MobileDownloadTaskRow row && row.CanExport,
            ex => HandleError("导出失败", ex));

        RefreshAuthDisplay();
    }

    public IWorkshopBackend Backend => _backend;
    public AppSettings Settings => _settings;
    public MobileLoginViewModel Login { get; }
    public MobileSettingsViewModel SettingsViewModel { get; }

    public ObservableCollection<MobileRevisionRow> Revisions { get; }
    public ObservableCollection<string> AvailableManifestIds { get; }
    public ObservableCollection<string> RecentQueries { get; }
    public ObservableCollection<MobileDiffFileRow> DiffRows { get; }
    public ObservableCollection<MobileCollectionItemRow> CollectionItems { get; }
    public ObservableCollection<MobileDownloadTaskRow> DownloadQueue { get; }

    public bool HasRevisions => Revisions.Count > 0;
    public bool HasCollectionItems => CollectionItems.Count > 0;
    public int DownloadQueueCount => DownloadQueue.Count;
    public bool HasDownloadTasks => DownloadQueue.Count > 0;

    public MobileAsyncCommand QueryCommand { get; }
    public MobileRelayCommand ClearQueryCommand { get; }
    public MobileRelayCommand DismissErrorBannerCommand { get; }
    public MobileAsyncCommand UseRecentQueryCommand { get; }
    public MobileAsyncCommand FetchAllHistoryCommand { get; }
    public MobileAsyncCommand RefreshHistoryCommand { get; }
    public MobileAsyncCommand DownloadSelectedRevisionsCommand { get; }
    public MobileAsyncCommand DownloadSingleRevisionCommand { get; }
    public MobileRelayCommand DownloadLatestCommand { get; }
    public MobileAsyncCommand CompareSelectedRevisionsCommand { get; }
    public MobileAsyncCommand VerifyLocalDownloadCommand { get; }
    public MobileAsyncCommand CopyItemIdCommand { get; }
    public MobileAsyncCommand CopyManifestCommand { get; }
    public MobileAsyncCommand CopySelectedManifestCommand { get; }
    public MobileAsyncCommand OpenItemUrlCommand { get; }
    public MobileRelayCommand SelectAllRevisionsCommand { get; }
    public MobileRelayCommand ClearRevisionSelectionCommand { get; }
    public MobileAsyncCommand RunDiffCommand { get; }
    public MobileRelayCommand SwapDiffManifestsCommand { get; }
    public MobileAsyncCommand LoadCollectionCommand { get; }
    public MobileAsyncCommand InspectCollectionItemCommand { get; }
    public MobileAsyncCommand EnqueueCollectionSelectedCommand { get; }
    public MobileRelayCommand SelectAllCollectionCommand { get; }
    public MobileRelayCommand UnselectAllCollectionCommand { get; }
    public MobileRelayCommand CancelDownloadCommand { get; }
    public MobileRelayCommand RetryDownloadCommand { get; }
    public MobileRelayCommand ClearCompletedDownloadsCommand { get; }
    public MobileAsyncCommand ExportTaskCommand { get; }

    public string QueryInput
    {
        get => _queryInput;
        set
        {
            if (SetProperty(ref _queryInput, value))
                RunDiffCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;
            QueryCommand.RaiseCanExecuteChanged();
            UseRecentQueryCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string? ErrorBannerText
    {
        get => _errorBannerText;
        private set
        {
            if (SetProperty(ref _errorBannerText, value))
                OnPropertyChanged(nameof(HasErrorBanner));
        }
    }

    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBannerText);

    public string OutputDirectory
    {
        get => _outputDirectory;
        set => SetProperty(ref _outputDirectory, value);
    }

    public WorkshopItemDetails? CurrentItem
    {
        get => _currentItem;
        private set
        {
            if (!SetProperty(ref _currentItem, value))
                return;
            HasDiffResults = false;
            OnPropertyChanged(nameof(HasCurrentItem));
            OnPropertyChanged(nameof(IsLegacyUgc));
            OnPropertyChanged(nameof(ItemTitle));
            OnPropertyChanged(nameof(ItemAppIdText));
            OnPropertyChanged(nameof(ItemIdText));
            OnPropertyChanged(nameof(ItemManifestText));
            OnPropertyChanged(nameof(ItemSizeText));
            OnPropertyChanged(nameof(ItemUpdatedText));
            OnPropertyChanged(nameof(ItemVisibilityText));
            OnPropertyChanged(nameof(ItemHintText));
            RaiseItemCommandState();
        }
    }

    public bool HasCurrentItem => _currentItem != null;
    public bool IsLegacyUgc => _currentItem?.IsLegacyUgc == true;
    public string ItemTitle => _currentItem?.Title ?? "未选择创意工坊物品";
    public string ItemAppIdText => _currentItem?.ConsumerAppId.ToString() ?? "—";
    public string ItemIdText => _currentItem?.PublishedFileId.ToString() ?? "—";
    public string ItemManifestText => _currentItem == null ? "—" : Format.Manifest(_currentItem.HContentFile);
    public string ItemSizeText => _currentItem == null ? "—" : Format.Bytes(_currentItem.FileSize);
    public string ItemUpdatedText => _currentItem == null ? "—" : Format.Date(_currentItem.TimeUpdated);
    public string ItemVisibilityText => _currentItem == null ? "—" : Format.Visibility(_currentItem.Visibility);
    public string ItemHintText => _currentItem == null
        ? ""
        : _currentItem.Banned
            ? "该物品已被 Steam 封禁"
            : _currentItem.IsCollection
                ? $"合集，包含 {_currentItem.Children.Count} 个条目"
                : _currentItem.IsLegacyUgc
                    ? "旧版 UGC（不支持历史 Manifest 固定下载）"
                    : _currentItem.Visibility != WorkshopVisibility.Public
                        ? "非公开物品：需登录有权限且拥有对应游戏的 Steam 账号"
                        : "Depot 物品：支持历史 Manifest 回滚与差异对比";

    public string HistorySearchText
    {
        get => _historySearchText;
        set
        {
            if (SetProperty(ref _historySearchText, value))
                ApplyHistoryFilter();
        }
    }

    public MobileRevisionRow? SelectedRevision
    {
        get => _selectedRevision;
        set
        {
            if (!SetProperty(ref _selectedRevision, value))
                return;
            OnPropertyChanged(nameof(SelectedChangelogText));
            OnPropertyChanged(nameof(SelectedRevisionManifestText));
            DownloadSingleRevisionCommand.RaiseCanExecuteChanged();
            CopySelectedManifestCommand.RaiseCanExecuteChanged();
        }
    }

    public string SelectedRevisionManifestText => _selectedRevision == null ? "—" : _selectedRevision.ManifestText;

    public string SelectedChangelogText => _selectedRevision == null
        ? "点击任意版本查看完整更新说明（已自动去除 BBCode 标记）。"
        : string.IsNullOrWhiteSpace(_selectedRevision.PlainNotes)
            ? "（该版本没有填写更新说明）"
            : _selectedRevision.PlainNotes;

    public string HistorySummaryText
    {
        get => _historySummaryText;
        set => SetProperty(ref _historySummaryText, value);
    }

    public string DiffBaseManifest
    {
        get => _diffBaseManifest;
        set => SetProperty(ref _diffBaseManifest, value ?? string.Empty);
    }

    public string DiffTargetManifest
    {
        get => _diffTargetManifest;
        set => SetProperty(ref _diffTargetManifest, value ?? string.Empty);
    }

    public string DiffFilterText
    {
        get => _diffFilterText;
        set
        {
            if (SetProperty(ref _diffFilterText, value))
                ApplyDiffFilter();
        }
    }

    public string DiffSummaryText
    {
        get => _diffSummaryText;
        set => SetProperty(ref _diffSummaryText, value);
    }

    public int DiffAddedCount
    {
        get => _diffAddedCount;
        private set => SetProperty(ref _diffAddedCount, value);
    }

    public int DiffModifiedCount
    {
        get => _diffModifiedCount;
        private set => SetProperty(ref _diffModifiedCount, value);
    }

    public int DiffRemovedCount
    {
        get => _diffRemovedCount;
        private set => SetProperty(ref _diffRemovedCount, value);
    }

    public string DiffEstimatedBytesText
    {
        get => _diffEstimatedBytesText;
        private set => SetProperty(ref _diffEstimatedBytesText, value);
    }

    public bool HasDiffResults
    {
        get => _hasDiffResults;
        private set => SetProperty(ref _hasDiffResults, value);
    }

    public bool IsDiffBusy
    {
        get => _isDiffBusy;
        private set => SetProperty(ref _isDiffBusy, value);
    }

    public string CollectionSummaryText
    {
        get => _collectionSummaryText;
        set => SetProperty(ref _collectionSummaryText, value);
    }

    public bool IsAccountLoggedIn
    {
        get => _isAccountLoggedIn;
        private set => SetProperty(ref _isAccountLoggedIn, value);
    }

    public string AuthBadgeText
    {
        get => _authBadgeText;
        private set => SetProperty(ref _authBadgeText, value);
    }

    public string AuthActionText
    {
        get => _authActionText;
        private set => SetProperty(ref _authActionText, value);
    }

    public string CredentialBackendName =>
        string.IsNullOrWhiteSpace(_backend.CredentialBackendName)
            ? AndroidKeystoreCredentialStore.DefaultBackendName
            : _backend.CredentialBackendName;

    public int ActiveDownloadCount
    {
        get => _activeDownloadCount;
        private set
        {
            if (SetProperty(ref _activeDownloadCount, value))
                OnPropertyChanged(nameof(ActiveDownloadText));
        }
    }

    public string ActiveDownloadText => ActiveDownloadCount > 0 ? $"下载中：{ActiveDownloadCount}" : "队列空闲";

    public void RefreshAuthDisplay()
    {
        var st = _backend.AuthStatus;
        if (st.IsLoggedIn && !st.IsAnonymous)
        {
            IsAccountLoggedIn = true;
            AuthBadgeText = $"已登录：{st.AccountName ?? "Steam 账号"}";
            AuthActionText = "账号";
        }
        else if (st.HasSavedLogin)
        {
            IsAccountLoggedIn = false;
            AuthBadgeText = $"匿名（已保存：{st.SavedAccountName ?? "账号"}）";
            AuthActionText = "登录";
        }
        else
        {
            IsAccountLoggedIn = false;
            AuthBadgeText = "匿名模式";
            AuthActionText = "登录";
        }

        OnPropertyChanged(nameof(CredentialBackendName));
    }

    public void ApplyUpdatedSettings(AppSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        _settings = updated.Clone().Normalize();
        OutputDirectory = _settings.OutputDirectory;
        _queueGate = new SemaphoreSlim(_settings.ConcurrentDownloads, _settings.ConcurrentDownloads);
        StatusMessage = "设置已更新";
    }

    private async Task EnsureConnectedAsync()
    {
        if (_backend.AuthStatus.IsLoggedIn)
            return;

        await _connectGate.WaitAsync();
        try
        {
            var st = _backend.AuthStatus;
            if (st.IsLoggedIn)
                return;

            // Fail-Closed invariant: an authenticated session that disconnected MUST NOT
            // silently downgrade to anonymous mode.
            if (!st.IsAnonymous)
            {
                var expectedAccount = st.AccountName;
                var canUseSaved = _settings.AutoLoginWithSavedAccount &&
                                  st.HasSavedLogin &&
                                  (string.IsNullOrEmpty(expectedAccount) ||
                                   string.Equals(st.SavedAccountName, expectedAccount, StringComparison.OrdinalIgnoreCase));
                if (canUseSaved)
                {
                    await LoginWithSavedAccountAsync(expectedAccount);
                    _ui.RunOnUiThread(RefreshAuthDisplay);
                    return;
                }

                _ui.RunOnUiThread(RefreshAuthDisplay);
                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    "Steam 登录会话已断开，请重新登录后再继续（已阻止自动降级为匿名模式）。");
            }

            if (_settings.AutoLoginWithSavedAccount && st.HasSavedLogin)
            {
                try
                {
                    await _backend.LoginWithSavedAsync();
                    _ui.RunOnUiThread(RefreshAuthDisplay);
                    return;
                }
                catch (WorkshopException ex) when (ex.Kind is WorkshopErrorKind.AuthExpired or WorkshopErrorKind.AuthFailed or WorkshopErrorKind.RequiresLogin)
                {
                    var warning = $"已保存登录失效（{ex.Message}），已回退到匿名模式";
                    _ui.RunOnUiThread(() => StatusMessage = warning);
                }
            }

            await _backend.ConnectAnonymousAsync();
            _ui.RunOnUiThread(RefreshAuthDisplay);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task LoginWithSavedAccountAsync(string? expectedAccount)
    {
        if (_backend is WorkshopClientBackend realBackend)
        {
            await realBackend.Client.LoginWithSavedAsync(expectedAccount);
            return;
        }

        await _backend.LoginWithSavedAsync();
        if (!string.IsNullOrEmpty(expectedAccount))
        {
            var current = _backend.AuthStatus;
            if (current.IsAnonymous ||
                !string.Equals(current.AccountName, expectedAccount, StringComparison.OrdinalIgnoreCase))
            {
                try { await _backend.LogoutAsync(); }
                catch { }
                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    $"Steam 保存凭据所属账号（{current.AccountName ?? "匿名"}）与断线前账号（{expectedAccount}）不一致，请重新登录。");
            }
        }
    }

    public async Task QueryAsync()
    {
        ErrorBannerText = null;
        if (!WorkshopUrlParser.TryParse(_queryInput, out var parsed) || parsed == null)
        {
            StatusMessage = "无法解析创意工坊链接或数字 ID";
            ErrorBannerText = "请输入 Steam 创意工坊物品/合集 URL、数字 ID、steam:// 或 ws:<id>。";
            await _ui.ShowAlertAsync("输入无效", ErrorBannerText);
            return;
        }

        IsBusy = true;
        StatusMessage = $"正在查询 {parsed.Id}…";
        try
        {
            _settings.PushRecentQuery(_queryInput.Trim());
            SyncRecentQueries();
            try { _settingsStore.Save(_settings); }
            catch (Exception saveEx) { StatusMessage = $"警告：保存最近查询失败（{saveEx.Message}）"; }

            await EnsureConnectedAsync();
            var details = await _backend.GetDetailsAsync(parsed.Id);
            if (details.ResultCode != (int)SteamKit2.EResult.OK)
            {
                throw WorkshopException.FromSteamResult(
                    (SteamKit2.EResult)details.ResultCode,
                    "查询创意工坊物品",
                    publishedFileId: parsed.Id,
                    isAnonymous: _backend.AuthStatus.IsAnonymous);
            }

            if (details.IsCollection || (parsed.Kind == WorkshopRefKind.CollectionHint && details.Children.Count > 0))
            {
                await LoadCollectionAsync(details.PublishedFileId);
                return;
            }

            CurrentItem = details;
            if (details.HasDepotManifest)
                DiffTargetManifest = details.HContentFile.ToString();
            await LoadHistoryInternalAsync(forceRefresh: false, full: false);
        }
        catch (Exception ex)
        {
            HandleError("查询失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task InspectItemAsync(ulong itemId)
    {
        QueryInput = itemId.ToString();
        await QueryAsync();
    }

    public async Task LoadHistoryAsync(bool forceRefresh, bool full)
    {
        if (_currentItem == null)
            return;

        ErrorBannerText = null;
        IsBusy = true;
        try
        {
            await EnsureConnectedAsync();
            await LoadHistoryInternalAsync(forceRefresh, full);
        }
        catch (Exception ex)
        {
            HandleError("加载历史版本失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadHistoryInternalAsync(bool forceRefresh, bool full)
    {
        if (_currentItem == null)
            return;

        var itemId = _currentItem.PublishedFileId;
        StatusMessage = full ? $"正在拉取 {itemId} 的全部历史版本…" : $"正在读取 {itemId} 的历史版本…";

        WorkshopHistoryPage page;
        if (full)
        {
            var progress = new Progress<(uint Fetched, uint Total)>(p =>
                _ui.RunOnUiThread(() => StatusMessage = $"正在拉取历史：{p.Fetched} / {p.Total}"));
            page = await _backend.GetFullChangeHistoryAsync(itemId, forceRefresh, progress);
        }
        else
        {
            page = await _backend.GetChangeHistoryPageAsync(itemId, 0, HistoryCache.DefaultPageSize);
        }

        _allRevisions = page.Rows.Select((r, i) => new MobileRevisionRow(i + 1, r)).ToList();

        // Invariant: preserve DiffBaseManifest and DiffTargetManifest across AvailableManifestIds refresh.
        var savedBase = DiffBaseManifest;
        var savedTarget = DiffTargetManifest;
        AvailableManifestIds.Clear();
        foreach (var id in _allRevisions.Where(x => x.HasManifest).Select(x => x.ManifestId.ToString()).Distinct())
            AvailableManifestIds.Add(id);
        _diffBaseManifest = savedBase;
        _diffTargetManifest = savedTarget;
        OnPropertyChanged(nameof(DiffBaseManifest));
        OnPropertyChanged(nameof(DiffTargetManifest));

        ApplyHistoryFilter();
        SelectedRevision = Revisions.FirstOrDefault();

        var source = page.FromCache ? "缓存" : page.Indexed ? "完整索引" : "首页";
        HistorySummaryText = $"已显示 {Revisions.Count} / {_allRevisions.Count} 条（Steam 总计 {page.Total} 条，来源：{source}{(page.Stale ? "，已过期" : "")}）";
        StatusMessage = $"已加载 {_currentItem.Title} 的 {_allRevisions.Count} 条历史记录";
    }

    private void ApplyHistoryFilter()
    {
        var needle = _historySearchText?.Trim();
        IEnumerable<MobileRevisionRow> filtered = _allRevisions;
        if (!string.IsNullOrEmpty(needle))
        {
            filtered = _allRevisions.Where(r =>
                r.ManifestText.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.DateText.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.PlainNotes.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                ("#" + r.Index).Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        Revisions.Clear();
        foreach (var row in filtered)
            Revisions.Add(row);

        if (_allRevisions.Count > 0)
            HistorySummaryText = $"筛选显示 {Revisions.Count} / {_allRevisions.Count} 条";
    }

    private void EnqueueLatest()
    {
        if (_currentItem is not { IsLegacyUgc: true } item)
            return;
        EnqueueSingle(item, null, item.TimeUpdated);
        StatusMessage = "已将最新版本加入下载队列";
    }

    public async Task EnqueueSelectedRevisionsAsync()
    {
        if (_currentItem == null)
            return;

        var targets = _allRevisions.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0 && _selectedRevision != null)
            targets.Add(_selectedRevision);
        if (targets.Count == 0)
        {
            await _ui.ShowAlertAsync("未选择版本", "请先勾选要下载的历史版本（或选中一行）。");
            return;
        }

        var enqueued = 0;
        var legacyHandles = _currentItem.IsLegacyUgc ? new HashSet<ulong>() : null;
        foreach (var row in targets)
        {
            if (!row.HasManifest || legacyHandles?.Add(row.ManifestId) == false)
                continue;
            EnqueueSingle(_currentItem, row.ManifestId, row.UpdatedAt);
            enqueued++;
        }

        if (enqueued == 0)
        {
            await _ui.ShowAlertAsync("没有可下载的版本", "所选版本没有有效的 Manifest ID。");
            return;
        }

        StatusMessage = $"已将 {enqueued} 个下载任务加入队列";
        if (enqueued < targets.Count)
            StatusMessage += $"，已跳过 {targets.Count - enqueued} 个无有效 Manifest ID 或重复的版本";
    }

    public async Task EnqueueSingleRevisionAsync(MobileRevisionRow? row)
    {
        if (_currentItem == null || row == null)
            return;
        if (!row.HasManifest)
        {
            await _ui.ShowAlertAsync("无法下载", "所选版本没有有效的 Manifest ID。");
            return;
        }

        EnqueueSingle(_currentItem, row.ManifestId, row.UpdatedAt);
        StatusMessage = $"已将版本 {row.ManifestText} 加入下载队列";
    }

    public async Task CompareSelectedTwoAsync()
    {
        if (_currentItem == null)
            return;

        var picked = _allRevisions.Where(r => r.IsSelected && r.HasManifest).ToList();
        if (picked.Count != 2)
        {
            await _ui.ShowAlertAsync("请选择 2 个版本", "请勾选恰好 2 个拥有 Manifest ID 的版本进行对比。");
            return;
        }

        var ordered = picked.OrderBy(r => r.UpdatedAt).ToArray();
        DiffBaseManifest = ordered[0].ManifestId.ToString();
        DiffTargetManifest = ordered[1].ManifestId.ToString();
        await RunDiffAsync();
    }

    public async Task RunDiffAsync()
    {
        ErrorBannerText = null;
        ulong itemId;
        if (_currentItem != null)
        {
            itemId = _currentItem.PublishedFileId;
        }
        else if (!WorkshopUrlParser.TryParseId(_queryInput, out itemId))
        {
            await _ui.ShowAlertAsync("未选择物品", "请先查询一个创意工坊物品。");
            return;
        }

        if (!ulong.TryParse((DiffBaseManifest ?? string.Empty).Trim(), out var baseId) || baseId == 0 ||
            !ulong.TryParse((DiffTargetManifest ?? string.Empty).Trim(), out var targetId) || targetId == 0)
        {
            await _ui.ShowAlertAsync("Manifest ID 无效", "请输入有效的 Base 和 Target Manifest ID。");
            return;
        }

        IsDiffBusy = true;
        HasDiffResults = false;
        DiffSummaryText = "正在拉取清单并计算差异…";
        try
        {
            await EnsureConnectedAsync();
            var delta = await _backend.CompareManifestsAsync(itemId, baseId, targetId);
            _allDiffRows = delta.Paths.Select(MobileDiffFileRow.Parse).ToList();
            ApplyDiffFilter();
            DiffAddedCount = delta.Added;
            DiffModifiedCount = delta.Modified;
            DiffRemovedCount = delta.Removed;
            DiffEstimatedBytesText = Format.Bytes(delta.EstimatedDownloadBytes);
            HasDiffResults = true;
            DiffSummaryText = $"新增 {delta.Added}  |  修改 {delta.Modified}  |  删除 {delta.Removed}  |  预计下载增量 {Format.Bytes(delta.EstimatedDownloadBytes)}{(delta.PathsTruncated ? "（路径已截断）" : "")}";
            StatusMessage = $"差异对比完成：+{delta.Added} ~{delta.Modified} -{delta.Removed}";
        }
        catch (Exception ex)
        {
            _allDiffRows = [];
            DiffRows.Clear();
            DiffAddedCount = 0;
            DiffModifiedCount = 0;
            DiffRemovedCount = 0;
            DiffEstimatedBytesText = "—";
            HasDiffResults = false;
            DiffSummaryText = "差异对比失败：" + ex.Message;
            HandleError("差异对比失败", ex);
        }
        finally
        {
            IsDiffBusy = false;
        }
    }

    private void ApplyDiffFilter()
    {
        var needle = _diffFilterText?.Trim();
        IEnumerable<MobileDiffFileRow> filtered = _allDiffRows;
        if (!string.IsNullOrEmpty(needle))
        {
            filtered = _allDiffRows.Where(r =>
                r.RelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.KindBadge.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.Kind.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        DiffRows.Clear();
        foreach (var row in filtered)
            DiffRows.Add(row);
    }

    public async Task VerifyRevisionAsync(MobileRevisionRow? row = null, string? localDirectory = null)
    {
        if (_currentItem == null)
            return;

        var effectiveRow = row ?? _allRevisions.FirstOrDefault(r => r.IsSelected && r.HasManifest) ?? _selectedRevision;
        var manifest = effectiveRow is { HasManifest: true } ? effectiveRow.ManifestId : _currentItem.HContentFile;
        if (manifest == 0)
        {
            await _ui.ShowAlertAsync("无法校验", "当前物品没有有效的 Manifest ID。");
            return;
        }

        var dir = localDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            var suggested = OutputPathPlanner.Preview(
                string.IsNullOrWhiteSpace(_outputDirectory) ? _ui.GetDefaultPrivateDownloadDirectory() : _outputDirectory,
                _settings.FolderTemplate,
                _currentItem.PublishedFileId,
                _currentItem.ConsumerAppId,
                manifest,
                _currentItem.Title,
                effectiveRow?.UpdatedAt ?? _currentItem.TimeUpdated);

            dir = await _ui.PromptAsync(
                "校验本地目录",
                $"输入要与 Manifest {manifest} 校验的本地下载目录：",
                placeholder: suggested,
                isPassword: false);
            if (string.IsNullOrWhiteSpace(dir))
                return;
        }

        ErrorBannerText = null;
        IsBusy = true;
        StatusMessage = $"正在校验 {dir}…";
        try
        {
            await EnsureConnectedAsync();
            var result = await _backend.VerifyRevisionAsync(_currentItem.PublishedFileId, manifest, dir.Trim(), checkExtraFiles: true);
            if (result.IsValid)
            {
                StatusMessage = $"校验通过：{result.TotalFiles} 个文件全部匹配 Manifest {manifest}";
                await _ui.ShowAlertAsync("校验通过", $"共 {result.TotalFiles} 个文件（{Format.Bytes(result.TotalBytes)}），与 Manifest {manifest} 完全一致。");
            }
            else
            {
                var sample = string.Join("\n", result.Differences.Take(8).Select(d => $"• [{d.Kind}] {d.RelativePath}"));
                if (result.Differences.Count > 8)
                    sample += $"\n…另有 {result.Differences.Count - 8} 项差异";
                StatusMessage = $"校验发现差异：{result.DamagedOrMissingFiles} 缺失/损坏，{result.ExtraFiles} 多余";
                await _ui.ShowAlertAsync("校验发现差异", $"缺失/损坏：{result.DamagedOrMissingFiles} 个，多余：{result.ExtraFiles} 个\n\n{sample}");
            }
        }
        catch (Exception ex)
        {
            HandleError("校验失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadCollectionFromInputAsync()
    {
        ErrorBannerText = null;
        if (!WorkshopUrlParser.TryParseId(_queryInput, out var id))
        {
            await _ui.ShowAlertAsync("输入无效", "请在输入框粘贴 Steam 创意工坊合集链接或数字 ID。");
            return;
        }

        IsBusy = true;
        try
        {
            await EnsureConnectedAsync();
            await LoadCollectionAsync(id);
        }
        catch (Exception ex)
        {
            HandleError("加载合集失败", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadCollectionAsync(ulong collectionId)
    {
        StatusMessage = $"正在读取合集 {collectionId}…";
        var col = await _backend.GetCollectionDetailsAsync(collectionId, includeItemDetails: true);
        _currentCollection = col;
        CollectionItems.Clear();
        for (var i = 0; i < col.ChildItems.Count; i++)
            CollectionItems.Add(new MobileCollectionItemRow(i + 1, col.ChildItems[i]));
        CollectionSummaryText = $"{col.Title}（AppID {col.ConsumerAppId}，共 {col.Children.Count} 项，已加载详情 {col.ChildItems.Count} 项）";
        EnqueueCollectionSelectedCommand.RaiseCanExecuteChanged();
        StatusMessage = $"合集已加载：{col.Title}（{col.ChildItems.Count} 项）";
    }

    public async Task EnqueueSelectedCollectionItemsAsync()
    {
        var selected = CollectionItems.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0)
        {
            await _ui.ShowAlertAsync("未选择条目", "请至少勾选一个合集条目。");
            return;
        }

        foreach (var item in selected)
            EnqueueSingle(item.Details, null, item.Details.TimeUpdated);

        StatusMessage = $"已将合集中的 {selected.Count} 项加入下载队列";
    }

    public MobileDownloadTaskRow EnqueueSingle(WorkshopItemDetails details, ulong? manifestId, DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(details);

        var baseDir = string.IsNullOrWhiteSpace(_outputDirectory)
            ? _ui.GetDefaultPrivateDownloadDirectory()
            : _outputDirectory;
        var effectiveManifest = manifestId ?? (details.HasDepotManifest ? details.HContentFile : 0);
        var (resolvedDir, leafTemplate) = OutputPathPlanner.Plan(
            baseDir,
            _settings.FolderTemplate,
            details.PublishedFileId,
            details.ConsumerAppId,
            effectiveManifest,
            details.Title,
            updatedAt);

        var req = new DownloadRequest(
            PublishedFileId: details.PublishedFileId,
            OutputDirectory: resolvedDir,
            ManifestId: manifestId,
            FolderTemplate: leafTemplate,
            Resume: true,
            BasisFolder: _settings.BasisDirectory,
            ReuseSiblingVersions: true,
            WriteMetadataSidecar: _settings.WriteMetadataSidecar,
            PreserveTimestamps: _settings.PreserveTimestamps);

        var row = new MobileDownloadTaskRow(req, details.Title, effectiveManifest);
        DownloadQueue.Add(row);
        _ = RunDownloadTaskAsync(row);
        return row;
    }

    private async Task RunDownloadTaskAsync(MobileDownloadTaskRow row)
    {
        var cts = new CancellationTokenSource();
        row.Cts = cts;
        var gate = _queueGate;
        var acquired = false;
        try
        {
            await gate.WaitAsync(cts.Token);
            acquired = true;
            _ui.RunOnUiThread(() =>
            {
                row.Status = MobileDownloadStatus.Running;
                row.Phase = "connecting";
                ActiveDownloadCount++;
            });

            await EnsureConnectedAsync();
            var progress = new Progress<DownloadProgress>(p => _ui.RunOnUiThread(() => row.ApplyProgress(p)));
            var results = await _backend.DownloadBatchAsync([row.Request], progress, cts.Token);
            var done = results[0];
            _ui.RunOnUiThread(() =>
            {
                row.ApplyResult(done);
                StatusMessage = $"下载完成：{done.Title} -> {done.OutputPath}";
                ExportTaskCommand.RaiseCanExecuteChanged();
            });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _ui.RunOnUiThread(() => row.Status = MobileDownloadStatus.Cancelled);
        }
        catch (WorkshopException ex) when (ex.Kind is WorkshopErrorKind.Cancelled or WorkshopErrorKind.AuthCancelled)
        {
            _ui.RunOnUiThread(() => row.Status = MobileDownloadStatus.Cancelled);
        }
        catch (Exception ex)
        {
            _ui.RunOnUiThread(() =>
            {
                row.ErrorText = ex.Message;
                row.Status = MobileDownloadStatus.Failed;
                ErrorBannerText = $"下载失败（{row.Title}）：{ex.Message}";
                StatusMessage = ErrorBannerText;
            });
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
                _ui.RunOnUiThread(() => ActiveDownloadCount = Math.Max(0, ActiveDownloadCount - 1));
            }
            cts.Dispose();
            row.Cts = null;
        }
    }

    public void CancelTask(MobileDownloadTaskRow? row)
    {
        if (row == null || !row.CanCancel)
            return;
        try { row.Cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void RetryTask(MobileDownloadTaskRow? row)
    {
        if (row == null || !row.CanRetry)
            return;
        row.ResetForRetry();
        _ = RunDownloadTaskAsync(row);
    }

    public void ClearDoneTasks()
    {
        for (var i = DownloadQueue.Count - 1; i >= 0; i--)
        {
            if (DownloadQueue[i].IsDone)
                DownloadQueue.RemoveAt(i);
        }
    }

    public async Task<SafExportResult?> ExportTaskAsync(MobileDownloadTaskRow? row, CancellationToken ct = default)
    {
        if (row == null || !row.CanExport)
            return null;

        ErrorBannerText = null;
        var destinationRoot = await _ui.PickExportFolderAsync(ct);
        if (destinationRoot == null)
            return null;

        row.IsExporting = true;
        row.ExportStatusText = "正在准备导出…";
        ExportTaskCommand.RaiseCanExecuteChanged();
        try
        {
            var trimmedSource = row.OutputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var folderName = Path.GetFileName(trimmedSource);
            var exportTarget = !string.IsNullOrWhiteSpace(folderName)
                ? destinationRoot.CreateOrOpenSubdirectory(folderName)
                : destinationRoot;

            var progress = new Progress<string>(msg => _ui.RunOnUiThread(() =>
            {
                row.ExportStatusText = msg;
                StatusMessage = msg;
            }));

            var result = await _safExportService.ExportDirectoryAsync(row.OutputDirectory, exportTarget, progress, ct);
            var summary = $"已导出 {result.FilesExported} 个文件（{Format.Bytes(result.BytesExported)}）至 {result.DestinationName}";
            _ui.RunOnUiThread(() =>
            {
                row.ExportStatusText = summary;
                StatusMessage = summary;
            });
            await _ui.ShowAlertAsync("导出完成", summary);
            return result;
        }
        catch (OperationCanceledException)
        {
            _ui.RunOnUiThread(() =>
            {
                row.ExportStatusText = "已取消导出";
                StatusMessage = "已取消导出";
            });
            return null;
        }
        catch (Exception ex)
        {
            _ui.RunOnUiThread(() => row.ExportStatusText = "导出失败：" + ex.Message);
            HandleError("导出到共享目录失败", ex);
            return null;
        }
        finally
        {
            _ui.RunOnUiThread(() =>
            {
                row.IsExporting = false;
                ExportTaskCommand.RaiseCanExecuteChanged();
            });
        }
    }

    private async Task CopyIdAsync(ulong? id, string label)
    {
        if (id is null or 0 or ulong.MaxValue)
            return;
        await _ui.CopyTextAsync(id.Value.ToString());
        StatusMessage = $"已复制{label}";
    }

    private async Task OpenCurrentItemUrlAsync()
    {
        if (_currentItem == null)
            return;
        var url = Format.WorkshopUrl(_currentItem.PublishedFileId);
        if (!MobileSettingsViewModel.TryValidateHttpsUrl(url, out var uri, out var error) || uri == null)
        {
            ErrorBannerText = error;
            return;
        }
        await _ui.OpenExternalHttpsUrlAsync(uri.AbsoluteUri);
    }

    private void SyncRecentQueries()
    {
        RecentQueries.Clear();
        foreach (var q in _settings.RecentQueries.Take(6))
            RecentQueries.Add(q);
    }

    private void RaiseItemCommandState()
    {
        FetchAllHistoryCommand.RaiseCanExecuteChanged();
        RefreshHistoryCommand.RaiseCanExecuteChanged();
        DownloadSelectedRevisionsCommand.RaiseCanExecuteChanged();
        DownloadSingleRevisionCommand.RaiseCanExecuteChanged();
        DownloadLatestCommand.RaiseCanExecuteChanged();
        CompareSelectedRevisionsCommand.RaiseCanExecuteChanged();
        VerifyLocalDownloadCommand.RaiseCanExecuteChanged();
        CopyItemIdCommand.RaiseCanExecuteChanged();
        CopyManifestCommand.RaiseCanExecuteChanged();
        CopySelectedManifestCommand.RaiseCanExecuteChanged();
        OpenItemUrlCommand.RaiseCanExecuteChanged();
        RunDiffCommand.RaiseCanExecuteChanged();
    }

    private void HandleError(string title, Exception ex)
    {
        var message = $"{title}：{ex.Message}";
        _ui.RunOnUiThread(() =>
        {
            ErrorBannerText = message;
            StatusMessage = message;
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Login.CancelActive();
        foreach (var row in DownloadQueue)
        {
            try { row.Cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        await _backend.DisposeAsync().ConfigureAwait(false);
        _connectGate.Dispose();
    }
}
