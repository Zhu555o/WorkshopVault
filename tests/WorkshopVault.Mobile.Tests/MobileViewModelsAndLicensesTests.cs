using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;
using WorkshopVault.Mobile.Core.Auth;
using WorkshopVault.Mobile.Core.Services;
using WorkshopVault.Mobile.Core.Storage;
using WorkshopVault.Mobile.Core.ViewModels;
using Xunit;

namespace WorkshopVault.Mobile.Tests;

public sealed class MobileViewModelsAndLicensesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "wv-mobile-vm-tests-" + Guid.NewGuid().ToString("N"));

    public MobileViewModelsAndLicensesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task MobileMainViewModel_QueryHistoryDiffSelectionPreservationAndCollectionFlow()
    {
        var backend = new FakeMobileBackend();
        var item = FakeMobileBackend.MakeItem(2009463077, "Harmony", 222222222222222222);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId,
            222222222222222222,
            item.TimeUpdated,
            0,
            null,
            2,
            [
                new WorkshopRevision(222222222222222222, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), 1781481600, "[b]v3.0[/b]", "v3.0", IsCurrent: true),
                new WorkshopRevision(111111111111111111, new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero), 1768003200, "v2.0 hotfix", "v2.0 hotfix", IsCurrent: false)
            ],
            DateTimeOffset.UtcNow,
            FromCache: false,
            Indexed: true,
            Stale: false);

        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        await using var vm = new MobileMainViewModel(backend, store, settings, ui);

        vm.QueryInput = "https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077";
        await vm.QueryAsync();

        Assert.True(vm.HasCurrentItem);
        Assert.Equal("Harmony", vm.ItemTitle);
        Assert.Equal(2, vm.Revisions.Count);
        Assert.Equal(2, vm.AvailableManifestIds.Count);
        Assert.Equal("222222222222222222", vm.DiffTargetManifest);

        // Set explicit Base & Target before refreshing history and verify BOTH survive AvailableManifestIds refresh!
        vm.DiffBaseManifest = "111111111111111111";
        vm.DiffTargetManifest = "222222222222222222";
        await vm.LoadHistoryAsync(forceRefresh: true, full: true);

        Assert.Equal("111111111111111111", vm.DiffBaseManifest);
        Assert.Equal("222222222222222222", vm.DiffTargetManifest);

        // Run diff and filter results.
        await vm.RunDiffAsync();
        Assert.True(vm.HasDiffResults);
        Assert.Equal(1, vm.DiffAddedCount);
        Assert.Equal(1, vm.DiffModifiedCount);
        Assert.Equal(1, vm.DiffRemovedCount);
        Assert.Equal(3, vm.DiffRows.Count);

        vm.DiffFilterText = "Assemblies";
        Assert.Single(vm.DiffRows);
        Assert.Equal("modified", vm.DiffRows[0].Kind);
        Assert.Equal("修改", vm.DiffRows[0].KindBadge);

        // Local history search.
        vm.HistorySearchText = "hotfix";
        Assert.Single(vm.Revisions);
        Assert.Equal(111111111111111111UL, vm.Revisions[0].ManifestId);
        vm.HistorySearchText = "";
        Assert.Equal(2, vm.Revisions.Count);

        // Verify local download via prompt.
        ui.NextPromptResult = Path.Combine(_tempDir, "downloads", "2009463077");
        await vm.VerifyRevisionAsync();
        Assert.Contains(ui.Alerts, a => a.Title == "校验通过");
    }

    [Fact]
    public async Task MobileMainViewModel_DownloadQueueAndSafExportAndErrorBanner()
    {
        var backend = new FakeMobileBackend();
        var item = FakeMobileBackend.MakeItem(123456, "TestMod", 987654321UL);
        backend.Items[item.PublishedFileId] = item;

        // Materialize real files during download so SAF export exercises actual filesystem copy.
        var downloadedFolder = Path.Combine(_tempDir, "downloads", "123456-987654321");
        backend.DownloadHandler = async (req, progress, ct) =>
        {
            Directory.CreateDirectory(Path.Combine(downloadedFolder, "Defs"));
            await File.WriteAllTextAsync(Path.Combine(downloadedFolder, "Defs", "Thing.xml"), "<Defs />", ct);
            progress?.Report(new DownloadProgress(req.PublishedFileId, "complete", 8, 8, 0, 0, 1, 1, 50, 0, 0, 10));
            return new DownloadResult(req.PublishedFileId, 294100, 294100, 987654321UL, "TestMod", DateTimeOffset.UtcNow, downloadedFolder, null, 8, 8, 0, 0, 1, 1, 50, 0, 0, 10, false);
        };

        var safRoot = new SafExportServiceTests.FakeSafDocumentTree("Download", "content://tree/download");
        var ui = new FakeMobileUiServices(_tempDir) { NextExportFolder = safRoot };
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        await using var vm = new MobileMainViewModel(backend, store, settings, ui);

        var task = vm.EnqueueSingle(item, 987654321UL, item.TimeUpdated);

        // Wait for async download task to finish.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsDone && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        Assert.Equal(MobileDownloadStatus.Completed, task.Status);
        Assert.True(task.IsCompleted);
        Assert.True(task.CanExport);
        Assert.Equal(downloadedFolder, task.OutputDirectory);
        Assert.Equal(100, task.ProgressPercent);

        // Export completed task to SAF shared folder!
        var exportResult = await vm.ExportTaskAsync(task);
        Assert.NotNull(exportResult);
        Assert.Equal(1, exportResult!.FilesExported);
        Assert.Equal(8, exportResult.BytesExported);
        Assert.True(safRoot.Subdirectories.ContainsKey("123456-987654321"));
        Assert.True(safRoot.Subdirectories["123456-987654321"].Subdirectories["Defs"].Files.ContainsKey("Thing.xml"));
        Assert.Contains("已导出 1 个文件", task.ExportStatusText);

        // Error banner on failed query.
        vm.QueryInput = "999999999";
        await vm.QueryAsync();
        Assert.True(vm.HasErrorBanner);
        Assert.Contains("查询失败", vm.ErrorBannerText);
        vm.DismissErrorBannerCommand.Execute(null);
        Assert.False(vm.HasErrorBanner);
    }

    [Fact]
    public async Task MobileMainViewModel_DisconnectedAuthenticatedSession_NeverDowngradesToAnonymous()
    {
        var backend = new FakeMobileBackend
        {
            AuthStatus = new SteamAuthStatus(
                IsLoggedIn: false,
                IsAnonymous: false,
                AccountName: "private_user",
                SteamId: 76561198000000009,
                CellId: 1,
                HasSavedLogin: false,
                SavedAccountName: null)
        };
        backend.Items[555] = FakeMobileBackend.MakeItem(555, "PrivateMod", 777UL);

        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        await using var vm = new MobileMainViewModel(backend, store, settings, ui);

        vm.QueryInput = "555";
        await vm.QueryAsync();

        Assert.Equal(0, backend.ConnectAnonymousCalls);
        Assert.True(vm.HasErrorBanner);
        Assert.Contains("匿名", vm.ErrorBannerText);
    }

    [Fact]
    public async Task MobileLoginViewModel_BackendName_Qr_PasswordGuard_Cancel_RememberMe_And_Logout()
    {
        var backend = new FakeMobileBackend
        {
            CredentialBackendName = AndroidKeystoreCredentialStore.DefaultBackendName
        };
        var ui = new FakeMobileUiServices(_tempDir)
        {
            NextPromptResult = "ABC12",
            ConfirmResult = true
        };

        var loginVm = new MobileLoginViewModel(backend, ui);

        Assert.Equal(AndroidKeystoreCredentialStore.DefaultBackendName, loginVm.CredentialBackendName);
        Assert.Contains(AndroidKeystoreCredentialStore.DefaultBackendName, loginVm.RememberLabel);
        Assert.True(loginVm.RememberMe);

        // QR login produces valid PNG bytes.
        await loginVm.StartQrLoginAsync();
        Assert.True(loginVm.LoginSucceeded);
        Assert.True(loginVm.HasQrImage);
        Assert.NotNull(loginVm.QrPngBytes);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], loginVm.QrPngBytes![..4]);
        Assert.Equal(1, backend.LoginQrCalls);

        // Logout clears credentials and logs out.
        await loginVm.LogoutAsync();
        Assert.True(backend.ForgetCalled);
        Assert.Equal(1, backend.LogoutCalls);
        Assert.False(loginVm.IsAccountLoggedIn);

        // Password + Steam Guard via PromptAsync; Password is cleared afterwards.
        loginVm.SwitchMode(isQr: false);
        Assert.True(loginVm.IsCredentialMode);
        loginVm.Username = "steamuser";
        loginVm.Password = "super-secret-password";
        loginVm.RememberMe = false;

        await loginVm.StartCredentialLoginAsync();
        Assert.True(loginVm.LoginSucceeded);
        Assert.Equal("", loginVm.Password);
        Assert.Equal(1, backend.LoginCredCalls);
        Assert.False(backend.SavedLogin);

        // CancelActive cancels in-flight QR login cleanly.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.QrLoginDelayHandler = async ct =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        };

        var qrTask = loginVm.StartQrLoginAsync();
        await started.Task;
        Assert.True(loginVm.IsBusy);
        loginVm.CancelActive();
        await qrTask;

        Assert.False(loginVm.IsBusy);
        Assert.Contains("已取消", loginVm.StatusText);
    }

    [Fact]
    public async Task MobileSettingsViewModel_EnforcesStrictHttpsOnlyExternalUrlsAndSavesSettings()
    {
        var backend = new FakeMobileBackend();
        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        var vm = new MobileSettingsViewModel(store, backend, settings, ui);

        // Reject insecure / control-char / non-HTTPS URLs without calling platform launcher.
        string[] rejected =
        [
            "",
            "   ",
            "http://github.com/Zhu555o/WorkshopVault",
            "file:///etc/passwd",
            "javascript:alert(1)",
            "https://github.com/Zhu555o/WorkshopVault\r\nInjected",
            "https://github.com/Zhu555o/WorkshopVault\0",
            "https://",
            "ftp://example.com/file"
        ];

        foreach (var bad in rejected)
        {
            Assert.False(MobileSettingsViewModel.TryValidateHttpsUrl(bad, out _, out _));
            Assert.False(await vm.TryOpenExternalHttpsUrlAsync(bad));
        }
        Assert.Empty(ui.OpenedUrls);

        // Accept valid HTTPS URL.
        Assert.True(await vm.TryOpenExternalHttpsUrlAsync(MobileSettingsViewModel.RepositoryUrl));
        Assert.Single(ui.OpenedUrls);
        Assert.Equal(MobileSettingsViewModel.RepositoryUrl, ui.OpenedUrls[0]);

        // Copy repository link.
        await vm.CopyRepositoryLinkAsync();
        Assert.Equal(MobileSettingsViewModel.RepositoryUrl, ui.CopiedText);

        // Reject invalid proxy, accept valid settings save.
        vm.ProxyUrl = "not-a-proxy";
        Assert.False(vm.TrySave(out _));
        Assert.True(vm.HasValidationError);

        vm.ProxyUrl = "http://127.0.0.1:7890";
        vm.ConcurrentDownloads = 4;
        Assert.True(vm.TrySave(out var saved));
        Assert.NotNull(saved);
        Assert.Equal(4, saved!.ConcurrentDownloads);
        Assert.Equal("http://127.0.0.1:7890", saved.ProxyUrl);
        Assert.False(vm.HasValidationError);

        // Storage note & history cache clear.
        Assert.Contains("SAF", vm.PlatformStorageNote);
        vm.ClearHistoryCache();
        Assert.Contains("3", vm.CacheStatusText);
    }

    [Fact]
    public async Task MobileSettingsViewModel_PreserveTimestamps_DefaultsTruePersistsAndForwardsToDownloadRequest()
    {
        var backend = new FakeMobileBackend();
        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings-ts.json"));
        var vm = new MobileSettingsViewModel(store, backend, new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") }, ui);

        Assert.True(vm.PreserveTimestamps);

        vm.PreserveTimestamps = false;
        Assert.True(vm.TrySave(out var saved));
        Assert.NotNull(saved);
        Assert.False(saved!.PreserveTimestamps);
        Assert.False(store.Load().PreserveTimestamps);

        var reloaded = new MobileSettingsViewModel(store, backend, store.Load(), ui);
        Assert.False(reloaded.PreserveTimestamps);

        var item = FakeMobileBackend.MakeItem(123456, "TestMod", 987654321UL);
        await using var mainVm = new MobileMainViewModel(backend, store, new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") }, ui);
        Assert.True(mainVm.EnqueueSingle(item, 987654321UL, item.TimeUpdated).Request.PreserveTimestamps);

        mainVm.ApplyUpdatedSettings(saved);
        Assert.False(mainVm.EnqueueSingle(item, 987654321UL, item.TimeUpdated).Request.PreserveTimestamps);
    }

    [Fact]
    public void EmbeddedLicenses_ContainAll13RequiredComplianceMarkers()
    {
        var full = LicenseTextProvider.Full();
        Assert.True(full.Length > 30_000, $"Expected full bundled license text > 30,000 chars, got {full.Length}.");

        string[] requiredMarkers =
        [
            "MITNC-1.1",
            "Copyright (c) 2026 Zhu555o",
            "Touman Lin",
            "SteamKit2",
            "LICENSE.txt",
            "apache-2.0.txt",
            "dotnet.txt",
            "lgpl-2.1.txt",
            "qrcoder.txt",
            "rimarcho-mit.txt",
            "sources.txt",
            "steamkit.txt",
            "zstdsharp.txt"
        ];

        Assert.Equal(13, requiredMarkers.Length);
        foreach (var marker in requiredMarkers)
        {
            Assert.Contains(marker, full, StringComparison.Ordinal);
        }

        // Verify Android MAUI & DocumentFile upstream entries are embedded from notices/sources.txt.
        Assert.Contains("Microsoft.Maui.Controls", full, StringComparison.Ordinal);
        Assert.Contains("Xamarin.AndroidX.DocumentFile 1.1.0.4", full, StringComparison.Ordinal);
        Assert.Contains("AndroidX DocumentFile", full, StringComparison.Ordinal);

        // Verify SettingsViewModel surfaces the exact same embedded license bundle.
        var backend = new FakeMobileBackend();
        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var vm = new MobileSettingsViewModel(store, backend, new AppSettings(), ui);
        Assert.Equal(full, vm.FullLicensesText);
    }

    [Fact]
    public async Task MobileMainViewModel_DiffManifestSettersCoalesceNull_AndRunDiffDoesNotThrow()
    {
        var backend = new FakeMobileBackend();
        var item = FakeMobileBackend.MakeItem(2009463077, "Harmony", 222222222222222222);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId,
            222222222222222222,
            item.TimeUpdated,
            0,
            null,
            1,
            [
                new WorkshopRevision(222222222222222222, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), 1781481600, "v3.0", "v3.0", IsCurrent: true)
            ],
            DateTimeOffset.UtcNow,
            FromCache: false,
            Indexed: true,
            Stale: false);

        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        await using var vm = new MobileMainViewModel(backend, store, settings, ui);

        vm.QueryInput = "2009463077";
        await vm.QueryAsync();

        // Simulate MAUI Picker pushing null back into non-nullable manifest properties.
        vm.DiffBaseManifest = null!;
        vm.DiffTargetManifest = null!;
        Assert.Equal(string.Empty, vm.DiffBaseManifest);
        Assert.Equal(string.Empty, vm.DiffTargetManifest);

        // RunDiffAsync must fail gracefully with validation alert rather than NullReferenceException.
        await vm.RunDiffAsync();
        Assert.Contains(ui.Alerts, a => a.Title == "Manifest ID 无效");
        Assert.False(vm.HasDiffResults);

        // Manual manifest IDs not present in AvailableManifestIds must survive history refresh and run diff.
        vm.DiffBaseManifest = "333333333333333333";
        vm.DiffTargetManifest = "444444444444444444";
        await vm.LoadHistoryAsync(forceRefresh: true, full: true);
        Assert.Equal("333333333333333333", vm.DiffBaseManifest);
        Assert.Equal("444444444444444444", vm.DiffTargetManifest);

        await vm.RunDiffAsync();
        Assert.True(vm.HasDiffResults);
    }

    [Fact]
    public async Task MobileLoginViewModel_AnonymousOrCorruptKeystore_AllowsExplicitCredentialClear()
    {
        var backend = new FakeMobileBackend
        {
            CredentialBackendName = AndroidKeystoreCredentialStore.DefaultBackendName,
            // Simulate corrupt Keystore blob where Load() returns null so HasSavedLogin() == false while anonymous.
            SavedLogin = false,
            SavedAccount = null,
            AuthStatus = new SteamAuthStatus(false, true, null, 0, 0, false, null)
        };
        var ui = new FakeMobileUiServices(_tempDir) { ConfirmResult = true };

        var loginVm = new MobileLoginViewModel(backend, ui);

        Assert.False(loginVm.IsAccountLoggedIn);
        Assert.Equal("清除已保存凭据", loginVm.LogoutActionText);
        Assert.True(loginVm.LogoutCommand.CanExecute(null));

        await loginVm.LogoutCommand.ExecuteAsync();
        Assert.True(backend.ForgetCalled);
        Assert.Equal(1, backend.LogoutCalls);
        Assert.Contains("已清除", loginVm.StatusText);

        // After signing in, label switches to "退出登录" and remains executable.
        await loginVm.StartQrLoginAsync();
        Assert.True(loginVm.IsAccountLoggedIn);
        Assert.Equal("退出登录", loginVm.LogoutActionText);
        Assert.True(loginVm.LogoutCommand.CanExecute(null));
    }

    [Fact]
    public async Task MobileAsyncCommand_RoutesExceptionsToOnErrorAndResetsIsRunning()
    {
        Exception? captured = null;
        var cmd = new MobileAsyncCommand(
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            },
            onError: ex => captured = ex);

        await cmd.ExecuteAsync();

        Assert.NotNull(captured);
        Assert.IsType<InvalidOperationException>(captured);
        Assert.False(cmd.IsRunning);
        Assert.True(cmd.CanExecute(null));
    }

    [Fact]
    public async Task MobileMainViewModel_CollectionLoadSelectBatchEnqueueAndCancelDispose()
    {
        var backend = new FakeMobileBackend();
        var item1 = FakeMobileBackend.MakeItem(1001, "Mod One", 11111UL);
        var item2 = FakeMobileBackend.MakeItem(1002, "Mod Two", 22222UL);
        backend.Collections[9000] = new CollectionDetails(
            9000,
            294100,
            "My Modpack",
            "Pack desc",
            76561198000000000,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            WorkshopVisibility.Public,
            "",
            [1001, 1002],
            [item1, item2]);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.DownloadHandler = async (req, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new DownloadResult(req.PublishedFileId, 294100, 294100, 11111UL, "Mod One", DateTimeOffset.UtcNow, req.OutputDirectory, null, 1, 1, 0, 0, 1, 1, 1, 0, 0, 1, false);
        };

        var ui = new FakeMobileUiServices(_tempDir);
        var store = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_tempDir, "downloads") };
        var vm = new MobileMainViewModel(backend, store, settings, ui);

        vm.QueryInput = "9000";
        await vm.LoadCollectionFromInputAsync();
        Assert.Equal(2, vm.CollectionItems.Count);
        Assert.True(vm.HasCollectionItems);

        vm.UnselectAllCollectionCommand.Execute(null);
        Assert.All(vm.CollectionItems, c => Assert.False(c.IsSelected));

        vm.CollectionItems[0].IsSelected = true;
        await vm.EnqueueSelectedCollectionItemsAsync();
        Assert.Single(vm.DownloadQueue);

        await started.Task;
        var task = vm.DownloadQueue[0];
        Assert.True(task.CanCancel);
        vm.CancelDownloadCommand.Execute(task);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsDone && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        Assert.Equal(MobileDownloadStatus.Cancelled, task.Status);
        Assert.True(task.CanRetry);
        Assert.False(task.CanExport);

        // Idempotent DisposeAsync.
        await vm.DisposeAsync();
        await vm.DisposeAsync();
    }

    private sealed class FakeMobileBackend : IWorkshopBackend
    {
        public WorkshopOptions Options { get; set; } = new() { DataDirectory = Path.Combine(Path.GetTempPath(), "wv-mobile-test-" + Guid.NewGuid().ToString("N")) };
        public SteamAuthStatus AuthStatus { get; set; } = new(false, true, null, 0, 0, false, null);
        public SteamAuthStatus SessionStatus => AuthStatus;
        public string? CredentialBackendName { get; set; } = AndroidKeystoreCredentialStore.DefaultBackendName;
        public bool SavedLogin { get; set; }
        public string? SavedAccount { get; set; }
        public int ConnectAnonymousCalls { get; private set; }
        public int LoginQrCalls { get; private set; }
        public int LoginCredCalls { get; private set; }
        public int LogoutCalls { get; private set; }
        public bool ForgetCalled { get; private set; }
        public Func<CancellationToken, Task>? QrLoginDelayHandler { get; set; }
        public Func<DownloadRequest, IProgress<DownloadProgress>?, CancellationToken, Task<DownloadResult>>? DownloadHandler { get; set; }

        public Dictionary<ulong, WorkshopItemDetails> Items { get; } = [];
        public Dictionary<ulong, CollectionDetails> Collections { get; } = [];
        public Dictionary<ulong, WorkshopHistoryPage> Histories { get; } = [];

        public bool HasSavedLogin() => SavedLogin;
        public string? GetSavedAccountName() => SavedAccount;
        public bool ForgetSavedLogin() { ForgetCalled = true; var had = SavedLogin; SavedLogin = false; SavedAccount = null; return had; }

        public Task ConnectAnonymousAsync(CancellationToken ct = default)
        {
            ConnectAnonymousCalls++;
            AuthStatus = AuthStatus with { IsLoggedIn = true, IsAnonymous = true, AccountName = null };
            return Task.CompletedTask;
        }

        public Task LoginWithSavedAsync(CancellationToken ct = default)
        {
            AuthStatus = new(true, false, SavedAccount ?? "saveduser", 76561198000000001, 1, true, SavedAccount ?? "saveduser");
            return Task.CompletedTask;
        }

        public async Task LoginWithQrAsync(ILoginPrompt prompt, bool remember, CancellationToken ct = default)
        {
            LoginQrCalls++;
            await prompt.OnQrCodeAsync("https://s.team/q/1/999999", ct);
            if (QrLoginDelayHandler != null)
                await QrLoginDelayHandler(ct);
            await prompt.OnQrClosedAsync(ct);
            AuthStatus = new(true, false, "qruser", 76561198000000002, 1, remember, remember ? "qruser" : null);
            if (remember) { SavedLogin = true; SavedAccount = "qruser"; }
        }

        public Task LoginWithPasswordPromptAsync(string username, Func<string> readPassword, ILoginPrompt prompt, bool remember, CancellationToken ct = default) =>
            LoginWithCredentialsAsync(username, readPassword(), prompt, remember, ct);

        public async Task LoginWithCredentialsAsync(string username, string password, ILoginPrompt prompt, bool remember, CancellationToken ct = default)
        {
            LoginCredCalls++;
            _ = await prompt.GetDeviceCodeAsync(false, ct);
            AuthStatus = new(true, false, username, 76561198000000003, 1, remember, remember ? username : null);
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
            if (!Items.TryGetValue(id, out var d))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"Item {id} not found.", publishedFileId: id);
            return Task.FromResult(d);
        }

        public Task<IReadOnlyDictionary<ulong, WorkshopItemDetails>> GetDetailsBatchAsync(IReadOnlyCollection<ulong> ids, bool includeChildren = false, CancellationToken ct = default)
        {
            var map = new Dictionary<ulong, WorkshopItemDetails>();
            foreach (var id in ids)
                if (Items.TryGetValue(id, out var d)) map[id] = d;
            return Task.FromResult<IReadOnlyDictionary<ulong, WorkshopItemDetails>>(map);
        }

        public Task<CollectionDetails> GetCollectionDetailsAsync(ulong collectionId, bool includeItemDetails = true, CancellationToken ct = default)
        {
            if (!Collections.TryGetValue(collectionId, out var col))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"Collection {collectionId} not found.", publishedFileId: collectionId);
            return Task.FromResult(col);
        }

        public Task<WorkshopHistoryPage> GetChangeHistoryPageAsync(ulong id, uint offset, uint count, CancellationToken ct = default)
        {
            if (!Histories.TryGetValue(id, out var page))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"History {id} not found.", publishedFileId: id);
            return Task.FromResult(HistoryCache.SlicePage(page, offset, count));
        }

        public Task<WorkshopHistoryPage> GetFullChangeHistoryAsync(ulong id, bool forceRefresh, IProgress<(uint Fetched, uint Total)>? progress = null, CancellationToken ct = default)
        {
            if (!Histories.TryGetValue(id, out var page))
                throw new WorkshopException(WorkshopErrorKind.NotFound, $"History {id} not found.", publishedFileId: id);
            progress?.Report(((uint)page.Rows.Count, page.Total));
            return Task.FromResult(page with { Indexed = true, FromCache = !forceRefresh });
        }

        public HistorySearchResult SearchCachedHistory(ulong id, HistorySearchQuery query)
        {
            var page = Histories[id];
            var filtered = HistoryCache.FilterRows(page.Rows, query);
            return new HistorySearchResult(id, filtered.Count, query.Offset, filtered.Skip(query.Offset).Take(query.Limit).ToArray(), page.FetchedAt, false);
        }

        public Task<ManifestDelta> CompareManifestsAsync(ulong id, ulong baseManifestId, ulong targetManifestId, uint? appIdOverride = null, int? maxPaths = null, CancellationToken ct = default) =>
            Task.FromResult(new ManifestDelta(id, baseManifestId, targetManifestId, 1, 1, 1, 4096, ["+ new.xml", "~ Assemblies/Mod.dll", "- old.txt"], false));

        public async Task<IReadOnlyList<DownloadResult>> DownloadBatchAsync(IReadOnlyCollection<DownloadRequest> requests, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
        {
            var list = new List<DownloadResult>(requests.Count);
            foreach (var req in requests)
            {
                if (DownloadHandler != null)
                {
                    list.Add(await DownloadHandler(req, progress, ct));
                    continue;
                }
                var manifest = req.ManifestId ?? 999UL;
                list.Add(new DownloadResult(req.PublishedFileId, 294100, 294100, manifest, "Item", DateTimeOffset.UtcNow, Path.Combine(req.OutputDirectory, $"{req.PublishedFileId}-{manifest}"), null, 1024, 1024, 0, 0, 1, 1, 50, 0, 0, 10, false));
            }
            return list;
        }

        public Task<VerifyResult> VerifyRevisionAsync(ulong id, ulong manifestId, string folderPath, uint? appIdOverride = null, bool checkExtraFiles = true, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new VerifyResult(id, manifestId, folderPath, 2, 1024, 1024, 0, 0, []));

        public int ClearHistoryCache() => 3;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public static WorkshopItemDetails MakeItem(ulong id, string title, ulong manifest, uint appId = 294100) =>
            new(id, appId, appId, title, "[b]Bold[/b] desc", 76561198000000000, 123456,
                new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
                WorkshopVisibility.Public, false, 0, ["Mod"], [], "", manifest, "", "", 1);
    }

    private sealed class FakeMobileUiServices(string rootDir) : IMobileUiServices
    {
        public bool ConfirmResult { get; set; } = true;
        public string? NextPromptResult { get; set; }
        public ISafDocumentTree? NextExportFolder { get; set; }
        public string? CopiedText { get; private set; }
        public List<string> OpenedUrls { get; } = [];
        public List<(string Title, string Message)> Alerts { get; } = [];

        public void RunOnUiThread(Action action) => action();
        public Task ShowAlertAsync(string title, string message, string cancel = "确定")
        {
            Alerts.Add((title, message));
            return Task.CompletedTask;
        }
        public Task<bool> ConfirmAsync(string title, string message, string accept = "确定", string cancel = "取消") =>
            Task.FromResult(ConfirmResult);
        public Task<string?> PromptAsync(string title, string message, string? placeholder = null, bool isPassword = false) =>
            Task.FromResult(NextPromptResult);
        public Task CopyTextAsync(string text)
        {
            CopiedText = text;
            return Task.CompletedTask;
        }
        public Task<bool> OpenExternalHttpsUrlAsync(string url)
        {
            OpenedUrls.Add(url);
            return Task.FromResult(true);
        }
        public Task<ISafDocumentTree?> PickExportFolderAsync(CancellationToken ct = default) =>
            Task.FromResult(NextExportFolder);
        public string GetDefaultPrivateDownloadDirectory() => Path.Combine(rootDir, "downloads");
        public string GetDefaultAppDataDirectory() => Path.Combine(rootDir, "data");
        public string GetPlatformStorageNote() => "Android 应用私有目录下载，完成后通过 SAF 导出到共享目录。";
    }
}
