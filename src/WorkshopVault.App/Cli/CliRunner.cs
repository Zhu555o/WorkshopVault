using System.Globalization;
using WorkshopVault.App.Services;
using WorkshopVault.App.Settings;
using WorkshopVault.Core;

namespace WorkshopVault.App.Cli;

/// <summary>Executes parsed CLI commands against an <see cref="IWorkshopBackend"/>.</summary>
public sealed class CliRunner
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly TextReader _stdin;
    private readonly IConsoleInteraction _interaction;
    private readonly Func<WorkshopOptions, IWorkshopBackend> _backendFactory;
    private readonly SettingsStore _settingsStore;
    private readonly bool _headless;

    public CliRunner(
        TextWriter stdout,
        TextWriter stderr,
        TextReader stdin,
        IConsoleInteraction interaction,
        Func<WorkshopOptions, IWorkshopBackend>? backendFactory = null,
        SettingsStore? settingsStore = null,
        bool headless = false)
    {
        _headless = headless;
        _stdout = stdout;
        _stderr = stderr;
        _stdin = stdin;
        _interaction = interaction;
        _backendFactory = backendFactory ?? (opts => new WorkshopClientBackend(opts));
        _settingsStore = settingsStore ?? new SettingsStore();
    }

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var parsed = CliParser.Parse(args);
        if (!parsed.Success || parsed.Options == null)
        {
            if (_headless && args.TakeWhile(a => a != "--")
                .FirstOrDefault(a => a?.Trim().ToLowerInvariant() is "--gui" or "-g" or "/gui") is { } guiFlag)
            {
                _stderr.WriteLine($"error: {guiFlag} is unavailable in the headless WorkshopVault.Cli. Use WorkshopVault.exe on Windows to launch the desktop GUI.");
                return CliExitCodes.Usage;
            }
            _stderr.WriteLine("error: " + parsed.Error);
            _stderr.WriteLine(_headless ? "Run 'WorkshopVault.Cli --help' for usage." : "Run 'WorkshopVault --help' for usage.");
            return CliExitCodes.Usage;
        }

        var o = parsed.Options;
        var output = new CliOutput(_stdout, _stderr, o.Output, CliParser.CommandName(o.Command));

        // Pure local commands: never create a Steam backend.
        switch (o.Command)
        {
            case CliCommand.Help:
                var text = CliHelp.For(o.HelpTopic, _headless);
                if (o.IsMachineOutput) output.Result(new { topic = o.HelpTopic ?? "all", text });
                else _stdout.WriteLine(text);
                return CliExitCodes.Success;

            case CliCommand.Version:
                var ver = LicenseText.Version;
                if (o.IsMachineOutput) output.Result(new { name = "WorkshopVault", version = ver, runtime = Environment.Version.ToString() });
                else _stdout.WriteLine($"WorkshopVault {ver}");
                return CliExitCodes.Success;

            case CliCommand.Licenses:
                var notices = LicenseText.Full();
                if (o.IsMachineOutput) output.Result(new { summary = LicenseText.Summary, files = LicenseText.Names, text = notices });
                else _stdout.WriteLine(notices);
                return CliExitCodes.Success;
        }

        var settings = _settingsStore.Load();
        var options = BuildWorkshopOptions(o, settings);

        await using var backend = _backendFactory(options);
        try
        {
            return o.Command switch
            {
                CliCommand.Status => RunStatus(backend, settings, options, output),
                CliCommand.Logout => await RunLogoutAsync(backend, output, ct),
                CliCommand.Login => await RunLoginAsync(backend, o, output, ct),
                CliCommand.Details => await RunDetailsAsync(backend, o, settings, output, ct),
                CliCommand.History => await RunHistoryAsync(backend, o, settings, output, ct),
                CliCommand.Search => await RunSearchAsync(backend, o, settings, output, ct),
                CliCommand.Download => await RunDownloadAsync(backend, o, settings, output, ct),
                CliCommand.Compare => await RunCompareAsync(backend, o, settings, output, ct),
                CliCommand.Verify => await RunVerifyAsync(backend, o, settings, output, ct),
                CliCommand.Collection => await RunCollectionAsync(backend, o, settings, output, ct),
                _ => CliExitCodes.Usage
            };
        }
        catch (WorkshopException ex)
        {
            var code = MapExitCode(ex.Kind);
            output.Error(ex.Kind.ToString(), ex.Message, code, new
            {
                steamResultCode = ex.SteamResultCode,
                publishedFileId = ex.PublishedFileId,
                manifestId = ex.ManifestId,
                appId = ex.AppId
            });
            return code;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            output.Error("Cancelled", "Operation cancelled.", CliExitCodes.Cancelled);
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            output.Error(ex.GetType().Name, ex.Message, CliExitCodes.Failure);
            return CliExitCodes.Failure;
        }
    }

    private static WorkshopOptions BuildWorkshopOptions(CliOptions o, AppSettings settings)
    {
        var baseOpts = settings.ToWorkshopOptions();
        var maxBytes = o.MaxGb.HasValue
            ? (ulong)Math.Max(1, Math.Round(o.MaxGb.Value * (1L << 30)))
            : baseOpts.MaxTotalBytes;

        return new WorkshopOptions
        {
            DataDirectory = !string.IsNullOrWhiteSpace(o.DataDir) ? Path.GetFullPath(o.DataDir) : baseOpts.DataDirectory,
            ProxyUrl = o.ProxyUrl ?? baseOpts.ProxyUrl,
            MaxTotalBytes = maxBytes,
            MaxFileCount = baseOpts.MaxFileCount,
            DefaultFolderTemplate = !string.IsNullOrWhiteSpace(o.Template) ? o.Template : baseOpts.DefaultFolderTemplate
        };
    }

    private async Task ConnectAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        if (o.Anonymous)
        {
            await backend.ConnectAnonymousAsync(ct);
            return;
        }

        if (o.UseAccount)
        {
            if (!backend.HasSavedLogin())
                throw new WorkshopException(WorkshopErrorKind.RequiresLogin, "No saved Steam login found. Run 'WorkshopVault login --remember' first.");
            await backend.LoginWithSavedAsync(ct);
            return;
        }

        if (settings.AutoLoginWithSavedAccount && backend.HasSavedLogin())
        {
            try
            {
                await backend.LoginWithSavedAsync(ct);
                return;
            }
            catch (WorkshopException ex) when (ex.Kind is WorkshopErrorKind.AuthExpired or WorkshopErrorKind.AuthFailed or WorkshopErrorKind.RequiresLogin)
            {
                output.Note($"warning: saved login could not be used ({ex.Message}); falling back to anonymous mode.");
            }
        }

        await backend.ConnectAnonymousAsync(ct);
    }

    private int RunStatus(IWorkshopBackend backend, AppSettings settings, WorkshopOptions options, CliOutput output)
    {
        var status = backend.AuthStatus;
        var saved = status.HasSavedLogin;
        var savedName = status.SavedAccountName;
        var data = new
        {
            version = LicenseText.Version,
            hasSavedLogin = saved,
            savedAccount = savedName,
            credentialBackend = backend.CredentialBackendName,
            dataDirectory = options.DataDirectory,
            settingsPath = _settingsStore.FilePath,
            defaultOutputDirectory = settings.OutputDirectory,
            folderTemplate = settings.FolderTemplate,
            proxyUrl = options.ProxyUrl,
            maxDownloadGb = Math.Round(options.MaxTotalBytes / (double)(1L << 30), 2),
            preserveTimestamps = settings.PreserveTimestamps,
            autoLogin = settings.AutoLoginWithSavedAccount
        };

        if (output.IsMachineOutput)
        {
            output.Result(data);
        }
        else
        {
            output.Line($"WorkshopVault {data.version}");
            output.Line($"Saved Steam login : {(saved ? savedName ?? "(saved)" : "none (anonymous)")}");
            if (!string.IsNullOrWhiteSpace(data.credentialBackend))
                output.Line($"Credential store  : {data.credentialBackend}");
            output.Line($"Data directory    : {data.dataDirectory}");
            output.Line($"Settings file     : {data.settingsPath}");
            output.Line($"Default output    : {data.defaultOutputDirectory}");
            output.Line($"Folder template   : {data.folderTemplate}");
            output.Line($"Proxy             : {data.proxyUrl ?? "(system)"}");
            output.Line($"Max download size : {data.maxDownloadGb:0.##} GB");
            output.Line($"Preserve mtime    : {(data.preserveTimestamps ? "enabled" : "disabled")}");
        }
        return CliExitCodes.Success;
    }

    private static async Task<int> RunLogoutAsync(IWorkshopBackend backend, CliOutput output, CancellationToken ct)
    {
        var forgotten = backend.ForgetSavedLogin();
        await backend.LogoutAsync(ct);
        if (output.IsMachineOutput)
            output.Result(new { clearedSavedLogin = forgotten, loggedOut = true });
        else
            output.Line(forgotten ? "Cleared saved Steam login and disconnected." : "No saved Steam login was stored.");
        return CliExitCodes.Success;
    }

    private async Task<int> RunLoginAsync(IWorkshopBackend backend, CliOptions o, CliOutput output, CancellationToken ct)
    {
        var prompt = new ConsoleLoginPrompt(output, _interaction);

        if (o.Username is { } username)
        {
            string ReadPassword()
            {
                if (!_interaction.CanPrompt)
                    throw new WorkshopException(WorkshopErrorKind.AuthCancelled, "Password input requires an interactive console or stdin.");
                output.Err.Write($"Steam password for {username}: ");
                var password = _interaction.ReadSecret();
                if (string.IsNullOrEmpty(password))
                    throw new WorkshopException(WorkshopErrorKind.AuthCancelled, "Login cancelled (empty password).");
                return password;
            }

            await backend.LoginWithPasswordPromptAsync(username, ReadPassword, prompt, o.Remember, ct);
        }
        else
        {
            await backend.LoginWithQrAsync(prompt, o.Remember, ct);
        }

        var status = backend.SessionStatus;
        if (!status.IsLoggedIn || status.IsAnonymous)
            throw new WorkshopException(WorkshopErrorKind.NetworkError, "Steam session lost during sign-in.");

        var payload = new
        {
            loggedIn = status.IsLoggedIn,
            accountName = status.AccountName,
            steamId = status.SteamId,
            remembered = o.Remember && status.HasSavedLogin
        };
        if (output.IsMachineOutput)
            output.Result(payload);
        else
        {
            var name = payload.remembered ? backend.CredentialBackendName : null;
            var suffix = string.IsNullOrWhiteSpace(name) ? "" : $" [saved with {name}]";
            output.Line($"Signed in as {status.AccountName ?? "Steam user"} ({status.SteamId}){suffix}.");
        }
        return CliExitCodes.Success;
    }

    private async Task<int> RunDetailsAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var refs = WorkshopUrlParser.ParseBatch(o.Positionals, throwOnInvalid: true);
        if (refs.Count == 0)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "At least one valid Workshop ID or URL is required.");

        await ConnectAsync(backend, o, settings, output, ct);
        var map = await backend.GetDetailsBatchAsync(refs.Select(r => r.Id).ToArray(), includeChildren: true, ct);
        var items = new List<WorkshopItemDetails>(refs.Count);
        var missing = new List<ulong>();
        var failures = new List<WorkshopException>();

        foreach (var r in refs)
        {
            if (!map.TryGetValue(r.Id, out var d))
            {
                missing.Add(r.Id);
                continue;
            }
            if (d.ResultCode != (int)SteamKit2.EResult.OK)
            {
                var ex = WorkshopException.FromSteamResult(
                    (SteamKit2.EResult)d.ResultCode,
                    "PublishedFile.GetDetails",
                    publishedFileId: r.Id,
                    isAnonymous: backend.AuthStatus.IsAnonymous);
                failures.Add(ex);
                if (ex.Kind == WorkshopErrorKind.NotFound)
                    missing.Add(r.Id);
                continue;
            }
            items.Add(d);
        }

        if (items.Count == 0 && failures.FirstOrDefault(f => f.Kind != WorkshopErrorKind.NotFound) is { } accessOrOther)
            throw accessOrOther;

        if (output.IsMachineOutput)
        {
            if (items.Count == 0)
            {
                var firstErr = failures.FirstOrDefault();
                output.Error(
                    firstErr?.Kind.ToString() ?? nameof(WorkshopErrorKind.NotFound),
                    firstErr?.Message ?? $"Workshop item(s) not found: {string.Join(", ", missing)}",
                    CliExitCodes.NotFound,
                    new { missing });
            }
            else
            {
                output.Result(new
                {
                    items = items.Select(CliDto.Item).ToArray(),
                    missing = missing.ToArray(),
                    errors = failures.Select(f => new { id = f.PublishedFileId, kind = f.Kind.ToString(), message = f.Message }).ToArray()
                });
            }
        }
        else
        {
            foreach (var d in items)
            {
                output.Line($"{d.Title}  [{d.PublishedFileId}]");
                output.Line($"  AppID      : {d.ConsumerAppId}   Type: {(d.IsCollection ? "collection" : d.IsLegacyUgc ? "legacy-ugc" : "depot-item")}");
                output.Line($"  Manifest   : {Format.Manifest(d.HContentFile)}   Size: {Format.Bytes(d.FileSize)}   Updated: {Format.Date(d.TimeUpdated)}");
                output.Line($"  Visibility : {Format.VisibilityEnglish(d.Visibility)}{(d.Banned ? " [BANNED]" : "")}   URL: {Format.WorkshopUrl(d.PublishedFileId)}");
                if (d.IsCollection) output.Line($"  Children   : {d.Children.Count}");
                if (d.Tags.Count > 0) output.Line($"  Tags       : {string.Join(", ", d.Tags)}");
                output.Line();
            }
            if (missing.Count > 0)
                output.Note("not found: " + string.Join(", ", missing));
            foreach (var f in failures.Where(x => x.Kind != WorkshopErrorKind.NotFound))
                output.Note($"error [{f.PublishedFileId}]: {f.Message}");
        }

        return items.Count == 0 ? CliExitCodes.NotFound : CliExitCodes.Success;
    }

    private async Task<int> RunHistoryAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var id = WorkshopUrlParser.ParseId(o.Positionals[0]);
        await ConnectAsync(backend, o, settings, output, ct);

        WorkshopHistoryPage page;
        if (o.All || o.Refresh)
        {
            IProgress<(uint Fetched, uint Total)>? progress = output.IsMachineOutput
                ? (output.Mode == OutputMode.Ndjson
                    ? new Progress<(uint Fetched, uint Total)>(p => output.Event("historyProgress", new { id, fetched = p.Fetched, total = p.Total }))
                    : null)
                : new Progress<(uint Fetched, uint Total)>(p => output.Note($"Fetched {p.Fetched}/{p.Total} revisions…"));
            var full = await backend.GetFullChangeHistoryAsync(id, forceRefresh: o.Refresh, progress, ct);
            if (o.All)
            {
                var start = Math.Clamp(o.Offset ?? 0, 0, full.Rows.Count);
                var count = o.Limit is > 0 ? o.Limit.Value : full.Rows.Count - start;
                var slice = full.Rows.Skip(start).Take(count).ToArray();
                page = full with { Offset = (uint)start, NextOffset = start + slice.Length < full.Rows.Count ? (uint)(start + slice.Length) : null, Rows = slice };
            }
            else
            {
                page = HistoryCache.SlicePage(full, (uint)(o.Offset ?? 0), (uint)(o.Limit ?? HistoryCache.DefaultPageSize));
            }
        }
        else
        {
            page = await backend.GetChangeHistoryPageAsync(id, (uint)(o.Offset ?? 0), (uint)(o.Limit ?? HistoryCache.DefaultPageSize), ct);
        }

        if (output.IsMachineOutput)
        {
            output.Result(new
            {
                id = page.PublishedFileId,
                currentManifestId = page.CurrentManifestId,
                currentUpdated = page.CurrentUpdatedAt,
                offset = page.Offset,
                nextOffset = page.NextOffset,
                total = page.Total,
                fromCache = page.FromCache,
                indexed = page.Indexed,
                stale = page.Stale,
                rows = page.Rows.Select((r, i) => CliDto.Revision(r, (int)page.Offset + i + 1)).ToArray()
            });
        }
        else
        {
            output.Line($"History for {page.PublishedFileId} — showing {page.Rows.Count} of {page.Total} (current manifest: {Format.Manifest(page.CurrentManifestId)})");
            for (var i = 0; i < page.Rows.Count; i++)
            {
                var r = page.Rows[i];
                var idx = (int)page.Offset + i + 1;
                var tag = r.IsCurrent ? " *" : "";
                var summary = BbCodeStripper.SummaryLine(r.PlainNotes, 100);
                output.Line($"  #{idx,-4} {Format.Date(r.UpdatedAt)}  {Format.Manifest(r.ManifestId),-20}{tag}  {summary}");
            }
            if (page.NextOffset.HasValue)
                output.Line($"More revisions available: --offset {page.NextOffset.Value} (or pass --all).");
        }
        return CliExitCodes.Success;
    }

    private async Task<int> RunSearchAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var id = WorkshopUrlParser.ParseId(o.Positionals[0]);
        await ConnectAsync(backend, o, settings, output, ct);
        await backend.GetFullChangeHistoryAsync(id, forceRefresh: o.Refresh, progress: null, ct);

        var query = new HistorySearchQuery(
            Text: o.Query,
            From: o.From,
            To: o.To,
            Offset: o.Offset ?? 0,
            Limit: o.Limit ?? 100);
        var result = backend.SearchCachedHistory(id, query);

        if (output.IsMachineOutput)
        {
            output.Result(new
            {
                id = result.PublishedFileId,
                query = o.Query,
                from = o.From,
                to = o.To,
                totalMatches = result.TotalMatches,
                offset = result.Offset,
                matches = result.Matches.Select((r, i) => CliDto.Revision(r, result.Offset + i + 1)).ToArray()
            });
        }
        else
        {
            output.Line($"Search '{o.Query}' in {id}: {result.TotalMatches} match(es)");
            for (var i = 0; i < result.Matches.Count; i++)
            {
                var r = result.Matches[i];
                output.Line($"  #{result.Offset + i + 1,-4} {Format.Date(r.UpdatedAt)}  {Format.Manifest(r.ManifestId),-20}  {BbCodeStripper.SummaryLine(r.PlainNotes, 100)}");
            }
        }
        return CliExitCodes.Success;
    }

    private async Task<int> RunDownloadAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var refs = WorkshopUrlParser.ParseBatch(o.Positionals, throwOnInvalid: true);
        if (refs.Count == 0)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "At least one valid Workshop ID or URL is required.");
        if ((o.ManifestId.HasValue || o.Index.HasValue) && refs.Count > 1)
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "'--manifest' and '--index' pin one item; pass a single <id-or-url>.");

        await ConnectAsync(backend, o, settings, output, ct);

        ulong? pinnedManifest = o.ManifestId;
        if (o.Index.HasValue)
        {
            var id = refs[0].Id;
            var history = await backend.GetFullChangeHistoryAsync(id, forceRefresh: false, progress: null, ct);
            var rowIndex = o.Index.Value - 1;
            if (rowIndex < 0 || rowIndex >= history.Rows.Count)
                throw new WorkshopException(WorkshopErrorKind.InvalidArgument, $"Revision index {o.Index.Value} is out of range (1..{history.Rows.Count}).", publishedFileId: id);
            var row = history.Rows[rowIndex];
            if (!row.HasManifest)
                throw new WorkshopException(WorkshopErrorKind.PurgedOrUnavailableManifest, $"Revision #{o.Index.Value} has no depot Manifest ID.", publishedFileId: id);
            pinnedManifest = row.ManifestId;
        }

        var baseOutDir = !string.IsNullOrWhiteSpace(o.OutDir) ? Path.GetFullPath(o.OutDir) : Path.GetFullPath(settings.OutputDirectory);
        var template = !string.IsNullOrWhiteSpace(o.Template) ? o.Template : settings.FolderTemplate;
        var basis = !string.IsNullOrWhiteSpace(o.BasisDir) ? o.BasisDir : settings.BasisDirectory;
        var detailsMap = await backend.GetDetailsBatchAsync(refs.Select(r => r.Id).ToArray(), includeChildren: false, ct);

        var requests = new List<DownloadRequest>(refs.Count);
        foreach (var itemRef in refs)
        {
            detailsMap.TryGetValue(itemRef.Id, out var details);
            var manifestForPath = pinnedManifest ?? details?.HContentFile ?? 0;
            var updatedForPath = details?.TimeUpdated ?? DateTimeOffset.MinValue;
            var (resolvedDir, leafTemplate) = OutputPathPlanner.Plan(
                baseOutDir,
                template,
                itemRef.Id,
                o.AppId ?? details?.ConsumerAppId ?? 0,
                manifestForPath,
                details?.Title,
                updatedForPath);

            requests.Add(new DownloadRequest(
                PublishedFileId: itemRef.Id,
                OutputDirectory: resolvedDir,
                ManifestId: o.Latest ? null : pinnedManifest,
                FolderTemplate: leafTemplate,
                AppIdOverride: o.AppId,
                Resume: true,
                BasisFolder: basis,
                ReuseSiblingVersions: true,
                WriteMetadataSidecar: !o.NoSidecar && settings.WriteMetadataSidecar,
                PreserveTimestamps: o.PreserveTimestamps ?? settings.PreserveTimestamps));
        }

        var consoleProgress = new ConsoleProgress(
            output,
            _interaction.ErrorIsInteractive,
            id => detailsMap.TryGetValue(id, out var d) ? d.Title : null);

        IReadOnlyList<DownloadResult> results;
        try
        {
            results = await backend.DownloadBatchAsync(requests, consoleProgress, ct);
        }
        finally
        {
            consoleProgress.Finish();
        }

        if (output.IsMachineOutput)
        {
            output.Result(new { results = results.Select(CliDto.Download).ToArray() });
        }
        else
        {
            foreach (var r in results)
            {
                var reusedText = r.ReusedBytes > 0 ? $", reused {Format.Bytes(r.ReusedBytes)}" : "";
                output.Line($"Downloaded {r.Title} [{r.PublishedFileId}@{Format.Manifest(r.ManifestId)}] ({Format.Bytes(r.TotalBytes)}{reusedText}) -> {r.OutputPath}");
            }
        }
        return CliExitCodes.Success;
    }

    private async Task<int> RunCompareAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var id = WorkshopUrlParser.ParseId(o.Positionals[0]);
        await ConnectAsync(backend, o, settings, output, ct);
        var delta = await backend.CompareManifestsAsync(id, o.BaseManifest!.Value, o.TargetManifest!.Value, o.AppId, o.MaxPaths, ct);

        if (output.IsMachineOutput)
        {
            output.Result(new
            {
                id = delta.PublishedFileId,
                baseManifestId = delta.BaseManifestId,
                targetManifestId = delta.TargetManifestId,
                added = delta.Added,
                modified = delta.Modified,
                removed = delta.Removed,
                estimatedDownloadBytes = delta.EstimatedDownloadBytes,
                pathsTruncated = delta.PathsTruncated,
                paths = CliDto.DeltaPaths(delta.Paths)
            });
        }
        else
        {
            output.Line($"Diff {id}: {Format.Manifest(delta.BaseManifestId)} -> {Format.Manifest(delta.TargetManifestId)}");
            output.Line($"  Added: {delta.Added}   Modified: {delta.Modified}   Removed: {delta.Removed}   Est. download: {Format.Bytes(delta.EstimatedDownloadBytes)}");
            foreach (var p in delta.Paths) output.Line("  " + p);
            if (delta.PathsTruncated) output.Line("  … (truncated; pass --max-paths to show more)");
        }
        return CliExitCodes.Success;
    }

    private async Task<int> RunVerifyAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var id = WorkshopUrlParser.ParseId(o.Positionals[0]);
        await ConnectAsync(backend, o, settings, output, ct);
        var progress = new ConsoleProgress(output, _interaction.ErrorIsInteractive);
        VerifyResult result;
        try
        {
            result = await backend.VerifyRevisionAsync(id, o.ManifestId!.Value, o.VerifyDir!, o.AppId, o.CheckExtra, progress, ct);
        }
        finally
        {
            progress.Finish();
        }

        if (output.IsMachineOutput)
        {
            output.Result(new
            {
                id = result.PublishedFileId,
                manifestId = result.ManifestId,
                folderPath = result.FolderPath,
                isValid = result.IsValid,
                totalFiles = result.TotalFiles,
                totalBytes = result.TotalBytes,
                reusedBytes = result.ReusedBytes,
                damagedOrMissingFiles = result.DamagedOrMissingFiles,
                extraFiles = result.ExtraFiles,
                differences = result.Differences
            });
        }
        else
        {
            output.Line(result.IsValid
                ? $"OK: {result.TotalFiles} file(s) ({Format.Bytes(result.TotalBytes)}) match Manifest {Format.Manifest(result.ManifestId)}."
                : $"MISMATCH: {result.DamagedOrMissingFiles} damaged/missing, {result.ExtraFiles} extra file(s) vs Manifest {Format.Manifest(result.ManifestId)}.");
            foreach (var diff in result.Differences)
                output.Line($"  [{diff.Kind}] {diff.RelativePath}");
        }

        return result.IsValid ? CliExitCodes.Success : CliExitCodes.VerifyMismatch;
    }

    private async Task<int> RunCollectionAsync(IWorkshopBackend backend, CliOptions o, AppSettings settings, CliOutput output, CancellationToken ct)
    {
        var id = WorkshopUrlParser.ParseId(o.Positionals[0]);
        await ConnectAsync(backend, o, settings, output, ct);
        var col = await backend.GetCollectionDetailsAsync(id, includeItemDetails: true, ct);

        if (!o.CollectionDownload)
        {
            if (output.IsMachineOutput)
            {
                output.Result(new
                {
                    id = col.CollectionId,
                    appId = col.ConsumerAppId,
                    title = col.Title,
                    updated = col.TimeUpdated,
                    visibility = Format.VisibilityEnglish(col.Visibility),
                    childCount = col.Children.Count,
                    children = col.Children,
                    items = col.ChildItems.Select(CliDto.Item).ToArray()
                });
            }
            else
            {
                output.Line($"Collection: {col.Title} [{col.CollectionId}] — {col.Children.Count} item(s), AppID {col.ConsumerAppId}");
                for (var i = 0; i < col.ChildItems.Count; i++)
                {
                    var item = col.ChildItems[i];
                    output.Line($"  {i + 1,3}. {item.PublishedFileId}  {Format.Bytes(item.FileSize),9}  {Format.Manifest(item.HContentFile),-20}  {item.Title}");
                }
            }
            return CliExitCodes.Success;
        }

        var baseOutDir = !string.IsNullOrWhiteSpace(o.OutDir) ? Path.GetFullPath(o.OutDir) : Path.GetFullPath(settings.OutputDirectory);
        var template = !string.IsNullOrWhiteSpace(o.Template) ? o.Template : settings.FolderTemplate;
        var basis = !string.IsNullOrWhiteSpace(o.BasisDir) ? o.BasisDir : settings.BasisDirectory;
        var detailsById = col.ChildItems.ToDictionary(x => x.PublishedFileId);

        var requests = new List<DownloadRequest>(col.Children.Count);
        foreach (var childId in col.Children)
        {
            detailsById.TryGetValue(childId, out var d);
            var (resolvedDir, leafTemplate) = OutputPathPlanner.Plan(
                baseOutDir, template, childId, o.AppId ?? d?.ConsumerAppId ?? col.ConsumerAppId, d?.HContentFile ?? 0, d?.Title, d?.TimeUpdated ?? DateTimeOffset.MinValue);
            requests.Add(new DownloadRequest(
                PublishedFileId: childId,
                OutputDirectory: resolvedDir,
                FolderTemplate: leafTemplate,
                AppIdOverride: o.AppId,
                BasisFolder: basis,
                ReuseSiblingVersions: true,
                WriteMetadataSidecar: !o.NoSidecar && settings.WriteMetadataSidecar,
                PreserveTimestamps: o.PreserveTimestamps ?? settings.PreserveTimestamps));
        }

        var progress = new ConsoleProgress(
            output,
            _interaction.ErrorIsInteractive,
            cid => detailsById.TryGetValue(cid, out var d) ? d.Title : null);

        IReadOnlyList<DownloadResult> results;
        try
        {
            results = await backend.DownloadBatchAsync(requests, progress, ct);
        }
        finally
        {
            progress.Finish();
        }

        if (output.IsMachineOutput)
            output.Result(new { collectionId = col.CollectionId, title = col.Title, results = results.Select(CliDto.Download).ToArray() });
        else
            output.Line($"Downloaded {results.Count} item(s) from collection '{col.Title}' into {baseOutDir}.");

        return CliExitCodes.Success;
    }

    public static int MapExitCode(WorkshopErrorKind kind) => kind switch
    {
        WorkshopErrorKind.InvalidArgument => CliExitCodes.Usage,
        WorkshopErrorKind.RequiresLogin or WorkshopErrorKind.AuthExpired or WorkshopErrorKind.AuthFailed or WorkshopErrorKind.AccessDenied or WorkshopErrorKind.GameNotOwned => CliExitCodes.AuthRequired,
        WorkshopErrorKind.NotFound or WorkshopErrorKind.PurgedOrUnavailableManifest or WorkshopErrorKind.LegacyNoUrl => CliExitCodes.NotFound,
        WorkshopErrorKind.NetworkError or WorkshopErrorKind.Timeout or WorkshopErrorKind.RateLimited => CliExitCodes.Network,
        WorkshopErrorKind.Cancelled or WorkshopErrorKind.AuthCancelled => CliExitCodes.Cancelled,
        WorkshopErrorKind.IntegrityFailed => CliExitCodes.VerifyMismatch,
        _ => CliExitCodes.Failure
    };
}
