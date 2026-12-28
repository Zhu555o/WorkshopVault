using System.Net;
using SteamKit2;
using SteamKit2.Discovery;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// Bounds individual Steam HTTP directory discovery requests to a strict timeout.
/// </summary>
internal sealed class DirectoryDeadline(HttpMessageHandler inner, TimeSpan timeout) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        var response = await base.SendAsync(request, budget.Token);
        try
        {
            await response.Content.LoadIntoBufferAsync(1024 * 1024, budget.Token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Caches Steam's public CM server list (<c>steam-cm-v1.bin</c>) with atomic writes and TTL expiry.
/// Contains only public server addresses, never credentials or CDN tokens.
/// </summary>
public sealed class DirectoryCache(string path, TimeSpan? ttl = null)
{
    private readonly string _path = Path.GetFullPath(path);
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromHours(2);

    public string CachePath => _path;

    public async Task<ServerRecord[]> ReadAsync()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length is 0 or > 262144 || info.LinkTarget != null ||
                DateTime.UtcNow - info.LastWriteTimeUtc > _ttl)
                return [];
            var provider = new FileStorageServerListProvider(_path);
            return (await provider.FetchServerListAsync()).ToArray();
        }
        catch
        {
            return [];
        }
    }

    public async Task SaveAsync(ServerRecord[] servers)
    {
        if (servers.Length == 0) return;
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await new FileStorageServerListProvider(temp).UpdateServerListAsync(servers);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<bool> PrepareAsync(SteamConfiguration config, CancellationToken ct)
    {
        var servers = await ReadAsync();
        var cached = servers.Length > 0;

        for (var i = 0; servers.Length == 0 && i < 2; i++)
        {
            try
            {
                servers = (await SteamDirectory.LoadAsync(config, ct).WaitAsync(TimeSpan.FromSeconds(6), ct)).ToArray();
            }
            catch when (!ct.IsCancellationRequested) { }
        }

        if (servers.Length == 0)
        {
            config.ServerList.ReplaceList(
            [
                ServerRecord.CreateWebSocketServer(SmartCMServerList.DefaultServerWebsocket),
                ServerRecord.CreateDnsSocketServer(SmartCMServerList.DefaultServerNetfilter)
            ], false, DateTime.UtcNow);
            return false;
        }

        config.ServerList.ReplaceList(servers, false, DateTime.UtcNow);
        if (!cached) await SaveAsync(servers);
        return cached;
    }

    public void Invalidate()
    {
        try { if (File.Exists(_path)) File.Delete(_path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static HttpClient CreateWebApiClient(TimeSpan timeout, string? proxyUrl)
    {
        var sockets = ProxyHelper.CreateSocketsHandler(proxyUrl);
        return new HttpClient(new DirectoryDeadline(sockets, timeout));
    }
}

internal static class ProxyHelper
{
    public static SocketsHttpHandler CreateSocketsHandler(string? proxyUrl)
    {
        var handler = new SocketsHttpHandler { UseCookies = false };
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var uri) ||
                string.IsNullOrEmpty(uri.Host) ||
                uri.Scheme is not ("http" or "https" or "socks5" or "socks4" or "socks4a"))
            {
                throw new WorkshopException(
                    WorkshopErrorKind.InvalidArgument,
                    "ProxyUrl must be a valid absolute http://, https://, socks4://, socks4a://, or socks5:// URL.");
            }
            handler.Proxy = new WebProxy(uri);
            handler.UseProxy = true;
        }
        return handler;
    }
}
