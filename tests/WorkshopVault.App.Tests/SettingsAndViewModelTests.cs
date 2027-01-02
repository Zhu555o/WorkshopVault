using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WorkshopVault.App.Settings;
using WorkshopVault.App.ViewModels;
using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.App.Tests;

public sealed class SettingsAndViewModelTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-view-models-");

    public void Dispose() => _root.Delete(recursive: true);

    private FakeWorkshopBackend CreateBackend() => new()
    {
        Options = new WorkshopOptions { DataDirectory = _root.FullName }
    };

    [Fact]
    public void SettingsStore_RoundTripsAndNormalizes()
    {
        var temp = _root.CreateSubdirectory("roundtrip");
        try
        {
            var path = Path.Combine(temp.FullName, "settings.json");
            var store = new SettingsStore(path);
            var s = new AppSettings
            {
                OutputDirectory = "D:\\Mods",
                FolderTemplate = "{appid}/{id}-{manifest}",
                ConcurrentDownloads = 99,
                MaxDownloadGb = -5,
                ProxyUrl = " http://127.0.0.1:7890 ",
                WriteMetadataSidecar = false
            };
            store.Save(s);
            var loaded = store.Load();
            Assert.Equal("D:\\Mods", loaded.OutputDirectory);
            Assert.Equal("{appid}/{id}-{manifest}", loaded.FolderTemplate);
            Assert.Equal(AppSettings.MaxConcurrency, loaded.ConcurrentDownloads);
            Assert.True(loaded.MaxDownloadGb > 0);
            Assert.Equal("http://127.0.0.1:7890", loaded.ProxyUrl);
            Assert.False(loaded.WriteMetadataSidecar);
            Assert.True(loaded.PreserveTimestamps);
            Assert.Null(store.LastError);

            // Older settings.json without preserveTimestamps defaults to true.
            File.WriteAllText(path, """{"outputDirectory":"D:\\LegacyMods","writeMetadataSidecar":true}""");
            var legacyLoaded = store.Load();
            Assert.True(legacyLoaded.PreserveTimestamps);
            Assert.Null(store.LastError);

            // Explicit false round-trips cleanly.
            legacyLoaded.PreserveTimestamps = false;
            store.Save(legacyLoaded);
            Assert.False(store.Load().PreserveTimestamps);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void SettingsViewModel_ValidatesProxyAndPreviewsTemplate()
    {
        var backend = CreateBackend();
        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var vm = new SettingsViewModel(store, backend, new AppSettings { OutputDirectory = "C:\\Out", FolderTemplate = "{appid}/{id}-{title}-{manifest}" });
        Assert.True(vm.PreserveTimestamps);
        Assert.Contains("294100", vm.TemplatePreview);
        Assert.Contains("Harmony", vm.TemplatePreview);

        vm.ProxyUrl = "ftp://invalid";
        Assert.False(vm.TrySave());
        Assert.NotNull(vm.ValidationError);

        vm.ProxyUrl = "http://127.0.0.1:7890";
        vm.PreserveTimestamps = false;
        Assert.True(vm.TrySave());
        Assert.False(store.Load().PreserveTimestamps);
        vm.ClearHistoryCache();
        Assert.Contains("3", vm.CacheStatusText);

        // MainViewModel forwards PreserveTimestamps from settings to DownloadRequest.
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        var defaultMain = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath() }, new FakeUiServices());
        Assert.True(defaultMain.EnqueueSingle(item, 9001, item.TimeUpdated).Request.PreserveTimestamps);
        var optOutMain = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath(), PreserveTimestamps = false }, new FakeUiServices());
        Assert.False(optOutMain.EnqueueSingle(item, 9001, item.TimeUpdated).Request.PreserveTimestamps);
    }

    [Fact]
    public async Task MainViewModel_QueryFilterCompareAndDownloadQueue()
    {
        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 2,
            [
                new WorkshopRevision(9001, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), 1, "[b]1.6[/b] compat", "1.6 compat", true),
                new WorkshopRevision(8001, new DateTimeOffset(2025, 4, 1, 0, 0, 0, TimeSpan.Zero), 2, "1.5 release", "1.5 release", false)
            ],
            DateTimeOffset.UtcNow, false, true, false);
        backend.Items[777] = FakeWorkshopBackend.MakeItem(777, "My Pack", 0) with { FileType = 2, Children = [2009463077] };
        backend.Collections[777] = new CollectionDetails(
            777, 294100, "My Pack", "", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            WorkshopVisibility.Public, "", [2009463077], [item]);

        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var ui = new FakeUiServices();
        var vm = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath() }, ui);

        vm.QueryInput = "https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077";
        await vm.QueryAsync();
        Assert.Equal("Harmony", vm.ItemTitle);
        Assert.Equal(2, vm.Revisions.Count);

        vm.HistorySearchText = "1.6";
        Assert.Single(vm.Revisions);
        vm.HistorySearchText = "";
        Assert.Equal(2, vm.Revisions.Count);

        vm.Revisions[0].IsSelected = true;
        vm.Revisions[1].IsSelected = true;
        await vm.CompareSelectedTwoAsync();
        Assert.Equal(1, vm.SelectedTabIndex);
        Assert.Equal(3, vm.DiffRows.Count);

        vm.DiffFilterText = "新增";
        Assert.Single(vm.DiffRows);

        vm.EnqueueSelectedRevisions();
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.Equal(2, vm.DownloadQueue.Count);

        await Task.Delay(150);
        Assert.All(vm.DownloadQueue, t => Assert.Equal(DownloadTaskState.Completed, t.State));

        vm.ClearDoneTasks();
        Assert.Empty(vm.DownloadQueue);

        // Collection batch -> inspect
        vm.QueryInput = "777";
        await vm.QueryAsync();
        Assert.Equal(2, vm.SelectedTabIndex);
        Assert.Single(vm.CollectionItems);

        // New M3 UX helpers: ClearQuery, AvailableManifestIds, SwapDiffManifests, DownloadSingleRevision, UseRecentQuery
        vm.ClearQueryCommand.Execute(null);
        Assert.Equal("", vm.QueryInput);
        await vm.UseRecentQueryCommand.ExecuteAsync("2009463077");
        Assert.Equal("Harmony", vm.ItemTitle);
        Assert.Equal(2, vm.AvailableManifestIds.Count);
        vm.DiffBaseManifest = "8001";
        vm.DiffTargetManifest = "9001";
        vm.SwapDiffManifestsCommand.Execute(null);
        Assert.Equal("9001", vm.DiffBaseManifest);
        Assert.Equal("8001", vm.DiffTargetManifest);
        vm.SelectedRevision = vm.Revisions[0];
        vm.DownloadSingleRevisionCommand.Execute(null);
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.Single(vm.DownloadQueue);
        await Task.Delay(100);
        Assert.Equal(DownloadTaskState.Completed, vm.DownloadQueue[0].State);
        Assert.Equal(1, vm.DiffAddedCount);
        Assert.Equal(1, vm.DiffModifiedCount);
        Assert.Equal(1, vm.DiffRemovedCount);
        Assert.True(vm.HasDiffResults);

        // Re-diff failure resets HasDiffResults so stale tonal pills hide and error text is shown.
        backend.NextError = new WorkshopException(WorkshopErrorKind.NetworkError, "diff timeout");
        await vm.RunDiffAsync();
        backend.NextError = null;
        Assert.False(vm.HasDiffResults);
        Assert.Equal(0, vm.DiffAddedCount);
        Assert.Empty(vm.DiffRows);
        Assert.Contains("diff timeout", vm.DiffSummaryText);
    }

    [Fact]
    public async Task MainViewModel_CapsStartupRecentQueries_And_DeduplicatesManifestIds()
    {
        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 3,
            [
                new WorkshopRevision(9001, new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), 1, "a", "a", true),
                new WorkshopRevision(9001, new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero), 2, "dup", "dup", false),
                new WorkshopRevision(8001, new DateTimeOffset(2025, 4, 1, 0, 0, 0, TimeSpan.Zero), 3, "b", "b", false)
            ],
            DateTimeOffset.UtcNow, false, true, false);

        var manyRecents = Enumerable.Range(1, 15).Select(i => (2009463000 + i).ToString()).ToList();
        var settings = new AppSettings { OutputDirectory = Path.GetTempPath(), RecentQueries = manyRecents };
        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var vm = new MainViewModel(backend, store, settings, new FakeUiServices());

        Assert.Equal(6, vm.RecentQueries.Count);

        vm.QueryInput = "2009463077";
        await vm.QueryAsync();
        Assert.Equal(["9001", "8001"], vm.AvailableManifestIds);

        // Reloading history preserves DiffBaseManifest / DiffTargetManifest despite AvailableManifestIds.Clear().
        vm.DiffBaseManifest = "8001";
        vm.DiffTargetManifest = "9001";
        await vm.LoadHistoryAsync(forceRefresh: true, full: true);
        Assert.Equal("8001", vm.DiffBaseManifest);
        Assert.Equal("9001", vm.DiffTargetManifest);

        // HasDiffResults resets when loading a new item or starting a re-diff.
        await vm.RunDiffAsync();
        Assert.True(vm.HasDiffResults);
        var item2 = FakeWorkshopBackend.MakeItem(818773962, "HugsLib", 7001);
        backend.Items[item2.PublishedFileId] = item2;
        backend.Histories[item2.PublishedFileId] = new WorkshopHistoryPage(
            item2.PublishedFileId, 7001, item2.TimeUpdated, 0, null, 1,
            [new WorkshopRevision(7001, DateTimeOffset.UtcNow, 1, "init", "init", true)],
            DateTimeOffset.UtcNow, false, true, false);
        vm.QueryInput = "818773962";
        await vm.QueryAsync();
        Assert.False(vm.HasDiffResults);

        // QueryCommand is disabled while IsBusy is true.
        Assert.True(vm.QueryCommand.CanExecute(null));
        vm.IsBusy = true;
        Assert.False(vm.QueryCommand.CanExecute(null));
        Assert.False(vm.UseRecentQueryCommand.CanExecute("818773962"));
        vm.IsBusy = false;
        Assert.True(vm.QueryCommand.CanExecute(null));
    }

    [Fact]
    public async Task AsyncRelayCommand_And_MainViewModel_CatchErrorsWithoutCrashing()
    {
        Exception? captured = null;
        var cmd = new AsyncRelayCommand(() => Task.FromException(new InvalidOperationException("boom")), onError: ex => captured = ex);
        cmd.Execute(null);
        await Task.Delay(50);
        Assert.IsType<InvalidOperationException>(captured);
        Assert.False(cmd.IsRunning);

        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 1,
            [new WorkshopRevision(9001, DateTimeOffset.UtcNow, 1, "notes", "notes", true)],
            DateTimeOffset.UtcNow, false, true, false);
        backend.AuthStatus = new(true, false, "alice", 123, 1, true, "alice");

        // Use a directory path as the settings file path so Save() throws UnauthorizedAccessException/IOException.
        var badSettingsDir = Path.Combine(backend.Options.DataDirectory, "not-a-file");
        Directory.CreateDirectory(badSettingsDir);
        var store = new SettingsStore(badSettingsDir);
        var ui = new FakeUiServices { NextSaveFile = badSettingsDir, NextFolder = "D:\\Out" };
        var vm = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath() }, ui);

        // QueryAsync survives settings save failure.
        vm.QueryInput = "2009463077";
        await vm.QueryAsync();
        Assert.Equal("Harmony", vm.ItemTitle);

        // ExportHistoryJson survives File.WriteAllBytes failure (writing to a directory).
        vm.ExportHistoryJson();
        Assert.Contains(ui.Messages, m => m.Contains("导出历史 JSON 失败"));

        // BrowseOutputDirectory survives settings save failure.
        vm.BrowseOutputDirectory();
        Assert.Contains(ui.Messages, m => m.Contains("保存输出目录失败"));

        // SettingsViewModel.TrySave surfaces IO errors as ValidationError instead of throwing.
        var settingsVm = new SettingsViewModel(store, backend, new AppSettings { OutputDirectory = Path.GetTempPath() });
        Assert.False(settingsVm.TrySave());
        Assert.NotNull(settingsVm.ValidationError);

        // Format.PhaseLabel maps legacy-download.
        Assert.Equal("下载中", WorkshopVault.App.Services.Format.PhaseLabel("legacy-download"));
    }

    [Fact]
    public async Task MainViewModel_CoalescesConcurrentConnects_BlocksAnonDowngrade_AndValidatesResultCode()
    {
        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Items[99999] = FakeWorkshopBackend.MakeItem(99999, "", 0) with { ResultCode = 9 };
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 1,
            [new WorkshopRevision(9001, DateTimeOffset.UtcNow, 1, "notes", "notes", true)],
            DateTimeOffset.UtcNow, false, true, false);
        backend.DownloadHandler = async (req, _, _) =>
        {
            await Task.Delay(30);
            return new DownloadResult(req.PublishedFileId, 294100, 294100, 9001, "Harmony", DateTimeOffset.UtcNow, req.OutputDirectory, null, 10, 10, 0, 0, 1, 1, 10, 0, 0, 5, false);
        };

        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var ui = new FakeUiServices();
        var vm = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath(), ConcurrentDownloads = 4 }, ui);

        // Two concurrent queue tasks genuinely contend on _connectGate while sharing one connect call.
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowConnectFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ConnectHandler = async _ =>
        {
            connectStarted.TrySetResult();
            await allowConnectFinish.Task;
        };

        var t1 = vm.EnqueueSingle(item, 9001, DateTimeOffset.UtcNow);
        await connectStarted.Task;
        var t2 = vm.EnqueueSingle(item, 9002, DateTimeOffset.UtcNow);
        await Task.Delay(30); // let t2 reach _connectGate while t1 holds it
        allowConnectFinish.SetResult();
        await Task.Delay(250);
        backend.ConnectHandler = null;
        Assert.Equal(DownloadTaskState.Completed, t1.State);
        Assert.Equal(DownloadTaskState.Completed, t2.State);
        Assert.Equal(1, backend.ConnectAnonymousCalls);

        // Non-OK ResultCode does not clobber active summary card.
        vm.QueryInput = "2009463077";
        await vm.QueryAsync();
        Assert.Equal("Harmony", vm.ItemTitle);
        vm.QueryInput = "99999";
        await vm.QueryAsync();
        Assert.Equal("Harmony", vm.ItemTitle);
        Assert.Contains(ui.Messages, m => m.Contains("查询失败"));

        // Lost non-anonymous session never silently downgrades to anonymous.
        backend.AuthStatus = new(IsLoggedIn: false, IsAnonymous: false, AccountName: "alice", SteamId: 1, CellId: 1, HasSavedLogin: false, SavedAccountName: null);
        var callsBefore = backend.ConnectAnonymousCalls;
        vm.QueryInput = "2009463077";
        await vm.QueryAsync();
        Assert.Equal(callsBefore, backend.ConnectAnonymousCalls);
        Assert.Contains(ui.Messages, m => m.Contains("匿名模式"));

        // Startup saved login hitting transient NetworkError does NOT fall back to anonymous.
        backend.AuthStatus = new(IsLoggedIn: false, IsAnonymous: true, AccountName: null, SteamId: 0, CellId: 0, HasSavedLogin: true, SavedAccountName: "alice");
        backend.SavedLogin = true;
        backend.SavedAccount = "alice";
        backend.NextError = new WorkshopException(WorkshopErrorKind.NetworkError, "transient network drop");
        await vm.QueryAsync();
        Assert.Equal(callsBefore, backend.ConnectAnonymousCalls);
        backend.NextError = null;

        // Invalid saved ProxyUrl is cleared by Normalize(); SettingsViewModel preserves DataDirectory & RecentQueries.
        var dirty = new AppSettings { ProxyUrl = "bad-proxy", DataDirectory = "D:\\CustomData", RecentQueries = ["2009463077"] }.Normalize();
        Assert.Null(dirty.ProxyUrl);
        var svm = new SettingsViewModel(store, backend, dirty);
        svm.OutputDirectory = Path.GetTempPath();
        Assert.True(svm.TrySave());
        var reloaded = store.Load();
        Assert.Equal("D:\\CustomData", reloaded.DataDirectory);
        Assert.Equal(["2009463077"], reloaded.RecentQueries);
    }

    [Fact]
    public async Task MainViewModel_AutoReconnectUsesSingleAuthSnapshotAndRejectsAccountMismatch()
    {
        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(2009463077, "Harmony", 9001);
        backend.Items[item.PublishedFileId] = item;
        backend.Histories[item.PublishedFileId] = new WorkshopHistoryPage(
            item.PublishedFileId, 9001, item.TimeUpdated, 0, null, 1,
            [new WorkshopRevision(9001, DateTimeOffset.UtcNow, 1, "notes", "notes", true)],
            DateTimeOffset.UtcNow, false, true, false);

        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var ui = new FakeUiServices();
        var vm = new MainViewModel(backend, store, new AppSettings { OutputDirectory = Path.GetTempPath(), AutoLoginWithSavedAccount = true }, ui);

        // 1. AuthStatus snapshot reports alice2 saved while disconnected session was alice1.
        // Even if separate SavedAccount property says alice1, MainViewModel must rely solely on the AuthStatus snapshot.
        backend.SavedLogin = true;
        backend.SavedAccount = "alice1";
        backend.AuthStatus = new(IsLoggedIn: false, IsAnonymous: false, AccountName: "alice1", SteamId: 1, CellId: 1, HasSavedLogin: true, SavedAccountName: "alice2");
        vm.QueryInput = "2009463077";
        await vm.QueryAsync();
        Assert.Equal(0, backend.LoginSavedCalls);
        Assert.Equal(0, backend.ConnectAnonymousCalls);
        Assert.Null(vm.CurrentItem);
        Assert.Contains(ui.Messages, m => m.Contains("匿名模式"));

        // 2. AuthStatus snapshot matches alice1, but saved credentials swap to alice2 before LoginWithSavedAsync runs.
        ui.Messages.Clear();
        backend.SavedLogin = true;
        backend.SavedAccount = "alice2";
        backend.AuthStatus = new(IsLoggedIn: false, IsAnonymous: false, AccountName: "alice1", SteamId: 1, CellId: 1, HasSavedLogin: true, SavedAccountName: "alice1");
        await vm.QueryAsync();
        Assert.Equal(1, backend.LoginSavedCalls);
        Assert.Equal(1, backend.LogoutCalls);
        Assert.Equal(0, backend.ConnectAnonymousCalls);
        Assert.Null(vm.CurrentItem);
        Assert.Contains(ui.Messages, m => m.Contains("alice2") && m.Contains("alice1"));
    }

    [Fact]
    public void SettingsViewModel_ExposesAboutMetadata_AndValidatesExternalHttpsUrls()
    {
        var backend = CreateBackend();
        var store = new SettingsStore(Path.Combine(backend.Options.DataDirectory, "settings.json"));
        var vm = new SettingsViewModel(store, backend, new AppSettings());

        Assert.Equal("Zhu555o/WorkshopVault", vm.RepositoryLabel);
        Assert.Equal("https://github.com/Zhu555o/WorkshopVault", vm.RepositoryLink);
        Assert.Equal(new Uri("https://github.com/Zhu555o/WorkshopVault"), vm.RepositoryUri);
        Assert.Contains("Standalone Steam Workshop historical version browser, diff viewer, and downloader", vm.Description);
        Assert.False(string.IsNullOrWhiteSpace(vm.AppVersion));

        System.Diagnostics.ProcessStartInfo? launched = null;
        Assert.True(SettingsViewModel.TryOpenExternalHttpsUrl(
            "  https://github.com/Zhu555o/WorkshopVault  ",
            out var okErr,
            psi => launched = psi));
        Assert.Null(okErr);
        Assert.NotNull(launched);
        Assert.True(launched.UseShellExecute);
        Assert.Equal("https://github.com/Zhu555o/WorkshopVault", launched.FileName);

        foreach (var bad in new[]
        {
            null,
            "",
            "   ",
            "http://github.com/Zhu555o/WorkshopVault",
            "file:///C:/Windows/System32/cmd.exe",
            "javascript:alert(1)",
            "data:text/html,hello",
            "//github.com/Zhu555o",
            @"C:\ugc\42\mod.zip",
            "https:///path",
            "https://example.com/\0bad",
            "\thttps://github.com/",
            "https://github.com/\n",
            "https://example.com:99999/",
            "cmd.exe",
            "https://github.com/Zhu555o/WorkshopVault\r\n--bad",
            "https://"
        })
        {
            launched = null;
            Assert.False(SettingsViewModel.TryOpenExternalHttpsUrl(bad, out var err, psi => launched = psi));
            Assert.False(string.IsNullOrWhiteSpace(err));
            Assert.Null(launched);
        }

        Assert.False(SettingsViewModel.TryOpenExternalHttpsUrl(
            SettingsViewModel.RepositoryUrl,
            out var launchErr,
            _ => throw new InvalidOperationException("no browser registered")));
        Assert.Contains("no browser registered", launchErr);
    }

    private async Task<(MainViewModel Vm, FakeWorkshopBackend Backend)> QueryLegacyAsync(
        IUiServices ui, ulong current = 9001, ulong historical = 8001)
    {
        var backend = CreateBackend();
        var item = FakeWorkshopBackend.MakeItem(42, "Legacy", current) with
        {
            FileUrl = "https://cdn.steamusercontent.com/ugc/9001/abcdef/"
        };
        Assert.True(item.IsLegacyUgc);
        backend.Items[42] = item;
        backend.Histories[42] = new(42, current, item.TimeUpdated, 0, null, 2,
            [new(current, item.TimeUpdated, 2, "new", "new", true), new(historical, item.TimeCreated, 1, "old", "old")],
            DateTimeOffset.UtcNow, false, true, false);
        var settings = new AppSettings { OutputDirectory = _root.FullName };
        var vm = new MainViewModel(backend, new SettingsStore(Path.Combine(_root.FullName, "settings.json")),
            settings, ui) { QueryInput = "42" };
        await vm.QueryAsync();
        vm.SelectedRevision = vm.Revisions.Single(r => !r.IsCurrent);
        return (vm, backend);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyHistory_KeepsRequestedHandlesForSingleAndBatchDownloads(bool batch)
    {
        var (vm, backend) = await QueryLegacyAsync(new FakeUiServices());
        if (batch)
        {
            foreach (var row in vm.Revisions) row.IsSelected = true;
            vm.EnqueueSelectedRevisions();
        }
        else vm.DownloadSingleRevisionCommand.Execute(null);

        ulong?[] expected = batch ? [9001, 8001] : [8001];
        Assert.Equal(expected, vm.DownloadQueue.Select(row => row.Request.ManifestId));
        Assert.Equal(expected, backend.DownloadRequests.Select(r => r.ManifestId));
    }

    [Fact]
    public async Task LegacyHistory_HandlelessRowsNeverRequestLatest()
    {
        var ui = new FakeUiServices();
        var (vm, backend) = await QueryLegacyAsync(ui, 0, ulong.MaxValue);
        vm.DownloadSingleRevisionCommand.Execute(null);
        foreach (var row in vm.Revisions) row.IsSelected = true;
        vm.EnqueueSelectedRevisions();
        Assert.Empty(vm.DownloadQueue);
        Assert.Empty(backend.DownloadRequests);
        Assert.Equal(2, ui.Messages.Count);
        Assert.All(ui.Messages, message => Assert.Contains("Manifest ID", message));
        Assert.True(vm.DownloadLatestCommand.CanExecute(null));
        vm.DownloadLatestCommand.Execute(null);
        Assert.Null(Assert.Single(backend.DownloadRequests).ManifestId);
    }

    [Fact]
    public async Task LegacyHistory_DuplicateHandlesEnqueueOnePinnedDownload()
    {
        var (vm, backend) = await QueryLegacyAsync(new FakeUiServices(), 9001, 9001);
        foreach (var row in vm.Revisions) row.IsSelected = true;
        vm.EnqueueSelectedRevisions();
        Assert.Equal(9001UL, Assert.Single(vm.DownloadQueue).Request.ManifestId);
        Assert.Equal(9001UL, Assert.Single(backend.DownloadRequests).ManifestId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clipboard_ReportsEachCopyResultAndRecordsOnlySuccessfulText(bool succeeds)
    {
        var ui = new FakeUiServices { CopySucceeds = succeeds };
        var (vm, backend) = await QueryLegacyAsync(ui);
        var settings = new SettingsViewModel(new SettingsStore(Path.Combine(_root.FullName, "settings.json")), backend, new AppSettings());
        Assert.Equal(succeeds, settings.TryCopyRepositoryLink(ui, out var message));
        Assert.Equal(succeeds ? SettingsViewModel.RepositoryUrl : null, ui.CopiedText);
        Assert.Contains(succeeds ? "已复制" : "复制失败", message);
        foreach (var (command, expected) in new[] { (vm.CopyItemIdCommand, "42"), (vm.CopyManifestCommand, "9001"), (vm.CopySelectedManifestCommand, "8001") })
        {
            ui.CopiedText = null;
            vm.StatusMessage = "";
            command.Execute(null);
            Assert.Equal(succeeds ? expected : null, ui.CopiedText);
            Assert.Contains(succeeds ? "已复制" : "复制失败", vm.StatusMessage);
        }
    }

    [Fact]
    public async Task ScrollBars_ShortTracksRetainThumbAndTallWellsKeepLargeTarget()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var theme = (ResourceDictionary)Application.LoadComponent(
                    new Uri("/WorkshopVault;component/Gui/Theme.xaml", UriKind.Relative));
                double ThumbHeight(int height, bool tall)
                {
                    var well = new TextBox
                    {
                        Style = (Style)theme[tall ? "M3ReadOnlyWellTextBox" : "M3CompactReadOnlyWellTextBox"],
                        Text = string.Concat(Enumerable.Repeat("Line\n", 500))
                    };
                    var host = new Border { Resources = theme, Child = well };
                    host.Measure(new Size(200, height));
                    host.Arrange(new Rect(0, 0, 200, height));
                    host.UpdateLayout();
                    var viewer = Assert.IsType<ScrollViewer>(well.Template.FindName("PART_ContentHost", well));
                    var bar = Assert.IsType<ScrollBar>(viewer.Template.FindName("PART_VerticalScrollBar", viewer));
                    Assert.Equal(Visibility.Visible, bar.Visibility);
                    var track = Assert.IsType<Track>(bar.Template.FindName("PART_Track", bar));
                    Assert.Equal(Visibility.Visible, track.Visibility);
                    return track.Thumb.ActualHeight;
                }
                Assert.InRange(ThumbHeight(28, false), 14, 24);
                Assert.Equal(32, ThumbHeight(200, true));
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
