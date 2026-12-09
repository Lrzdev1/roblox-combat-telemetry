namespace CombatTelemetry.Draining;

public static class DrainerStates
{
    public const string NotConfigured = "not_configured";
    public const string Idle = "idle";
    public const string Draining = "draining";
    public const string Backoff = "backoff";
    public const string Error = "error";
    public const string LeaseHeldElsewhere = "lease_held_elsewhere";
}

/// <summary>Thread-safe snapshot of what the drainer is doing, for /api/status.</summary>
public sealed class DrainerStatus
{
    private readonly object _gate = new();
    private string _state = DrainerStates.NotConfigured;
    private DateTimeOffset? _lastRun;
    private DateTimeOffset? _lastSuccess;
    private string? _lastError;
    private long _pending;
    private long _drained;

    public void Set(string state, string? error = null)
    {
        lock (_gate)
        {
            _state = state;
            if (error is not null)
            {
                _lastError = error;
            }
        }
    }

    public void CycleStarted(DateTimeOffset now)
    {
        lock (_gate)
        {
            _state = DrainerStates.Draining;
            _lastRun = now;
        }
    }

    public void CycleSucceeded(DateTimeOffset now, long pending, string? warning)
    {
        lock (_gate)
        {
            _state = DrainerStates.Idle;
            _lastSuccess = now;
            _pending = pending;
            _lastError = warning;
        }
    }

    public void AddDrained(long count)
    {
        lock (_gate)
        {
            _drained += count;
        }
    }

    public DrainerSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new DrainerSnapshot(_state, _lastRun, _lastSuccess, _lastError, _pending, _drained);
        }
    }
}

public sealed record DrainerSnapshot(string State, DateTimeOffset? LastRunUtc, DateTimeOffset? LastSuccessUtc, string? LastError, long PendingKeys, long DrainedKeys);
