namespace CombatTelemetry.Draining;

/// <summary>
/// Lets drain cycles and profile changes take turns. A cycle always finishes or is cancelled before a profile
/// is switched or deleted, so a cycle can never read from one game and write into another game's database.
/// </summary>
public sealed class DrainGate
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _current;
    private int _waitingExclusive;

    /// <summary>Waits for a free turn and returns a token that is cancelled when an exclusive operation asks for it.</summary>
    public async Task<CycleScope> BeginCycleAsync(CancellationToken stopping)
    {
        while (true)
        {
            while (Volatile.Read(ref _waitingExclusive) > 0)
            {
                await Task.Delay(25, stopping);
            }

            await _turn.WaitAsync(stopping);
            if (Volatile.Read(ref _waitingExclusive) > 0)
            {
                _turn.Release();
                continue;
            }

            CancellationTokenSource cts;
            lock (_gate)
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                _current = cts;
            }

            return new CycleScope(this, cts);
        }
    }

    /// <summary>Cancels the running cycle (if any), waits for it to stop and holds the gate until disposed.</summary>
    public async Task<IDisposable> BeginExclusiveAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _waitingExclusive);
        try
        {
            lock (_gate)
            {
                _current?.Cancel();
            }

            await _turn.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waitingExclusive);
        }

        return new Releaser(_turn);
    }

    private void End(CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, cts))
            {
                _current = null;
            }
        }

        cts.Dispose();
        _turn.Release();
    }

    public sealed class CycleScope(DrainGate gate, CancellationTokenSource cts) : IDisposable
    {
        private int _disposed;

        public CancellationToken Token => cts.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.End(cts);
            }
        }
    }

    private sealed class Releaser(SemaphoreSlim turn) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                turn.Release();
            }
        }
    }
}
