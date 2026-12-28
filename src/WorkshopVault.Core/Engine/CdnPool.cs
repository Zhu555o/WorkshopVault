using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using SteamKit2;
using SteamKit2.CDN;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// HTTPS-only CDN server pool with EWMA latency ranking, single-probe-per-unproven-host
/// throttling, TLS error retirement, and retry/switch telemetry counters.
/// </summary>
public sealed class CdnPool(Server[] servers)
{
    private readonly Server[] _servers = servers;
    private readonly bool[] _rejected = new bool[servers.Length];
    private readonly double[] _cost = new double[servers.Length];
    private readonly int[] _busy = new int[servers.Length];

    public int Retries { get; private set; }
    public int Switches { get; private set; }
    public int ServerCount => _servers.Length;

    /// <summary>
    /// Upgrades Steam-assigned DNS hostnames listed on HTTP to HTTPS on port 443.
    /// Rejects raw IP plaintext hosts so transfers never downgrade to unencrypted HTTP.
    /// </summary>
    public static Server? ToHttpsOnly(Server server)
    {
        if (server.Protocol == Server.ConnectionProtocol.HTTPS) return server;
        if (Uri.CheckHostName(server.Host) != UriHostNameType.Dns) return null;
        return (Server)new DnsEndPoint(server.Host!, 443);
    }

    public CdnPool Fork() => new(_servers);

    public void ResetCounters()
    {
        Retries = 0;
        Switches = 0;
    }

    public async Task<T> FetchAsync<T>(Func<Server, Task<T>> request, CancellationToken ct)
    {
        if (_servers.Length == 0)
            throw new WorkshopException(WorkshopErrorKind.NetworkError, "No HTTPS-capable Steam CDN servers were available.");

        var tried = new HashSet<int>();
        Exception? lastError = null;
        var maxAttempts = Math.Min(3, _servers.Length);

        while (tried.Count < maxAttempts)
        {
            ct.ThrowIfCancellationRequested();
            int index;
            double Score(int j) => j < 0
                ? double.MaxValue
                : _cost[j] == 0 && _busy[j] > 0 ? 60000 + _busy[j] : _cost[j] + _busy[j] * 500;

            lock (_cost)
            {
                index = Enumerable.Range(0, _servers.Length)
                    .Where(j => !_rejected[j] && !tried.Contains(j))
                    .DefaultIfEmpty(-1)
                    .MinBy(Score);
                if (index < 0) break;
                _busy[index]++;
                if (tried.Count > 0)
                {
                    Retries++;
                    Switches++;
                }
            }

            tried.Add(index);
            var start = Stopwatch.StartNew();
            double sample = 30000;
            try
            {
                var result = await request(_servers[index]).WaitAsync(ct);
                sample = start.Elapsed.TotalMilliseconds;
                return result;
            }
            catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
            {
                lastError = ex;
                lock (_cost) _rejected[index] = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastError = ex;
            }
            finally
            {
                lock (_cost)
                {
                    _busy[index]--;
                    _cost[index] = _cost[index] == 0 ? sample : _cost[index] * 0.7 + sample * 0.3;
                }
            }
        }

        if (lastError is SteamKitWebRequestException skEx)
            throw WorkshopException.FromHttpStatus(skEx.StatusCode, "Steam CDN request");

        throw new WorkshopException(
            WorkshopErrorKind.NetworkError,
            "Steam CDN request failed across all attempted HTTPS servers.",
            lastError);
    }
}

/// <summary>
/// Lazily requests per-host CDN authentication tokens only after a server responds with HTTP 403.
/// Tokens are cached in memory per (appId, depotId, host) and never persisted or logged.
/// Failed token fetches are evicted and per-request cancellation never poisons other callers.
/// </summary>
public sealed class ServerAccess(Func<string, Task<SteamContent.CDNAuthToken>> tokenFetcher, CancellationToken defaultCt = default)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _tokens = new(StringComparer.OrdinalIgnoreCase);

    private async Task<string> FetchTokenAsync(string host)
    {
        var response = await tokenFetcher(host).WaitAsync(TimeSpan.FromSeconds(10), defaultCt).ConfigureAwait(false);
        if (response.Result != EResult.OK || string.IsNullOrEmpty(response.Token))
            throw WorkshopException.FromSteamResult(response.Result, "CDN auth token lookup");
        return response.Token;
    }

    private async Task<string> GetOrFetchTokenAsync(string host, CancellationToken requestCt)
    {
        var lazy = _tokens.GetOrAdd(host, h => new Lazy<Task<string>>(() => FetchTokenAsync(h)));
        Task<string> task;
        try
        {
            task = lazy.Value;
        }
        catch
        {
            _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(host, lazy));
            throw;
        }

        try
        {
            return await task.WaitAsync(requestCt).ConfigureAwait(false);
        }
        catch
        {
            if (task.IsFaulted || task.IsCanceled)
                _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(host, lazy));
            throw;
        }
    }

    public Task<T> RequestAsync<T>(string host, Func<string?, Task<T>> request) =>
        RequestAsync(host, request, CancellationToken.None);

    public async Task<T> RequestAsync<T>(string host, Func<string?, Task<T>> request, CancellationToken ct)
    {
        if (_tokens.TryGetValue(host, out var known))
        {
            string cachedToken;
            try
            {
                cachedToken = await known.Value.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                if (known.IsValueCreated && (known.Value.IsFaulted || known.Value.IsCanceled))
                    _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(host, known));
                throw;
            }

            try
            {
                return await request(cachedToken).ConfigureAwait(false);
            }
            catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                // Cached token may have expired: evict this instance and retry once with a fresh token.
                _tokens.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(host, known));
                var freshToken = await GetOrFetchTokenAsync(host, ct).ConfigureAwait(false);
                return await request(freshToken).ConfigureAwait(false);
            }
        }

        try
        {
            return await request(null).ConfigureAwait(false);
        }
        catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            var token = await GetOrFetchTokenAsync(host, ct).ConfigureAwait(false);
            return await request(token).ConfigureAwait(false);
        }
    }
}
