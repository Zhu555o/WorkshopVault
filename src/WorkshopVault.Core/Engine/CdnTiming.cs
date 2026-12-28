using System.Diagnostics;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// Instruments fresh CDN TCP/TLS connection readiness via <see cref="SocketsHttpHandler.PlaintextStreamFilter"/>
/// without altering certificate checks, streams, or pooled connections.
/// </summary>
public sealed class CdnTiming(string? proxyUrl = null)
{
    private sealed class Sample
    {
        public long ReadyMs = -1;
    }

    private sealed record Stamp(Sample Sample, long Start);

    private static readonly HttpRequestOptionsKey<Stamp> TimingKey = new("workshopvault.cdn.clock");
    private readonly AsyncLocal<Sample?> _current = new();

    public AsyncLocal<bool> Speculative { get; } = new();

    private Sample Active => _current.Value ??= new Sample();

    public void BeginItem() => _current.Value = new Sample();

    public long? ReadyMs
    {
        get
        {
            var ms = Interlocked.Read(ref Active.ReadyMs);
            return ms < 0 ? null : ms;
        }
    }

    private sealed class StampHandler(CdnTiming owner, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!owner.Speculative.Value)
                request.Options.Set(TimingKey, new Stamp(owner.Active, Stopwatch.GetTimestamp()));
            return base.SendAsync(request, ct);
        }
    }

    public HttpClient CreateClient()
    {
        var sockets = ProxyHelper.CreateSocketsHandler(proxyUrl);
        sockets.PlaintextStreamFilter = (ctx, _) =>
        {
            if (ctx.InitialRequestMessage.Options.TryGetValue(TimingKey, out var stamp))
            {
                var ms = (long)Stopwatch.GetElapsedTime(stamp.Start).TotalMilliseconds;
                Interlocked.CompareExchange(ref stamp.Sample.ReadyMs, ms, -1);
            }
            return ValueTask.FromResult(ctx.PlaintextStream);
        };
        return new HttpClient(new StampHandler(this, sockets));
    }
}
