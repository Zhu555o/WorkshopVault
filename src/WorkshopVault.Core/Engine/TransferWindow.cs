namespace WorkshopVault.Core.Engine;

/// <summary>
/// Adaptive per-batch chunk concurrency window (scales down toward 4 on retries or slow writes,
/// recovers +2 slots per clean 64-chunk cycle up to the memory-derived ceiling).
/// </summary>
public sealed class TransferWindow(int cap) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, cap), Math.Max(1, cap));
    private readonly int _capacity = Math.Max(1, cap);
    private int _ceiling = Math.Max(1, cap);
    private int _held;
    private int _completed;
    private int _slow;
    private int _retries;

    public int Limit { get; private set; } = Math.Max(1, cap);

    public void Clamp(int width)
    {
        if (width < 1) width = 1;
        lock (_slots)
        {
            _ceiling = Math.Min(_ceiling, width);
            Limit = Math.Min(Limit, _ceiling);
            while (_held < _capacity - Limit && _slots.Wait(0)) _held++;
        }
    }

    public void Retry() => Interlocked.Increment(ref _retries);

    public Task EnterAsync(CancellationToken ct) => _slots.WaitAsync(ct);

    public void Leave(long writeMs)
    {
        lock (_slots)
        {
            if (writeMs >= 80) _slow++;
            if (++_completed >= 64)
            {
                var errors = Interlocked.Exchange(ref _retries, 0);
                if (errors >= 4 || _slow >= 8) Limit = Math.Max(Math.Min(4, _ceiling), Limit / 2);
                else if (errors == 0 && _slow < 2) Limit = Math.Min(_ceiling, Limit + 2);
                _completed = _slow = 0;
            }
            var target = _capacity - Limit;
            if (_held < target) { _held++; return; }
            _slots.Release(1 + _held - target);
            _held = target;
        }
    }

    public void Dispose() => _slots.Dispose();
}
