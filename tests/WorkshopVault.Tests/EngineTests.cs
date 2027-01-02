using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using SteamKit2;
using SteamKit2.CDN;
using SteamKit2.Discovery;
using WorkshopVault.Core;
using WorkshopVault.Core.Engine;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wv-engine-");

    public void Dispose() => _root.Delete(recursive: true);

    private static readonly byte[] SampleBytes = "<ModMetaData/>"u8.ToArray();

    private static DepotManifest.FileData MakeFile(string name, bool badFileHash = false, bool gap = false)
    {
        var f = new DepotManifest.FileData(
            name,
            new byte[20],
            0,
            (ulong)SampleBytes.Length,
            badFileHash ? new byte[20] : SHA1.HashData(SampleBytes),
            "",
            false,
            2);
        f.Chunks.Add(new DepotManifest.ChunkData(SHA1.HashData(SampleBytes[4..]), 0, gap ? 5UL : 4UL, 0, (uint)SampleBytes.Length - 4));
        f.Chunks.Add(new DepotManifest.ChunkData(SHA1.HashData(SampleBytes[..4]), 0, 0, 0, 4));
        return f;
    }

    private static async Task<int> ServeSampleChunk(DepotManifest.ChunkData chunk, byte[] buffer)
    {
        if (chunk.Offset == 0) await Task.Delay(5);
        Array.Copy(SampleBytes, (int)chunk.Offset, buffer, 0, buffer.Length);
        return buffer.Length;
    }

    private string NewStage() => Path.Combine(_root.FullName, Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CdnTiming_MeasuresFreshConnectionOnly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serveTask = Task.Run(async () =>
        {
            using var peer = await server.AcceptTcpClientAsync(cts.Token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream);
            for (var i = 0; i < 2; i++)
            {
                while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nx"u8.ToArray(), cts.Token);
            }
        }, cts.Token);

        var timing = new CdnTiming();
        using var client = timing.CreateClient();
        var uri = new Uri($"http://{server.LocalEndpoint}/test");

        timing.BeginItem();
        Assert.Equal("x", await client.GetStringAsync(uri, cts.Token));
        Assert.NotNull(timing.ReadyMs);
        Assert.True(timing.ReadyMs >= 0);

        timing.BeginItem();
        Assert.Equal("x", await client.GetStringAsync(uri, cts.Token));
        Assert.Null(timing.ReadyMs);
        await serveTask;
    }

    [Fact]
    public async Task DirectoryCache_SaveReadExpireCorruptAndInvalidate()
    {
        var cachePath = Path.Combine(_root.FullName, "cm.bin");
        var cache = new DirectoryCache(cachePath, TimeSpan.FromHours(2));
        Assert.Empty(await cache.ReadAsync());

        await cache.SaveAsync([ServerRecord.CreateWebSocketServer("test.invalid:443")]);
        Assert.Single(await cache.ReadAsync());
        Assert.True(await cache.PrepareAsync(SteamConfiguration.Create(_ => { }), default));

        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddHours(-3));
        Assert.Empty(await cache.ReadAsync());

        File.WriteAllBytes(cachePath, [0xFF, 0xFF]);
        Assert.Empty(await cache.ReadAsync());

        cache.Invalidate();
        Assert.False(File.Exists(cachePath));
    }

    [Fact]
    public async Task CdnPool_HttpsOnlyTlsRetirementAndSingleProbe()
    {
        Server plain = new DnsEndPoint("test.invalid", 80);
        var secure = CdnPool.ToHttpsOnly(plain);
        Assert.NotNull(secure);
        Assert.Equal("test.invalid", secure!.Host);
        Assert.Equal(443, secure.Port);
        Assert.Equal(Server.ConnectionProtocol.HTTPS, secure.Protocol);
        Assert.Null(CdnPool.ToHttpsOnly(new DnsEndPoint("127.0.0.1", 80)));

        var tlsPool = new CdnPool([plain, secure]);
        var rejected = 0;
        Task<int> TryTls(Server s)
        {
            if (s != plain) return Task.FromResult(1);
            rejected++;
            throw new HttpRequestException("tls", new AuthenticationException());
        }
        Assert.Equal(1, await tlsPool.FetchAsync(TryTls, default));
        Assert.Equal(1, await tlsPool.FetchAsync(TryTls, default));
        Assert.Equal(1, rejected);

        var first = new Server();
        var second = new Server();
        var probes = new CdnPool([first, second]);
        Assert.True(await probes.FetchAsync(s => Task.FromResult(s == first), default));

        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probing = probes.FetchAsync(s => s == second ? release.Task : Task.FromResult(-1), default);
        Assert.False(probing.IsCompleted);
        var concurrent = Enumerable.Range(0, 8)
            .Select(_ => probes.FetchAsync(s => s == first ? release.Task : Task.FromResult(-1), default))
            .ToArray();
        release.SetResult(1);
        Assert.Equal(1, await probing);
        Assert.All(await Task.WhenAll(concurrent), x => Assert.Equal(1, x));

        var retryPool = new CdnPool([new Server(), new Server()]);
        var attempts = 0;
        Assert.Equal(1, await retryPool.FetchAsync(
            _ => ++attempts == 1 ? Task.FromException<int>(new IOException()) : Task.FromResult(1), default));
        Assert.Equal(1, retryPool.Retries);
        Assert.Equal(1, retryPool.Switches);
    }

    [Fact]
    public async Task TransferWindow_AdaptsOnRetriesSlowWritesAndCleanCycles()
    {
        using var window = new TransferWindow(24);
        async Task Sample(int errors, int slow)
        {
            for (var i = 0; i < 64; i++)
            {
                await window.EnterAsync(default);
                if (i < errors) window.Retry();
                window.Leave(i < slow ? 100 : 1);
            }
        }

        await Sample(4, 0);
        Assert.Equal(12, window.Limit);
        await Sample(0, 8);
        Assert.Equal(6, window.Limit);
        await Sample(0, 0);
        Assert.Equal(8, window.Limit);
    }

    [Fact]
    public async Task FileMaterializer_AllowsAnyGameLayoutAndRejectsUnsafePaths()
    {
        foreach (var bad in new[] { "../a", "/root", "a/../../b", @"C:\b", @"a\..\b", "a:stream", "nul.txt", "COM1", "A./a" })
            Assert.Throws<InvalidDataException>(() => FileMaterializer.ResolveLocalPath(_root.FullName, bad));

        // .rimarcho and missing About/About.xml are ALLOWED by default (game-agnostic)!
        var dir = NewStage();
        var arbitrary = MakeFile("data/custom.bin");
        var dotFile = MakeFile(".rimarcho/source.json");
        await FileMaterializer.MaterializeAsync(dir, [arbitrary, dotFile], ServeSampleChunk, _ => { }, default);
        Assert.Equal(SampleBytes, File.ReadAllBytes(Path.Combine(dir, "data", "custom.bin")));
        Assert.Equal(SampleBytes, File.ReadAllBytes(Path.Combine(dir, ".rimarcho", "source.json")));

        // Optional RequireAboutXml can still be opted in
        var strictOpts = new WorkshopOptions { RequireAboutXml = true };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.MaterializeAsync(NewStage(), [arbitrary], ServeSampleChunk, _ => { }, default, options: strictOpts));

        // Optional ForbiddenNames can still be opted in
        var forbiddenOpts = new WorkshopOptions { ForbiddenNames = [".banned"] };
        Assert.Throws<InvalidDataException>(() =>
            FileMaterializer.ResolveLocalPath(_root.FullName, ".banned/x", forbiddenOpts.ForbiddenNames));

        // Integrity and path collision checks still hold
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.MaterializeAsync(NewStage(), [arbitrary, MakeFile("DATA/CUSTOM.BIN")], ServeSampleChunk, _ => { }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.MaterializeAsync(NewStage(), [MakeFile("bad.bin", badFileHash: true)], ServeSampleChunk, _ => { }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.MaterializeAsync(NewStage(), [MakeFile("gap.bin", gap: true)], ServeSampleChunk, _ => { }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.MaterializeAsync(NewStage(), [arbitrary], (_, d) => Task.FromResult(d.Length), _ => { }, default));
    }

    [Fact]
    public async Task FileMaterializer_CompareInspectReuseAndEmptySentinel()
    {
        var good = MakeFile("mods/item.xml");
        var edited = MakeFile("mods/item.xml", badFileHash: true);
        edited.Chunks[1].ChunkID![0] ^= 1;

        var delta = FileMaterializer.CompareManifests([good, MakeFile("gone.xml")], [edited, MakeFile("new.xml")]);
        Assert.Equal(1, delta.Added);
        Assert.Equal(1, delta.Modified);
        Assert.Equal(1, delta.Removed);
        Assert.Equal(SampleBytes.Length + 4, delta.EstimatedDownloadBytes);
        Assert.Equal(3, delta.Paths.Count);
        Assert.Equal(0, FileMaterializer.CompareManifests([good], [good]).EstimatedDownloadBytes);

        // Reuse delta chunks & inspect extra files
        var priorDir = NewStage();
        var priorFile = Path.Combine(priorDir, "mods", "item.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(priorFile)!);
        var damaged = SampleBytes.ToArray();
        damaged[0] ^= 1;
        File.WriteAllBytes(priorFile, damaged);
        File.WriteAllText(Path.Combine(priorDir, "extra.txt"), "stray");

        var network = 0;
        var reused = 0;
        var target = NewStage();
        await FileMaterializer.MaterializeAsync(
            target, [good],
            (c, b) => { Interlocked.Add(ref network, b.Length); return ServeSampleChunk(c, b); },
            _ => { }, default, reuseFolders: [priorDir], onBytesReused: n => Interlocked.Add(ref reused, n));
        Assert.Equal(4, network);
        Assert.Equal(SampleBytes.Length - 4, reused);
        Assert.Equal(SampleBytes, File.ReadAllBytes(Path.Combine(target, "mods", "item.xml")));

        var inspected = await FileMaterializer.InspectAsync(NewStage(), [good], priorDir, default, checkExtraFiles: true);
        Assert.Equal(1, inspected.DamagedOrMissing);
        Assert.Equal(1, inspected.ExtraFiles);
        Assert.Contains(inspected.Differences, d => d.Kind == "modified");
        Assert.Contains(inspected.Differences, d => d.Kind == "extra" && d.RelativePath == "extra.txt");

        // Contradictory manifest hash must throw
        File.WriteAllBytes(priorFile, SampleBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileMaterializer.InspectAsync(NewStage(), [MakeFile("mods/item.xml", badFileHash: true)], priorDir, default));

        // Empty file with all-zero or empty SHA-1 hash sentinel
        foreach (var emptyHash in new[] { new byte[20], SHA1.HashData([]) })
        {
            var empty = new DepotManifest.FileData("empty.lock", new byte[20], 0, 0, emptyHash, "", false, 0);
            var dest = NewStage();
            await FileMaterializer.MaterializeAsync(dest, [good, empty], ServeSampleChunk, _ => { }, default);
            Assert.Equal(0, new FileInfo(Path.Combine(dest, "empty.lock")).Length);
        }

        // Duplicate chunks within one manifest fetched only once
        var fetchedCount = 0;
        var many = Enumerable.Range(0, 8).Select(i => MakeFile($"Defs/{i}.xml")).Append(good).ToArray();
        await FileMaterializer.MaterializeAsync(NewStage(), many, async (c, d) =>
        {
            Interlocked.Increment(ref fetchedCount);
            return await ServeSampleChunk(c, d);
        }, _ => { }, default);
        Assert.Equal(2, fetchedCount);
    }

    [Fact]
    public async Task PartialStore_ResumesFromTwoMostRecentAndCleansUp()
    {
        var dest = Path.Combine(_root.FullName, "downloads", "42-100");
        var good = MakeFile("content/mod.dat");
        var damaged = SampleBytes.ToArray();
        damaged[0] ^= 1;

        var first = new PartialStore(dest, 42, resume: true);
        Assert.Empty(first.ResumeSources);
        Directory.CreateDirectory(Path.Combine(first.OutputPath, "content"));
        File.WriteAllBytes(Path.Combine(first.OutputPath, "content", "mod.dat"), SampleBytes[..4]);
        // Simulate interruption: first releases its exclusive lock before second starts.
        first.Dispose();

        var second = new PartialStore(dest, 42, resume: true);
        Assert.Single(second.ResumeSources);
        Directory.CreateDirectory(Path.Combine(second.OutputPath, "content"));
        File.WriteAllBytes(Path.Combine(second.OutputPath, "content", "mod.dat"), damaged);
        second.Dispose();

        using (var other = new PartialStore(dest, 43, resume: true))
            Assert.Empty(other.ResumeSources);
        using (var noResume = new PartialStore(dest, 42, resume: false))
            Assert.Empty(noResume.ResumeSources);

        using var retry = new PartialStore(dest, 42, resume: true);
        Assert.Equal(2, retry.ResumeSources.Length);

        var recovered = 0;
        await FileMaterializer.MaterializeAsync(
            retry.OutputPath, [good],
            (_, _) => throw new IOException("should not touch network"),
            _ => { }, default,
            reuseFolders: retry.ResumeSources,
            onBytesReused: n => Interlocked.Add(ref recovered, n));

        Assert.Equal(SampleBytes.Length, recovered);
        retry.Publish();
        Assert.Equal(SampleBytes, File.ReadAllBytes(Path.Combine(dest, "content", "mod.dat")));
        Assert.False(Directory.Exists(first.OutputPath));
        Assert.False(Directory.Exists(second.OutputPath));
    }

    [Fact]
    public void PartialStore_ConcurrentActiveDownloadsNeverAdoptOrDeleteEachOther()
    {
        var dest1 = Path.Combine(_root.FullName, "concurrent", "42-100");
        var dest2 = Path.Combine(_root.FullName, "concurrent", "42-200");

        using var active1 = new PartialStore(dest1, 42, resume: true);
        Directory.CreateDirectory(active1.OutputPath);
        var active1File = Path.Combine(active1.OutputPath, "in-progress.bin");
        File.WriteAllBytes(active1File, [1, 2, 3, 4]);

        // active2 targets the same item ID concurrently while active1 still holds its lock.
        using (var active2 = new PartialStore(dest2, 42, resume: true))
        {
            Assert.Empty(active2.ResumeSources);
            Assert.NotEqual(active1.OutputPath, active2.OutputPath);
            Directory.CreateDirectory(active2.OutputPath);
            File.WriteAllBytes(Path.Combine(active2.OutputPath, "done.bin"), [5, 6]);
            active2.Publish();
        }

        // active1's partial directory and files MUST survive active2 publishing.
        Assert.True(Directory.Exists(active1.OutputPath));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(active1File));

        // Even with 3+ older abandoned partials, active1 must never be pruned while locked.
        var abandoned = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            using var old = new PartialStore(Path.Combine(_root.FullName, "concurrent", $"42-old-{i}"), 42, resume: true);
            Directory.CreateDirectory(old.OutputPath);
            Directory.SetLastWriteTimeUtc(old.OutputPath, DateTime.UtcNow.AddMinutes(-(10 - i)));
            abandoned.Add(old.OutputPath);
        }

        using (var active3 = new PartialStore(Path.Combine(_root.FullName, "concurrent", "42-300"), 42, resume: true))
        {
            Assert.DoesNotContain(active1.OutputPath, active3.ResumeSources);
            Assert.Equal(2, active3.ResumeSources.Length);
        }

        Assert.True(Directory.Exists(active1.OutputPath));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(active1File));
        Assert.False(Directory.Exists(abandoned[0]));
    }

    [Fact]
    public async Task KeyedAsyncCache_EvictsFaultedOrCancelledAndIsolatesCallerCancellation()
    {
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<uint, Lazy<Task<uint>>>();
        var calls = 0;

        // Failure is evicted so the next caller retries cleanly.
        await Assert.ThrowsAsync<IOException>(() =>
            WorkshopVaultClient.GetOrFetchCachedAsync(cache, 294100u, () =>
            {
                calls++;
                return Task.FromException<uint>(new IOException("transient PICS error"));
            }, CancellationToken.None));

        var resolved = await WorkshopVaultClient.GetOrFetchCachedAsync(cache, 294100u, () =>
        {
            calls++;
            return Task.FromResult(294101u);
        }, CancellationToken.None);
        Assert.Equal(294101u, resolved);
        Assert.Equal(2, calls);

        // Caller A cancelling does NOT poison Caller B awaiting the shared lookup.
        var gate = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctsA = new CancellationTokenSource();
        var waitA = WorkshopVaultClient.GetOrFetchCachedAsync(cache, 777u, () => gate.Task, ctsA.Token);
        var waitB = WorkshopVaultClient.GetOrFetchCachedAsync(cache, 777u, () => throw new InvalidOperationException("must coalesce"), CancellationToken.None);
        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitA);
        gate.SetResult(778u);
        Assert.Equal(778u, await waitB);

        // Synchronous factory throw is also evicted so a subsequent retry succeeds.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WorkshopVaultClient.GetOrFetchCachedAsync(cache, 999u, () => throw new InvalidOperationException("sync boom"), CancellationToken.None));
        Assert.Equal(1000u, await WorkshopVaultClient.GetOrFetchCachedAsync(cache, 999u, () => Task.FromResult(1000u), CancellationToken.None));
    }

    [Fact]
    public async Task ServerAccess_RespectsPerRequestCancellationAndEvictsFailedOrExpiredTokens()
    {
        var tokenCalls = 0;
        var gate = new TaskCompletionSource<SteamContent.CDNAuthToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var access = new ServerAccess(_ =>
        {
            var n = Interlocked.Increment(ref tokenCalls);
            if (n == 1) return gate.Task;
            if (n == 2) return Task.FromException<SteamContent.CDNAuthToken>(new IOException("token rpc failed"));
            return Task.FromResult(MakeAuthToken(EResult.OK, n == 3 ? "tok-v1" : "tok-v2"));
        });

        // Caller A cancels waiting on token fetch; Caller B must still succeed when gate resolves.
        using var ctsA = new CancellationTokenSource();
        var reqA = access.RequestAsync("cdn.invalid", token =>
        {
            if (token == null) throw new SteamKitWebRequestException("403", new HttpResponseMessage(HttpStatusCode.Forbidden));
            return Task.FromResult(token);
        }, ctsA.Token);
        var reqB = access.RequestAsync("cdn.invalid", token =>
        {
            if (token == null) throw new SteamKitWebRequestException("403", new HttpResponseMessage(HttpStatusCode.Forbidden));
            return Task.FromResult(token);
        }, CancellationToken.None);

        // Wait until gate is actually requested before cancelling A.
        while (Volatile.Read(ref tokenCalls) == 0) await Task.Yield();
        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reqA);
        gate.SetResult(MakeAuthToken(EResult.OK, "tok-initial"));
        Assert.Equal("tok-initial", await reqB);

        // Expired token triggers 403 -> eviction -> failed fetch evicted -> retry succeeds with tok-v1.
        var failAttempts = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            access.RequestAsync("cdn.invalid", token =>
            {
                if (++failAttempts == 1) throw new SteamKitWebRequestException("expired", new HttpResponseMessage(HttpStatusCode.Forbidden));
                return Task.FromResult(token!);
            }));
        Assert.Equal(2, tokenCalls);

        var recovered = await access.RequestAsync("cdn.invalid", token =>
        {
            if (token == null) throw new SteamKitWebRequestException("403", new HttpResponseMessage(HttpStatusCode.Forbidden));
            return Task.FromResult(token);
        });
        Assert.Equal("tok-v1", recovered);
        Assert.Equal(3, tokenCalls);
    }

    private static SteamContent.CDNAuthToken MakeAuthToken(EResult result, string token)
    {
        var type = typeof(SteamContent.CDNAuthToken);
        var instance = (SteamContent.CDNAuthToken)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var resultProp = type.GetProperty("Result")!;
        if (resultProp.SetMethod != null) resultProp.SetValue(instance, result);
        else type.GetField("<Result>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(instance, result);
        var tokenProp = type.GetProperty("Token")!;
        if (tokenProp.SetMethod != null) tokenProp.SetValue(instance, token);
        else type.GetField("<Token>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(instance, token);
        return instance;
    }

    [Fact]
    public async Task IndexedLookahead_PreservesStrictManifestPinningForDuplicateItemIds()
    {
        // Batch: [A@m1, B@mB, A@m2]
        var jobs = new (ulong ItemId, ulong ManifestId)[]
        {
            (42UL, 1001UL),
            (99UL, 2002UL),
            (42UL, 1002UL)
        };

        var lookahead = WorkshopVaultClient.CreateIndexedLookahead(
            jobs.Length,
            idx => Task.FromResult($"item={jobs[idx].ItemId},manifest={jobs[idx].ManifestId}"));

        var resolved = new List<string>();
        for (var pos = 0; pos < jobs.Length; pos++)
        {
            var prepared = pos > 0 ? await lookahead.TakeAsync((ulong)pos) : null;
            resolved.Add(prepared ?? $"item={jobs[pos].ItemId},manifest={jobs[pos].ManifestId}");
            if (pos + 1 < jobs.Length)
                lookahead.Start((ulong)(pos + 1));
        }

        Assert.Equal(
            ["item=42,manifest=1001", "item=99,manifest=2002", "item=42,manifest=1002"],
            resolved);
    }

    [Fact]
    public async Task SessionLifecycle_IgnoresStaleCallbacksAndProtectsSavedCredentials()
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var fakeStore = new InMemoryCredentialStore(new WorkshopVault.Core.Auth.CredentialRecord("alice", "saved-refresh"));
        var client = new WorkshopVaultClient(
            new WorkshopOptions { DataDirectory = Path.Combine(_root.FullName, "session-test") },
            fakeStore);

        var phaseEnum = typeof(WorkshopVaultClient).GetNestedType("ConnectionPhase", System.Reflection.BindingFlags.NonPublic)!;
        var activeCredsType = typeof(WorkshopVaultClient).GetNestedType("ActiveSavedCredentials", System.Reflection.BindingFlags.NonPublic)!;
        var phaseField = typeof(WorkshopVaultClient).GetField("_phase", flags)!;
        var isConnectedField = typeof(WorkshopVaultClient).GetField("_isConnected", flags)!;
        var isLoggedInField = typeof(WorkshopVaultClient).GetField("_isLoggedIn", flags)!;
        var isAnonField = typeof(WorkshopVaultClient).GetField("_isAnonymous", flags)!;
        var authLostField = typeof(WorkshopVaultClient).GetField("_authenticatedSessionLost", flags)!;
        var accountField = typeof(WorkshopVaultClient).GetField("_accountName", flags)!;
        var activeCredsField = typeof(WorkshopVaultClient).GetField("_activeSavedCredentials", flags)!;
        var expectingDiscField = typeof(WorkshopVaultClient).GetField("_expectingDisconnect", flags)!;
        var connectedTcsField = typeof(WorkshopVaultClient).GetField("_connectedTcs", flags)!;
        var logOnAttemptField = typeof(WorkshopVaultClient).GetField("_logOnAttempt", flags)!;
        var genField = typeof(WorkshopVaultClient).GetField("_sessionGeneration", flags)!;
        var pendingGenField = typeof(WorkshopVaultClient).GetField("_pendingConnectGen", flags)!;

        // 1. Authenticated LoggedOn state: user-initiated disconnect is ignored.
        isConnectedField.SetValue(client, true);
        isLoggedInField.SetValue(client, true);
        isAnonField.SetValue(client, false);
        accountField.SetValue(client, "alice");
        activeCredsField.SetValue(client, Activator.CreateInstance(activeCredsType, 0L, fakeStore.Load()!)!);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggedOn"));

        client.HandleDisconnected(userInitiated: true);
        Assert.True((bool)isConnectedField.GetValue(client)!);
        Assert.True((bool)isLoggedInField.GetValue(client)!);
        Assert.False((bool)authLostField.GetValue(client)!);

        // 2. Unexpected disconnect marks authenticatedSessionLost without flipping to anonymous.
        client.HandleDisconnected(userInitiated: false);
        Assert.False((bool)isConnectedField.GetValue(client)!);
        Assert.False((bool)isLoggedInField.GetValue(client)!);
        Assert.False((bool)isAnonField.GetValue(client)!);
        Assert.True((bool)authLostField.GetValue(client)!);

        // 3. Logout/reconnect clears _activeSavedCredentials and _logOnAttempt so stale callbacks never delete saved login.
        await client.LogoutAsync();
        Assert.Null(activeCredsField.GetValue(client));
        Assert.Null(logOnAttemptField.GetValue(client));
        Assert.True(fakeStore.HasSavedLogin());

        // 4. Stale non-user-initiated disconnect & LoggedOff arriving while draining/connecting do NOT fail the new connect.
        var connectTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connectedTcsField.SetValue(client, connectTcs);
        genField.SetValue(client, 2L);
        pendingGenField.SetValue(client, 2L);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "Connecting"));
        expectingDiscField.SetValue(client, true);

        client.HandleDisconnected(userInitiated: false);
        client.HandleLoggedOff(EResult.InvalidPassword);
        Assert.False(connectTcs.Task.IsCompleted);
        Assert.True(fakeStore.HasSavedLogin());

        // Fresh ConnectedCallback clears _expectingDisconnect and enters ConnectedAwaitingAuth.
        client.HandleConnected();
        Assert.True(connectTcs.Task.IsCompletedSuccessfully);
        Assert.False((bool)expectingDiscField.GetValue(client)!);
        Assert.Equal("ConnectedAwaitingAuth", phaseField.GetValue(client)!.ToString());

        // Stale LoggedOff while waiting on interactive QR/Guard approval is also ignored.
        client.HandleLoggedOff(EResult.Revoked);
        Assert.True((bool)isConnectedField.GetValue(client)!);
        Assert.True(fakeStore.HasSavedLogin());

        // 5. Failing credential login (SavedAuth = null) must never delete saved DPAPI login.
        var attemptType = typeof(WorkshopVaultClient).GetNestedType("LogOnAttempt", System.Reflection.BindingFlags.NonPublic)!;
        var credTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var credAttempt = Activator.CreateInstance(attemptType, 2L, credTcs, null)!;
        logOnAttemptField.SetValue(client, credAttempt);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggingOn"));

        client.HandleLoggedOn(EResult.InvalidPassword, 0);
        await Assert.ThrowsAsync<WorkshopException>(() => credTcs.Task);
        Assert.True(fakeStore.HasSavedLogin());
        Assert.Null(logOnAttemptField.GetValue(client));

        // 6. Real LoggedOff while LoggedOn marks authenticated session lost and preserves non-anonymous flag.
        isConnectedField.SetValue(client, true);
        isLoggedInField.SetValue(client, true);
        isAnonField.SetValue(client, false);
        authLostField.SetValue(client, false);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggedOn"));
        client.HandleLoggedOff(EResult.LoggedInElsewhere);
        Assert.False((bool)isLoggedInField.GetValue(client)!);
        Assert.True((bool)authLostField.GetValue(client)!);

        // Next call with no saved login for that account throws RequiresLogin instead of anonymous fallback.
        fakeStore.Forget();
        var ex = await Assert.ThrowsAsync<WorkshopException>(() => client.GetDetailsAsync(42));
        Assert.Equal(WorkshopErrorKind.RequiresLogin, ex.Kind);
        Assert.False((bool)isAnonField.GetValue(client)!);

        // 7. ProxyHelper accepts socks4a and rejects host-less proxy URLs.
        using var handler = ProxyHelper.CreateSocketsHandler("socks4a://127.0.0.1:1080");
        Assert.True(handler.UseProxy);
        Assert.Throws<WorkshopException>(() => ProxyHelper.CreateSocketsHandler("http:///no-host"));

        await client.DisposeAsync();
    }

    [Fact]
    public async Task HandleLoggedOnOk_ClearsAttemptAndCommitRejectsResurrectionAfterDisconnectOrLogOff()
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var saved = new WorkshopVault.Core.Auth.CredentialRecord("bob", "valid-saved-token");
        var fakeStore = new InMemoryCredentialStore(saved);
        await using var client = new WorkshopVaultClient(
            new WorkshopOptions { DataDirectory = Path.Combine(_root.FullName, "commit-race") },
            fakeStore);

        var phaseEnum = typeof(WorkshopVaultClient).GetNestedType("ConnectionPhase", System.Reflection.BindingFlags.NonPublic)!;
        var attemptType = typeof(WorkshopVaultClient).GetNestedType("LogOnAttempt", System.Reflection.BindingFlags.NonPublic)!;
        var preparedType = typeof(WorkshopVault.Core.Auth.SteamAuthService).GetNestedType("PreparedLogOn", System.Reflection.BindingFlags.NonPublic)!;
        var phaseField = typeof(WorkshopVaultClient).GetField("_phase", flags)!;
        var isConnectedField = typeof(WorkshopVaultClient).GetField("_isConnected", flags)!;
        var isLoggedInField = typeof(WorkshopVaultClient).GetField("_isLoggedIn", flags)!;
        var genField = typeof(WorkshopVaultClient).GetField("_sessionGeneration", flags)!;
        var logOnAttemptField = typeof(WorkshopVaultClient).GetField("_logOnAttempt", flags)!;
        var activeSessionField = typeof(WorkshopVaultClient).GetField("_activeSession", flags)!;

        // 1. SavedToken OK clears _logOnAttempt immediately so duplicate InvalidPassword cannot wipe saved creds.
        var prepared = Activator.CreateInstance(preparedType, saved, true, null, true)!;
        var tcs1 = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        logOnAttemptField.SetValue(client, Activator.CreateInstance(attemptType, 5L, tcs1, prepared)!);
        genField.SetValue(client, 5L);
        isConnectedField.SetValue(client, true);
        isLoggedInField.SetValue(client, false);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggingOn"));

        client.HandleLoggedOn(EResult.OK, 123);
        Assert.Null(logOnAttemptField.GetValue(client));
        Assert.Equal(123u, await tcs1.Task);

        client.HandleLoggedOn(EResult.InvalidPassword, 0);
        Assert.True(fakeStore.HasSavedLogin());

        // 2. Disconnect arriving between HandleLoggedOn(OK) and commit prevents resurrection and releases session.
        client.HandleDisconnected(userInitiated: false);
        var sessionAfterDisconnect = new WorkshopVaultClient.SessionHandle(client, 5, isAccount: true);
        var ex1 = Assert.Throws<WorkshopException>(() => client.CommitSessionOrThrow(5L, true, saved, 999, sessionAfterDisconnect));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex1.Kind);
        Assert.False((bool)isLoggedInField.GetValue(client)!);
        Assert.Null(activeSessionField.GetValue(client));
        Assert.False(sessionAfterDisconnect.TryAcquire()); // Released/disposed on rejected commit.

        // 3. LoggedOff arriving between HandleLoggedOn(OK) and commit also prevents resurrection and releases session.
        isConnectedField.SetValue(client, true);
        isLoggedInField.SetValue(client, false);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggingOn"));
        client.HandleLoggedOff(EResult.LoggedInElsewhere);

        var sessionAfterLogOff = new WorkshopVaultClient.SessionHandle(client, 5, isAccount: true);
        Assert.Throws<WorkshopException>(() => client.EnsureLoggingOnOrThrow(5L));
        var ex2 = Assert.Throws<WorkshopException>(() => client.CommitSessionOrThrow(5L, true, saved, 999, sessionAfterLogOff));
        Assert.Equal(WorkshopErrorKind.NetworkError, ex2.Kind);
        Assert.False((bool)isLoggedInField.GetValue(client)!);
        Assert.Null(activeSessionField.GetValue(client));
        Assert.False(sessionAfterLogOff.TryAcquire());

        // 4. Healthy LoggingOn state with matching generation commits cleanly.
        isConnectedField.SetValue(client, true);
        phaseField.SetValue(client, Enum.Parse(phaseEnum, "LoggingOn"));
        var healthySession = new WorkshopVaultClient.SessionHandle(client, 5, isAccount: true);
        client.CommitSessionOrThrow(5L, true, saved, 999, healthySession);
        Assert.True((bool)isLoggedInField.GetValue(client)!);
        Assert.Equal("LoggedOn", phaseField.GetValue(client)!.ToString());
        Assert.Same(healthySession, activeSessionField.GetValue(client));
    }

    private sealed class InMemoryCredentialStore(WorkshopVault.Core.Auth.CredentialRecord? initial) : WorkshopVault.Core.Auth.ICredentialStore
    {
        private WorkshopVault.Core.Auth.CredentialRecord? _current = initial;
        public WorkshopVault.Core.Auth.CredentialRecord? Load() => _current;
        public bool HasSavedLogin() => _current != null;
        public string? GetSavedAccountName() => _current?.AccountName;
        public void Save(WorkshopVault.Core.Auth.CredentialRecord credentials, WorkshopVault.Core.Auth.CredentialRecord? expectedPrevious = null, bool checkExpectedPrevious = false)
            => _current = credentials;
        public bool Forget()
        {
            if (_current == null) return false;
            _current = null;
            return true;
        }
        public bool ForgetMatching(WorkshopVault.Core.Auth.CredentialRecord expected)
        {
            if (_current?.AccountName != expected.AccountName || _current?.RefreshToken != expected.RefreshToken) return false;
            _current = null;
            return true;
        }
    }

    [Fact]
    public async Task SessionLease_DefersDisposeUntilInFlightOperationCompletes()
    {
        await using var client = new WorkshopVaultClient();
        var handle = new WorkshopVaultClient.SessionHandle(client, 1, isAccount: true);
        Assert.True(handle.TryAcquire());

        // Owner releases while an in-flight download still holds its lease.
        handle.Release();
        Assert.True(handle.TryAcquire()); // Still alive (refCount > 0).
        handle.Release();

        // Final lease release disposes cleanly without throwing; subsequent TryAcquire fails.
        handle.Release();
        Assert.False(handle.TryAcquire());
    }

    [Fact]
    public async Task Lookahead_ReturnsPrefetchedOrNullOnFailure()
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = new Lookahead<string>(id => id == 42 ? gate.Task : throw new IOException());
        ahead.Start(42);
        Assert.False(gate.Task.IsCompleted);
        gate.SetResult("manifest-42");
        Assert.Equal("manifest-42", await ahead.TakeAsync(42));
        Assert.Null(await ahead.TakeAsync(42));

        ahead.Start(43);
        Assert.Null(await ahead.TakeAsync(43));
    }

    [Fact]
    public async Task PublicCache_DisabledForAccountsCoalescesAndDetectsCorruption()
    {
        Assert.Null(PublicCache.ForSession(isAuthenticated: true));
        var cache = PublicCache.ForSession(isAuthenticated: false)!;

        var hash = SHA1.HashData(SampleBytes);
        var file = new DepotManifest.FileData("data/a.xml", new byte[20], 0, (ulong)SampleBytes.Length, hash, "", false, 1);
        var chunk = new DepotManifest.ChunkData(hash, 0, 0, 0, (uint)SampleBytes.Length);
        file.Chunks.Add(chunk);

        DepotManifest CreateManifest(ulong gid)
        {
            var type = typeof(DepotManifest);
            var m = (DepotManifest)Activator.CreateInstance(type, nonPublic: true)!;
            type.GetProperty("DepotID")!.SetValue(m, 42u);
            type.GetProperty("ManifestGID")!.SetValue(m, gid);
            type.GetProperty("Files")!.SetValue(m, new List<DepotManifest.FileData> { file });
            return m;
        }

        var manifest7 = CreateManifest(7);
        cache.RememberManifest(42, 7, manifest7);
        Assert.Same(manifest7, cache.FindManifest(42, 7));
        Assert.Null(cache.FindManifest(43, 7));
        Assert.Throws<InvalidDataException>(() => cache.RememberManifest(42, 8, manifest7));

        var small = new PublicCache(manifestBytes: 1500, chunkBytes: SampleBytes.Length);
        small.RememberManifest(42, 7, manifest7);
        small.RememberManifest(42, 8, CreateManifest(8));
        Assert.Null(small.FindManifest(42, 7));
        Assert.NotNull(small.FindManifest(42, 8));

        var fetched = 0;
        var reused = 0;
        Task Install(string id) => FileMaterializer.MaterializeAsync(
            Path.Combine(_root.FullName, "pc-" + id), [file],
            (_, buffer) => { fetched++; SampleBytes.CopyTo(buffer, 0); return Task.FromResult(SampleBytes.Length); },
            _ => { }, default, onBytesReused: n => reused += n, cache: cache);

        await Install("101");
        await Install("202");
        Assert.Equal(1, fetched);
        Assert.Equal(SampleBytes.Length, reused);

        // Mutated cached chunk triggers refetch
        var hit = await cache.GetOrFetchChunkAsync(chunk, () => throw new InvalidOperationException(), null);
        hit[0] ^= 1;
        await Install("303");
        Assert.Equal(2, fetched);

        // Rejects corrupt fetch
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            small.GetOrFetchChunkAsync(chunk, () => Task.FromResult(new byte[SampleBytes.Length]), null));

        // Single-flight coalescing
        var gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f1 = small.GetOrFetchChunkAsync(chunk, () => gate.Task, null);
        var f2 = small.GetOrFetchChunkAsync(chunk, () => throw new InvalidOperationException(), null);
        gate.SetResult(SampleBytes);
        Assert.Same(SampleBytes, await f1);
        Assert.Same(SampleBytes, await f2);
    }

    [Fact]
    public async Task PublicCache_CancellationIsIsolatedBetweenOwnerAndWaiter()
    {
        var cache = PublicCache.ForSession(isAuthenticated: false)!;
        var hash = SHA1.HashData(SampleBytes);
        var chunk = new DepotManifest.ChunkData(hash, 0, 0, 0, (uint)SampleBytes.Length);

        // (a) Cancelling owner (ctA) must NOT cancel coalesced waiter (ctB); waiter falls back and succeeds.
        var ownerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        var waiterFallbackCalls = 0;

        var ownerTask = cache.GetOrFetchChunkAsync(chunk, async () =>
        {
            ownerStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ctsA.Token);
            return SampleBytes;
        }, null, ctsA.Token);

        await ownerStarted.Task;

        var waiterTask = cache.GetOrFetchChunkAsync(chunk, () =>
        {
            Interlocked.Increment(ref waiterFallbackCalls);
            return Task.FromResult(SampleBytes);
        }, null, ctsB.Token);

        ctsA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ownerTask);
        Assert.Equal(SampleBytes, await waiterTask);
        Assert.Equal(1, waiterFallbackCalls);

        // (b) Cancelling waiter (ctD) unblocks immediately without waiting for owner (ctC).
        var payload2 = "OTHER_CHUNK_DATA"u8.ToArray();
        var chunk2 = new DepotManifest.ChunkData(SHA1.HashData(payload2), 0, 0, 0, (uint)payload2.Length);
        var owner2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner2Release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctsD = new CancellationTokenSource();

        var owner2Task = cache.GetOrFetchChunkAsync(chunk2, async () =>
        {
            owner2Started.SetResult();
            return await owner2Release.Task;
        }, null, CancellationToken.None);

        await owner2Started.Task;
        var waiter2Task = cache.GetOrFetchChunkAsync(chunk2, () => Task.FromResult(payload2), null, ctsD.Token);
        ctsD.Cancel();

        var finished = await Task.WhenAny(waiter2Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(waiter2Task, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter2Task);
        Assert.False(owner2Task.IsCompleted);

        owner2Release.SetResult(payload2);
        Assert.Equal(payload2, await owner2Task);
    }

    [Fact]
    public async Task PublicCache_WaiterFallbackEvictsDeadFlight_StressTest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var deadline = timeout.Token;
        // (1) Owner faults with IOException (100 trials): uncancelled waiter must ALWAYS succeed.
        for (var trial = 0; trial < 100; trial++)
        {
            var cache = PublicCache.ForSession(isAuthenticated: false)!;
            var payload = System.Text.Encoding.UTF8.GetBytes($"fault-{trial}");
            var chunk = new DepotManifest.ChunkData(SHA1.HashData(payload), 0, 0, 0, (uint)payload.Length);
            var gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            var owner = cache.GetOrFetchChunkAsync(chunk, () => gate.Task, null, CancellationToken.None);
            var waiter = cache.GetOrFetchChunkAsync(chunk, () => Task.FromResult(payload), null, CancellationToken.None);

            gate.SetException(new IOException("owner transient failure"));
            await Assert.ThrowsAsync<IOException>(() => owner.WaitAsync(deadline));
            Assert.Equal(payload, await waiter.WaitAsync(deadline));
        }

        // (2) Owner cancels via linked outer ctA mirroring FileMaterializer (100 trials).
        for (var trial = 0; trial < 100; trial++)
        {
            var cache = PublicCache.ForSession(isAuthenticated: false)!;
            var payload = System.Text.Encoding.UTF8.GetBytes($"cancel-{trial}");
            var chunk = new DepotManifest.ChunkData(SHA1.HashData(payload), 0, 0, 0, (uint)payload.Length);
            using var outerA = new CancellationTokenSource();
            using var linkedA = CancellationTokenSource.CreateLinkedTokenSource(outerA.Token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var owner = cache.GetOrFetchChunkAsync(chunk, async () =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, outerA.Token);
                return payload;
            }, null, linkedA.Token);

            await started.Task.WaitAsync(deadline);
            var waiter = cache.GetOrFetchChunkAsync(chunk, () => Task.FromResult(payload), null, CancellationToken.None);

            outerA.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.WaitAsync(deadline));
            Assert.Equal(payload, await waiter.WaitAsync(deadline));
        }

        // (3) End-to-end FileMaterializer (20 chunks, 2 concurrent downloads sharing PublicCache, 20 trials).
        var chunksData = Enumerable.Range(0, 20)
            .Select(i => System.Text.Encoding.UTF8.GetBytes($"shared-chunk-payload-{i:D4}"))
            .ToArray();
        var fullData = chunksData.SelectMany(b => b).ToArray();
        var sharedFile = new DepotManifest.FileData(
            "data/big.bin", new byte[20], 0, (ulong)fullData.Length, SHA1.HashData(fullData), "", false, 20);
        ulong off = 0;
        foreach (var cd in chunksData)
        {
            sharedFile.Chunks.Add(new DepotManifest.ChunkData(SHA1.HashData(cd), 0, off, 0, (uint)cd.Length));
            off += (ulong)cd.Length;
        }

        for (var trial = 0; trial < 20; trial++)
        {
            var cache = PublicCache.ForSession(isAuthenticated: false)!;
            using var ctsA = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            var firstHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var destA = Path.Combine(_root.FullName, $"stress-a-{trial}");
            var destB = Path.Combine(_root.FullName, $"stress-b-{trial}");

            var taskA = FileMaterializer.MaterializeAsync(destA, [sharedFile], async (chunk, buf) =>
            {
                firstHit.TrySetResult();
                await Task.Delay(Timeout.Infinite, ctsA.Token);
                Array.Copy(fullData, (int)chunk.Offset, buf, 0, buf.Length);
                return buf.Length;
            }, _ => { }, ctsA.Token, cache: cache);

            // B must not populate every flight before A has even entered its fetch.
            await firstHit.Task.WaitAsync(deadline);
            var taskB = FileMaterializer.MaterializeAsync(destB, [sharedFile], async (chunk, buf) =>
            {
                await Task.Yield();
                Array.Copy(fullData, (int)chunk.Offset, buf, 0, buf.Length);
                return buf.Length;
            }, _ => { }, deadline, cache: cache);

            ctsA.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskA.WaitAsync(deadline));
            await taskB.WaitAsync(deadline);
            Assert.Equal(fullData, File.ReadAllBytes(Path.Combine(destB, "data", "big.bin")));
        }
    }

    [Fact]
    public async Task CollectionDetails_EnforcesResultCodeAndFiltersNonOkChildren()
    {
        await using var client = new WorkshopVaultClient(new WorkshopOptions { DataDirectory = Path.Combine(_root.FullName, "coll-result") });

        static WorkshopItemDetails Item(ulong id, uint fileType, int resultCode, IReadOnlyList<ulong>? children = null) =>
            new(id, 294100, 294100, $"item-{id}", "", 1, 0,
                DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(100),
                WorkshopVisibility.Public, false, fileType, [], children ?? [], "", 0, "", "", resultCode);

        // ResultCode = 9 (FileNotFound) -> NotFound (NOT InvalidArgument).
        var notFound = Assert.Throws<WorkshopException>(() => client.ValidateCollectionDetails(Item(111, 0, (int)EResult.FileNotFound)));
        Assert.Equal(WorkshopErrorKind.NotFound, notFound.Kind);

        // ResultCode = 15 (AccessDenied) while anonymous -> RequiresLogin.
        var anonDenied = Assert.Throws<WorkshopException>(() => client.ValidateCollectionDetails(Item(222, 0, (int)EResult.AccessDenied)));
        Assert.Equal(WorkshopErrorKind.RequiresLogin, anonDenied.Kind);

        // ResultCode = 15 (AccessDenied) while authenticated -> AccessDenied.
        typeof(WorkshopVaultClient).GetField("_isAnonymous", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(client, false);
        var authDenied = Assert.Throws<WorkshopException>(() => client.ValidateCollectionDetails(Item(222, 0, (int)EResult.AccessDenied)));
        Assert.Equal(WorkshopErrorKind.AccessDenied, authDenied.Kind);

        // Non-OK child entries are excluded from ChildItems.
        var collection = Item(333, 2, (int)EResult.OK, [10, 20, 30]);
        var childMap = new Dictionary<ulong, WorkshopItemDetails>
        {
            [10] = Item(10, 0, (int)EResult.OK),
            [20] = Item(20, 0, (int)EResult.FileNotFound),
            [30] = Item(30, 0, (int)EResult.OK)
        };
        var built = client.BuildCollectionDetails(collection, childMap);
        Assert.Equal([10UL, 30UL], built.ChildItems.Select(c => c.PublishedFileId).ToArray());
    }

    [Fact]
    public async Task VersionResolver_StrictPinningNeverSubstitutesLatest()
    {
        Assert.Equal("fix\nline", VersionResolver.SanitizeNotes(" fix\r\nline\u001b\u0000 "));
        Assert.Equal(8192, VersionResolver.SanitizeNotes(new string('a', 9000)).Length);

        var current = new WorkshopRevision(99, DateTimeOffset.FromUnixTimeSeconds(200), 200, "", "");
        const ulong historical = ulong.MaxValue - 1;
        var histRev = new WorkshopRevision(historical, DateTimeOffset.FromUnixTimeSeconds(100), 100, "", "");

        Task<(IReadOnlyList<WorkshopRevision> Rows, uint Total)> Read(uint offset, CancellationToken _) =>
            Task.FromResult<(IReadOnlyList<WorkshopRevision>, uint)>((offset == 0 ? [current] : [histRev], 2u));

        Assert.Equal(current with { IsCurrent = true },
            await VersionResolver.ResolvePinnedAsync(42, 99, current, (_, _) => throw new InvalidOperationException()));

        var found = await VersionResolver.ResolvePinnedAsync(42, historical, current, Read);
        Assert.Equal(historical, found.ManifestId);
        Assert.Equal(100u, found.Timestamp);

        var ex = await Assert.ThrowsAsync<WorkshopException>(() =>
            VersionResolver.ResolvePinnedAsync(42, 88, current, Read));
        Assert.Equal(WorkshopErrorKind.PurgedOrUnavailableManifest, ex.Kind);

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            VersionResolver.ResolvePinnedAsync(42, historical, current, Read,
                progress: new SynchronousProgress<uint>(_ => cts.Cancel()), ct: cts.Token));
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
