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
public static class DrainerErrorKinds
{
    /// <summary>Open Cloud answered 401/403: the API key is wrong, revoked, expired or missing permissions.</summary>
    public const string Auth = "auth";
    /// <summary>Network trouble, throttling or a 5xx: the drainer keeps retrying on its own.</summary>
    public const string Transient = "transient";
    public const string Unexpected = "unexpected";
}

public sealed class DrainerStatus
{
    private readonly object _gate = new();
    private string _state = DrainerStates.NotConfigured;
    private DateTimeOffset? _lastRun;
    private DateTimeOffset? _lastSuccess;
    private string? _lastError;
    private string? _errorKind;
    private long _pending;
    private long _drained;

    public void Set(string state, string? error = null, string? errorKind = null)
    {
        lock (_gate)
        {
            _state = state;
            if (error is not null)
            {
                _lastError = error;
                _errorKind = errorKind;
            }
        }
    }

    /// <summary>Forgets everything: the app now looks at another profile.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _state = DrainerStates.NotConfigured;
            _lastRun = null;
            _lastSuccess = null;
            _lastError = null;
            _errorKind = null;
            _pending = 0;
            _drained = 0;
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
            _errorKind = null;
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
            return new DrainerSnapshot(_state, _lastRun, _lastSuccess, _lastError, _pending, _drained, _errorKind);
        }
    }
}

public sealed record DrainerSnapshot(string State, DateTimeOffset? LastRunUtc, DateTimeOffset? LastSuccessUtc, string? LastError, long PendingKeys, long DrainedKeys, string? ErrorKind = null);
