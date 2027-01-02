using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;

namespace WorkshopVault.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly IWorkshopBackend _backend;
    private readonly SettingsStore _settingsStore;
    private readonly IUiServices _ui;
    private readonly IUiDispatcher _dispatcher;
    private AppSettings _settings;
    private SemaphoreSlim _queueGate;
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private string _queryInput = "";
    private bool _isBusy;
    private string _statusMessage = "就绪 — 输入 Steam 创意工坊链接、物品 ID 或合集 ID 开始查询";
    private int _selectedTabIndex;
    private string _outputDirectory;

    // Summary card
    private WorkshopItemDetails? _currentItem;
    private string _historySearchText = "";
    private RevisionRow? _selectedRevision;
    private string _historySummaryText = "尚未加载历史版本";
    private List<RevisionRow> _allRevisions = [];

    // Diff tab
    private string _diffBaseManifest = "";
    private string _diffTargetManifest = "";
    private string _diffFilterText = "";
    private string _diffSummaryText = "选择或输入两个 Manifest ID 后点击“开始对比”";
    private int _diffAddedCount;
    private int _diffModifiedCount;
    private int _diffRemovedCount;
    private string _diffEstimatedBytesText = "—";
    private bool _hasDiffResults;
    private List<DiffRow> _allDiffRows = [];
    private bool _isDiffBusy;

    // Collection tab
    private CollectionDetails? _currentCollection;
    private string _collectionSummaryText = "在顶部输入合集链接/ID，或在此处单独加载合集";

    // Auth
    private bool _isAccountLoggedIn;
    private string _authBadgeText = "匿名模式";
    private string _authActionText = "登录";

    // Queue counts
    private int _activeDownloadCount;

    public MainViewModel(
        IWorkshopBackend backend,
        SettingsStore settingsStore,
        AppSettings settings,
        IUiServices ui,
        IUiDispatcher? dispatcher = null)
    {
        _backend = backend;
        _settingsStore = settingsStore;
        _settings = settings.Clone().Normalize();
        _ui = ui;
        _dispatcher = dispatcher ?? ImmediateDispatcher.Instance;
        _outputDirectory = _settings.OutputDirectory;
        _queueGate = new SemaphoreSlim(_settings.ConcurrentDownloads, _settings.ConcurrentDownloads);

        Revisions = [];
        AvailableManifestIds = [];
        RecentQueries = new ObservableCollection<string>(_settings.RecentQueries.Take(6));
        DiffRows = [];
        CollectionItems = [];
        DownloadQueue = [];
        DownloadQueue.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DownloadQueueCount));

        QueryCommand = new AsyncRelayCommand(QueryAsync, () => !IsBusy, ex => HandleError("查询失败", ex));
        ClearQueryCommand = new RelayCommand(() => QueryInput = "");
        UseRecentQueryCommand = new AsyncRelayCommand(async p => { if (p is string q && !string.IsNullOrWhiteSpace(q)) { QueryInput = q; await QueryAsync(); } }, _ => !IsBusy, ex => HandleError("查询失败", ex));
        FetchAllHistoryCommand = new AsyncRelayCommand(() => LoadHistoryAsync(forceRefresh: false, full: true), () => HasCurrentItem, ex => HandleError("加载历史版本失败", ex));
        RefreshHistoryCommand = new AsyncRelayCommand(() => LoadHistoryAsync(forceRefresh: true, full: true), () => HasCurrentItem, ex => HandleError("刷新历史版本失败", ex));
        ExportHistoryCommand = new RelayCommand(ExportHistoryJson, () => _allRevisions.Count > 0);
        DownloadSelectedRevisionsCommand = new RelayCommand(EnqueueSelectedRevisions, () => HasCurrentItem);
        DownloadSingleRevisionCommand = new RelayCommand(EnqueueSingleRevision, () => HasCurrentItem && _selectedRevision != null);
        DownloadLatestCommand = new RelayCommand(EnqueueLatest, () => _currentItem?.IsLegacyUgc == true);
        CompareSelectedRevisionsCommand = new AsyncRelayCommand(CompareSelectedTwoAsync, () => HasCurrentItem, ex => HandleError("差异对比失败", ex));
        VerifyLocalDirCommand = new AsyncRelayCommand(VerifySelectedRevisionAsync, () => HasCurrentItem, ex => HandleError("校验失败", ex));
        BrowseOutputDirCommand = new RelayCommand(BrowseOutputDirectory);
        CopyItemIdCommand = new RelayCommand(() => CopyId(_currentItem?.PublishedFileId, "物品 ID"), () => HasCurrentItem);
        CopyManifestCommand = new RelayCommand(() => CopyId(_currentItem?.HContentFile, "最新 Manifest ID"), () => _currentItem?.HasDepotManifest == true);
        CopySelectedManifestCommand = new RelayCommand(() => CopyId(_selectedRevision?.ManifestId, "所选版本 Manifest ID"), () => _selectedRevision?.HasManifest == true);
        OpenItemUrlCommand = new RelayCommand(() => { if (_currentItem != null) _ui.OpenUrl(Format.WorkshopUrl(_currentItem.PublishedFileId)); }, () => HasCurrentItem);
        SelectAllRevisionsCommand = new RelayCommand(() => { foreach (var r in Revisions) r.IsSelected = true; });
        ClearRevisionSelectionCommand = new RelayCommand(() => { foreach (var r in _allRevisions) r.IsSelected = false; });

        RunDiffCommand = new AsyncRelayCommand(RunDiffAsync, () => HasCurrentItem || WorkshopUrlParser.TryParseId(_queryInput, out _), ex => HandleError("差异对比失败", ex));
        SwapDiffManifestsCommand = new RelayCommand(() =>
        {
            var prev = DiffBaseManifest;
            DiffBaseManifest = DiffTargetManifest;
            DiffTargetManifest = prev;
        });

        LoadCollectionCommand = new AsyncRelayCommand(LoadCollectionFromInputAsync, onError: ex => HandleError("加载合集失败", ex));
        InspectCollectionItemCommand = new AsyncRelayCommand(async p => { if (p is CollectionItemRow row) await InspectItemAsync(row.ItemId); }, onError: ex => HandleError("查询失败", ex));
        EnqueueCollectionSelectedCommand = new RelayCommand(EnqueueSelectedCollectionItems, () => CollectionItems.Count > 0);
        SelectAllCollectionCommand = new RelayCommand(() => { foreach (var c in CollectionItems) c.IsSelected = true; });
        UnselectAllCollectionCommand = new RelayCommand(() => { foreach (var c in CollectionItems) c.IsSelected = false; });

        CancelDownloadCommand = new RelayCommand(p => CancelTask(p as DownloadTaskRow));
        RetryDownloadCommand = new RelayCommand(p => RetryTask(p as DownloadTaskRow));
        ClearCompletedDownloadsCommand = new RelayCommand(ClearDoneTasks);
        OpenDownloadFolderCommand = new RelayCommand(p => { if (p is DownloadTaskRow t && t.CanOpenFolder) _ui.OpenFolder(t.OutputPath); });
        OpenOutputRootCommand = new RelayCommand(() => _ui.OpenFolder(_outputDirectory));
        OpenDataDirCommand = new RelayCommand(() => _ui.OpenFolder(_backend.Options.DataDirectory));

        AuthActionCommand = new AsyncRelayCommand(ToggleAuthAsync, onError: ex => HandleError("账号操作失败", ex));
        OpenSettingsCommand = new AsyncRelayCommand(OpenSettingsAsync, onError: ex => HandleError("打开设置失败", ex));

        RefreshAuthDisplay();
    }

    public IWorkshopBackend Backend => _backend;
    public AppSettings Settings => _settings;

    public ObservableCollection<RevisionRow> Revisions { get; }
    public ObservableCollection<string> AvailableManifestIds { get; }
    public ObservableCollection<string> RecentQueries { get; }
    public ObservableCollection<DiffRow> DiffRows { get; }
    public ObservableCollection<CollectionItemRow> CollectionItems { get; }
    public ObservableCollection<DownloadTaskRow> DownloadQueue { get; }

    public int DownloadQueueCount => DownloadQueue.Count;

    public AsyncRelayCommand QueryCommand { get; }
    public RelayCommand ClearQueryCommand { get; }
    public AsyncRelayCommand UseRecentQueryCommand { get; }
    public AsyncRelayCommand FetchAllHistoryCommand { get; }
    public AsyncRelayCommand RefreshHistoryCommand { get; }
    public RelayCommand ExportHistoryCommand { get; }
    public RelayCommand DownloadSelectedRevisionsCommand { get; }
    public RelayCommand DownloadSingleRevisionCommand { get; }
    public RelayCommand DownloadLatestCommand { get; }
    public AsyncRelayCommand CompareSelectedRevisionsCommand { get; }
    public AsyncRelayCommand VerifyLocalDirCommand { get; }
    public RelayCommand BrowseOutputDirCommand { get; }
    public RelayCommand CopyItemIdCommand { get; }
    public RelayCommand CopyManifestCommand { get; }
    public RelayCommand CopySelectedManifestCommand { get; }
    public RelayCommand OpenItemUrlCommand { get; }
    public RelayCommand SelectAllRevisionsCommand { get; }
    public RelayCommand ClearRevisionSelectionCommand { get; }
    public AsyncRelayCommand RunDiffCommand { get; }
    public RelayCommand SwapDiffManifestsCommand { get; }
    public AsyncRelayCommand LoadCollectionCommand { get; }
    public AsyncRelayCommand InspectCollectionItemCommand { get; }
    public RelayCommand EnqueueCollectionSelectedCommand { get; }
    public RelayCommand SelectAllCollectionCommand { get; }
    public RelayCommand UnselectAllCollectionCommand { get; }
    public RelayCommand CancelDownloadCommand { get; }
    public RelayCommand RetryDownloadCommand { get; }
    public RelayCommand ClearCompletedDownloadsCommand { get; }
    public RelayCommand OpenDownloadFolderCommand { get; }
    public RelayCommand OpenOutputRootCommand { get; }
    public RelayCommand OpenDataDirCommand { get; }
    public AsyncRelayCommand AuthActionCommand { get; }
    public AsyncRelayCommand OpenSettingsCommand { get; }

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
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            QueryCommand.RaiseCanExecuteChanged();
            UseRecentQueryCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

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
            if (!SetProperty(ref _currentItem, value)) return;
            HasDiffResults = false;
            OnPropertyChanged(nameof(HasCurrentItem));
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

    public RevisionRow? SelectedRevision
    {
        get => _selectedRevision;
        set
        {
            if (SetProperty(ref _selectedRevision, value))
            {
                OnPropertyChanged(nameof(SelectedChangelogText));
                OnPropertyChanged(nameof(SelectedRevisionManifestText));
                DownloadSingleRevisionCommand.RaiseCanExecuteChanged();
                CopySelectedManifestCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedRevisionManifestText => _selectedRevision == null ? "—" : _selectedRevision.ManifestText;

    public string SelectedChangelogText => _selectedRevision == null
        ? "在列表中点击任意版本查看完整更新说明（已自动去除 BBCode 标记）。"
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
        set => SetProperty(ref _diffBaseManifest, value);
    }

    public string DiffTargetManifest
    {
        get => _diffTargetManifest;
        set => SetProperty(ref _diffTargetManifest, value);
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
        set => SetProperty(ref _isDiffBusy, value);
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
            AuthActionText = "退出";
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
    }

    private async Task EnsureConnectedAsync()
    {
        if (_backend.AuthStatus.IsLoggedIn) return;
        await _connectGate.WaitAsync();
        try
        {
            var st = _backend.AuthStatus;
            if (st.IsLoggedIn) return;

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
                    _dispatcher.Post(RefreshAuthDisplay);
                    return;
                }

                _dispatcher.Post(RefreshAuthDisplay);
                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    "Steam 登录会话已断开，请重新登录后再继续（已阻止自动降级为匿名模式）。");
            }

            if (_settings.AutoLoginWithSavedAccount && st.HasSavedLogin)
            {
                try
                {
                    await _backend.LoginWithSavedAsync();
                    _dispatcher.Post(RefreshAuthDisplay);
                    return;
                }
                catch (WorkshopException ex) when (ex.Kind is WorkshopErrorKind.AuthExpired or WorkshopErrorKind.AuthFailed or WorkshopErrorKind.RequiresLogin)
                {
                    var warning = $"已保存登录失效（{ex.Message}），已回退到匿名模式";
                    _dispatcher.Post(() => StatusMessage = warning);
                }
            }

            await _backend.ConnectAnonymousAsync();
            _dispatcher.Post(RefreshAuthDisplay);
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
                try { await _backend.LogoutAsync(); } catch { }
                throw new WorkshopException(
                    WorkshopErrorKind.RequiresLogin,
                    $"Steam 保存凭据所属账号（{current.AccountName ?? "匿名"}）与断线前账号（{expectedAccount}）不一致，请重新登录。");
            }
        }
    }

    public async Task QueryAsync()
    {
        if (!WorkshopUrlParser.TryParse(_queryInput, out var parsed) || parsed == null)
        {
            StatusMessage = "无法解析创意工坊链接或数字 ID";
            _ui.ShowMessage("输入无效", "请输入 Steam 创意工坊物品/合集 URL、数字 ID、steam:// 或 ws:<id>。", isError: true);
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
            if (details.IsCollection || parsed.Kind == WorkshopRefKind.CollectionHint && details.Children.Count > 0)
            {
                await LoadCollectionAsync(details.PublishedFileId);
                SelectedTabIndex = 2;
                return;
            }

            CurrentItem = details;
            if (details.HasDepotManifest)
                DiffTargetManifest = details.HContentFile.ToString();
            SelectedTabIndex = 0;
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
        if (_currentItem == null) return;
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
        if (_currentItem == null) return;
        var itemId = _currentItem.PublishedFileId;
        StatusMessage = full ? $"正在拉取 {itemId} 的全部历史版本…" : $"正在读取 {itemId} 的历史版本…";

        WorkshopHistoryPage page;
        if (full)
        {
            var progress = new Progress<(uint Fetched, uint Total)>(p =>
                _dispatcher.Post(() => StatusMessage = $"正在拉取历史：{p.Fetched} / {p.Total}"));
            page = await _backend.GetFullChangeHistoryAsync(itemId, forceRefresh, progress);
        }
        else
        {
            page = await _backend.GetChangeHistoryPageAsync(itemId, 0, HistoryCache.DefaultPageSize);
        }

        _allRevisions = page.Rows.Select((r, i) => new RevisionRow(i + 1, r)).ToList();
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
        ExportHistoryCommand.RaiseCanExecuteChanged();

        var source = page.FromCache ? "缓存" : page.Indexed ? "完整索引" : "首页";
        HistorySummaryText = $"已显示 {Revisions.Count} / {_allRevisions.Count} 条（Steam 总计 {page.Total} 条，来源：{source}{(page.Stale ? "，已过期" : "")}）";
        StatusMessage = $"已加载 {_currentItem.Title} 的 {_allRevisions.Count} 条历史记录";
    }

    private void ApplyHistoryFilter()
    {
        var needle = _historySearchText?.Trim();
        IEnumerable<RevisionRow> filtered = _allRevisions;
        if (!string.IsNullOrEmpty(needle))
        {
            filtered = _allRevisions.Where(r =>
                r.ManifestText.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.DateText.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.PlainNotes.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                ("#" + r.Index).Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        Revisions.Clear();
        foreach (var row in filtered) Revisions.Add(row);
        if (_allRevisions.Count > 0)
            HistorySummaryText = $"筛选显示 {Revisions.Count} / {_allRevisions.Count} 条";
    }

    public void ExportHistoryJson()
    {
        if (_currentItem == null || _allRevisions.Count == 0) return;
        var path = _ui.PickSaveJsonFile($"{_currentItem.PublishedFileId}-history.json");
        if (string.IsNullOrWhiteSpace(path)) return;

        var payload = new
        {
            itemId = _currentItem.PublishedFileId.ToString(),
            title = _currentItem.Title,
            appId = _currentItem.ConsumerAppId,
            exportedAt = DateTimeOffset.UtcNow,
            revisions = _allRevisions.Select(r => new
            {
                index = r.Index,
                manifestId = r.ManifestId.ToString(),
                updatedAt = r.UpdatedAt,
                isCurrent = r.IsCurrent,
                notes = r.PlainNotes
            }).ToArray()
        };

        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.WriteAllBytes(path, json);
            StatusMessage = $"已导出历史 JSON：{path}";
        }
        catch (Exception ex)
        {
            HandleError("导出历史 JSON 失败", ex);
        }
    }

    private void CopyId(ulong? id, string label)
    {
        if (id is null or 0 or ulong.MaxValue) return;
        StatusMessage = _ui.CopyText(id.Value.ToString()) ? $"已复制{label}" : "复制失败，请稍后重试。";
    }

    private void EnqueueLatest()
    {
        if (_currentItem is not { IsLegacyUgc: true } item) return;
        EnqueueSingle(item, null, item.TimeUpdated);
        StatusMessage = "已将最新版本加入下载队列";
        SelectedTabIndex = 3;
    }

    public void EnqueueSelectedRevisions()
    {
        if (_currentItem == null) return;
        var targets = _allRevisions.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0 && _selectedRevision != null) targets.Add(_selectedRevision);
        if (targets.Count == 0)
        {
            _ui.ShowMessage("未选择版本", "请先勾选要下载的历史版本（或选中一行）。");
            return;
        }

        var enqueued = 0;
        var legacyHandles = _currentItem.IsLegacyUgc ? new HashSet<ulong>() : null;
        foreach (var row in targets)
        {
            if (!row.HasManifest || legacyHandles?.Add(row.ManifestId) == false) continue;
            EnqueueSingle(_currentItem, row.ManifestId, row.UpdatedAt);
            enqueued++;
        }

        if (enqueued == 0)
        {
            _ui.ShowMessage("没有可下载的版本", "所选版本没有有效的 Manifest ID。");
            return;
        }
        StatusMessage = $"已将 {enqueued} 个下载任务加入队列";
        if (enqueued < targets.Count)
            StatusMessage += $"，已跳过 {targets.Count - enqueued} 个无有效 Manifest ID 或重复的版本";
        SelectedTabIndex = 3;
    }

    private void EnqueueSingleRevision()
    {
        if (_currentItem == null || _selectedRevision == null) return;
        if (!_selectedRevision.HasManifest)
        {
            _ui.ShowMessage("无法下载", "所选版本没有有效的 Manifest ID。");
            return;
        }
        EnqueueSingle(_currentItem, _selectedRevision.ManifestId, _selectedRevision.UpdatedAt);
        StatusMessage = $"已将版本 {_selectedRevision.ManifestText} 加入下载队列";
        SelectedTabIndex = 3;
    }

    private void SyncRecentQueries()
    {
        RecentQueries.Clear();
        foreach (var q in _settings.RecentQueries.Take(6))
            RecentQueries.Add(q);
    }

    public async Task CompareSelectedTwoAsync()
    {
        if (_currentItem == null) return;
        var picked = _allRevisions.Where(r => r.IsSelected && r.HasManifest).ToList();
        if (picked.Count != 2)
        {
            _ui.ShowMessage("请选择 2 个版本", "请勾选恰好 2 个拥有 Manifest ID 的版本进行对比。");
            return;
        }

        var ordered = picked.OrderBy(r => r.UpdatedAt).ToArray();
        DiffBaseManifest = ordered[0].ManifestId.ToString();
        DiffTargetManifest = ordered[1].ManifestId.ToString();
        SelectedTabIndex = 1;
        await RunDiffAsync();
    }

    public async Task RunDiffAsync()
    {
        ulong itemId;
        if (_currentItem != null)
            itemId = _currentItem.PublishedFileId;
        else if (!WorkshopUrlParser.TryParseId(_queryInput, out itemId))
        {
            _ui.ShowMessage("未选择物品", "请先在顶部查询一个创意工坊物品。");
            return;
        }

        if (!ulong.TryParse(DiffBaseManifest.Trim(), out var baseId) || baseId == 0 ||
            !ulong.TryParse(DiffTargetManifest.Trim(), out var targetId) || targetId == 0)
        {
            _ui.ShowMessage("Manifest ID 无效", "请输入有效的 Base 和 Target Manifest ID。", isError: true);
            return;
        }

        IsDiffBusy = true;
        HasDiffResults = false;
        DiffSummaryText = "正在拉取清单并计算差异…";
        try
        {
            await EnsureConnectedAsync();
            var delta = await _backend.CompareManifestsAsync(itemId, baseId, targetId);
            _allDiffRows = delta.Paths.Select(Cli.DiffPath.Parse).Select(d => new DiffRow(d.Kind, d.Path)).ToList();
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
        IEnumerable<DiffRow> filtered = _allDiffRows;
        if (!string.IsNullOrEmpty(needle))
        {
            filtered = _allDiffRows.Where(r =>
                r.RelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.KindBadge.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                r.Kind.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        DiffRows.Clear();
        foreach (var row in filtered) DiffRows.Add(row);
    }

    public async Task VerifySelectedRevisionAsync()
    {
        if (_currentItem == null) return;
        var row = _allRevisions.FirstOrDefault(r => r.IsSelected && r.HasManifest) ?? _selectedRevision;
        var manifest = row is { HasManifest: true } ? row.ManifestId : _currentItem.HContentFile;
        if (manifest == 0)
        {
            _ui.ShowMessage("无法校验", "当前物品没有有效的 Manifest ID。");
            return;
        }

        var dir = _ui.PickFolder($"选择要校验的本地目录（Manifest {manifest}）", _outputDirectory);
        if (string.IsNullOrWhiteSpace(dir)) return;

        IsBusy = true;
        StatusMessage = $"正在校验 {dir}…";
        try
        {
            await EnsureConnectedAsync();
            var result = await _backend.VerifyRevisionAsync(_currentItem.PublishedFileId, manifest, dir, checkExtraFiles: true);
            if (result.IsValid)
            {
                StatusMessage = $"校验通过：{result.TotalFiles} 个文件全部匹配 Manifest {manifest}";
                _ui.ShowMessage("校验通过", $"共 {result.TotalFiles} 个文件（{Format.Bytes(result.TotalBytes)}），与 Manifest {manifest} 完全一致。");
            }
            else
            {
                var sample = string.Join("\n", result.Differences.Take(8).Select(d => $"• [{d.Kind}] {d.RelativePath}"));
                if (result.Differences.Count > 8) sample += $"\n…另有 {result.Differences.Count - 8} 项差异";
                StatusMessage = $"校验发现差异：{result.DamagedOrMissingFiles} 缺失/损坏，{result.ExtraFiles} 多余";
                _ui.ShowMessage("校验发现差异", $"缺失/损坏：{result.DamagedOrMissingFiles} 个，多余：{result.ExtraFiles} 个\n\n{sample}", isError: true);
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
        if (!WorkshopUrlParser.TryParseId(_queryInput, out var id))
        {
            _ui.ShowMessage("输入无效", "请在顶部输入框粘贴 Steam 创意工坊合集链接或数字 ID。", isError: true);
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
            CollectionItems.Add(new CollectionItemRow(i + 1, col.ChildItems[i]));
        CollectionSummaryText = $"{col.Title}（AppID {col.ConsumerAppId}，共 {col.Children.Count} 项，已加载详情 {col.ChildItems.Count} 项）";
        EnqueueCollectionSelectedCommand.RaiseCanExecuteChanged();
        StatusMessage = $"合集已加载：{col.Title}（{col.ChildItems.Count} 项）";
    }

    public void EnqueueSelectedCollectionItems()
    {
        var selected = CollectionItems.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0)
        {
            _ui.ShowMessage("未选择条目", "请至少勾选一个合集条目。");
            return;
        }

        foreach (var item in selected)
            EnqueueSingle(item.Details, null, item.Details.TimeUpdated);

        StatusMessage = $"已将合集中的 {selected.Count} 项加入下载队列";
        SelectedTabIndex = 3;
    }

    public DownloadTaskRow EnqueueSingle(WorkshopItemDetails details, ulong? manifestId, DateTimeOffset updatedAt)
    {
        var baseDir = string.IsNullOrWhiteSpace(_outputDirectory) ? _settings.OutputDirectory : _outputDirectory;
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

        var row = new DownloadTaskRow(req, details.Title, effectiveManifest);
        DownloadQueue.Add(row);
        _ = RunDownloadTaskAsync(row);
        return row;
    }

    private async Task RunDownloadTaskAsync(DownloadTaskRow row)
    {
        var cts = new CancellationTokenSource();
        row.Cts = cts;
        var gate = _queueGate;
        var acquired = false;
        try
        {
            await gate.WaitAsync(cts.Token);
            acquired = true;
            _dispatcher.Post(() =>
            {
                row.State = DownloadTaskState.Running;
                row.Phase = "connecting";
                ActiveDownloadCount++;
            });

            await EnsureConnectedAsync();
            var progress = new Progress<DownloadProgress>(p => _dispatcher.Post(() => row.ApplyProgress(p)));
            var results = await _backend.DownloadBatchAsync([row.Request], progress, cts.Token);
            var done = results[0];
            _dispatcher.Post(() =>
            {
                row.ApplyResult(done);
                StatusMessage = $"下载完成：{done.Title} -> {done.OutputPath}";
            });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _dispatcher.Post(() => row.State = DownloadTaskState.Cancelled);
        }
        catch (WorkshopException ex) when (ex.Kind is WorkshopErrorKind.Cancelled or WorkshopErrorKind.AuthCancelled)
        {
            _dispatcher.Post(() => row.State = DownloadTaskState.Cancelled);
        }
        catch (Exception ex)
        {
            _dispatcher.Post(() =>
            {
                row.ErrorMessage = ex.Message;
                row.State = DownloadTaskState.Failed;
                StatusMessage = $"下载失败（{row.Title}）：{ex.Message}";
            });
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
                _dispatcher.Post(() => ActiveDownloadCount = Math.Max(0, ActiveDownloadCount - 1));
            }
            cts.Dispose();
            row.Cts = null;
        }
    }

    public void CancelTask(DownloadTaskRow? row)
    {
        if (row == null || !row.CanCancel) return;
        try { row.Cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void RetryTask(DownloadTaskRow? row)
    {
        if (row == null || !row.CanRetry) return;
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

    internal void BrowseOutputDirectory()
    {
        var picked = _ui.PickFolder("选择下载输出目录", _outputDirectory);
        if (string.IsNullOrWhiteSpace(picked)) return;
        OutputDirectory = picked;
        _settings.OutputDirectory = picked;
        try
        {
            _settingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            HandleError("保存输出目录失败", ex);
        }
    }

    internal async Task ToggleAuthAsync()
    {
        if (_backend.AuthStatus.IsLoggedIn && !_backend.AuthStatus.IsAnonymous)
        {
            if (!_ui.Confirm("退出 Steam 账号", "是否清除本机保存的登录凭据（DPAPI）并切换回匿名模式？"))
                return;
            try
            {
                _backend.ForgetSavedLogin();
                await _backend.LogoutAsync();
                RefreshAuthDisplay();
                StatusMessage = "已退出 Steam 登录并清除本机凭据";
            }
            catch (Exception ex)
            {
                HandleError("退出登录失败", ex);
            }
            return;
        }

        try
        {
            if (await _ui.ShowLoginDialogAsync())
            {
                RefreshAuthDisplay();
                StatusMessage = $"已登录 Steam：{_backend.AuthStatus.AccountName}";
            }
        }
        catch (Exception ex)
        {
            HandleError("打开登录窗口失败", ex);
        }
    }

    private async Task OpenSettingsAsync()
    {
        try
        {
            if (!await _ui.ShowSettingsDialogAsync()) return;
            _settings = _settingsStore.Load();
            OutputDirectory = _settings.OutputDirectory;
            _queueGate = new SemaphoreSlim(_settings.ConcurrentDownloads, _settings.ConcurrentDownloads);
            StatusMessage = "设置已保存（代理/数据目录更改将在下次重启后完全生效）";
        }
        catch (Exception ex)
        {
            HandleError("保存或重载设置失败", ex);
        }
    }

    private void RaiseItemCommandState()
    {
        FetchAllHistoryCommand.RaiseCanExecuteChanged();
        RefreshHistoryCommand.RaiseCanExecuteChanged();
        ExportHistoryCommand.RaiseCanExecuteChanged();
        DownloadSelectedRevisionsCommand.RaiseCanExecuteChanged();
        DownloadSingleRevisionCommand.RaiseCanExecuteChanged();
        DownloadLatestCommand.RaiseCanExecuteChanged();
        CompareSelectedRevisionsCommand.RaiseCanExecuteChanged();
        VerifyLocalDirCommand.RaiseCanExecuteChanged();
        CopyItemIdCommand.RaiseCanExecuteChanged();
        CopyManifestCommand.RaiseCanExecuteChanged();
        CopySelectedManifestCommand.RaiseCanExecuteChanged();
        OpenItemUrlCommand.RaiseCanExecuteChanged();
        RunDiffCommand.RaiseCanExecuteChanged();
    }

    private void HandleError(string title, Exception ex)
    {
        StatusMessage = $"{title}：{ex.Message}";
        _ui.ShowMessage(title, ex.Message, isError: true);
    }
}
