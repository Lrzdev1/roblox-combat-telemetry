using System.Collections.Concurrent;
using CombatTelemetry.Ingestion;
using CombatTelemetry.OpenCloud;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Draining;

public enum CycleOutcome
{
    NotConfigured,
    LeaseHeldElsewhere,
    Completed,
}

public sealed record CycleResult(CycleOutcome Outcome, int Drained = 0, int OpenKeys = 0, int OpenStudioKeys = 0, bool OutOfTime = false);

/// <summary>
/// One drain cycle (docs/ARQUITETURA.md §4.2): take the lease in _meta, walk hourly scopes from the cursor to now,
/// GET closed batches, ingest them in one SQLite transaction, then DELETE them from the data store.
/// Open batches are only read ("tail") so Studio sessions show up while they are still running.
/// </summary>
public sealed class Drainer(
    OpenCloudClient client,
    Ingestor ingestor,
    SettingsStore settings,
    KeyVault vault,
    DrainerStatus status,
    TimeProvider time,
    ILogger<Drainer> log)
{
    public const int GraceSeconds = 120;
    public const int LeaseSeconds = 900;
    public const int MaxHoursPerCycle = 48;
    public const int MaxOpenLiveKeysToTail = 15;
    private const int MaxListPages = 400;

    /// <summary>
    /// Work per cycle is time-boxed so the lease (renewed at the start when less than
    /// <see cref="LeaseRenewBelowSeconds"/> remain) can never expire mid-cycle. Progress is kept in the cursors.
    /// </summary>
    public static readonly TimeSpan CycleBudget = TimeSpan.FromMinutes(5);
    private const int LeaseRenewBelowSeconds = LeaseSeconds * 2 / 3;
    private const int HeartbeatSeconds = 300;
    private static readonly TimeSpan LiveTailInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastTail = new();
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    /// <summary>Jitter before re-reading the lease; overridable in tests.</summary>
    public Func<TimeSpan> LeaseReadBackDelay { get; set; } = () => TimeSpan.FromMilliseconds(Random.Shared.Next(1000, 3000));

    public OpenCloudTarget? CurrentTarget()
    {
        var universe = settings.UniverseId;
        var key = vault.Get();
        return universe is null || key is null ? null : new OpenCloudTarget(universe.Value, settings.DataStoreName, key);
    }

    public async Task<CycleResult> RunCycleAsync(CancellationToken ct)
    {
        var target = CurrentTarget();
        if (target is null)
        {
            status.Set(DrainerStates.NotConfigured);
            return new CycleResult(CycleOutcome.NotConfigured);
        }

        var startedLocal = time.GetUtcNow();
        var deadline = startedLocal + CycleBudget;
        status.CycleStarted(startedLocal);

        // 1. _meta + lease (one drainer per experience).
        var metaEntry = await client.GetEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, ct);
        var serverNow = metaEntry?.ServerTime ?? time.GetUtcNow();
        var nowS = serverNow.ToUnixTimeSeconds();
        var meta = metaEntry is null ? null : MetaDocument.Parse(metaEntry.Value);
        var myId = settings.MachineId;
        var metaDirty = meta is null;
        meta ??= MetaDocument.CreateDefault(nowS);

        if (meta.Lease is { } held && held.MachineId != myId && held.ExpiresUtc > nowS)
        {
            status.Set(DrainerStates.LeaseHeldElsewhere,
                $"Another PC ({held.MachineId}) is draining this experience until {DateTimeOffset.FromUnixTimeSeconds(held.ExpiresUtc):u}.");
            return new CycleResult(CycleOutcome.LeaseHeldElsewhere);
        }

        // Taking over from another PC (or from nobody): resume from the shared cursors, not only ours.
        var takingOver = meta.Lease?.MachineId != myId;
        if (takingOver || meta.Lease!.ExpiresUtc - nowS < LeaseRenewBelowSeconds)
        {
            meta.Lease = new MetaLease { MachineId = myId, ExpiresUtc = nowS + LeaseSeconds };
            await client.PutEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, meta.ToJsonNode(), ct);

            await Task.Delay(LeaseReadBackDelay(), time, ct);
            var check = await client.GetEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, ct);
            var checkMeta = check is null ? null : MetaDocument.Parse(check.Value);
            if (checkMeta?.Lease?.MachineId != myId)
            {
                status.Set(DrainerStates.LeaseHeldElsewhere, "Another PC took the drain lease for this experience.");
                return new CycleResult(CycleOutcome.LeaseHeldElsewhere);
            }

            meta = checkMeta;
            metaDirty = false;
        }

        // 2. Walk hourly scopes.
        var currentHour = ScopeNames.HourStart(nowS);
        var oldestAllowed = currentHour - (Math.Clamp(meta.HardStopHours, 1, 24 * 60) * 3600L);
        var totals = new ScanTotals();

        foreach (var prefix in ScopeNames.Prefixes)
        {
            var windowSec = meta.WindowSecondsFor(prefix);
            var cursor = StartCursor(prefix, meta, takingOver, nowS);
            cursor = Math.Max(cursor, oldestAllowed - 3600);

            var contiguous = true;
            var scanned = 0;
            for (var hour = cursor + 3600; hour <= currentHour && scanned < MaxHoursPerCycle; hour += 3600, scanned++)
            {
                if (time.GetUtcNow() >= deadline)
                {
                    totals.OutOfTime = true;
                    break;
                }

                var scan = await ScanScopeAsync(target, prefix, hour, windowSec, nowS, deadline, ct);
                totals.Add(scan, prefix);
                var hourClosed = nowS > hour + 3600 + windowSec + GraceSeconds + 600;
                if (contiguous && hourClosed && scan.Remaining == 0)
                {
                    settings.SetCursor(prefix, hour);
                }
                else
                {
                    contiguous = false;
                }
            }
        }

        // Occasionally re-check the last day behind the cursors for very late writes.
        if (!totals.OutOfTime && serverNow - _lastSweep > SweepInterval)
        {
            _lastSweep = serverNow;
            foreach (var prefix in ScopeNames.Prefixes)
            {
                var cursor = settings.GetCursor(prefix);
                if (cursor is null)
                {
                    continue;
                }

                var windowSec = meta.WindowSecondsFor(prefix);
                for (var hour = cursor.Value - (23 * 3600L); hour <= cursor.Value && time.GetUtcNow() < deadline; hour += 3600)
                {
                    if (hour >= oldestAllowed)
                    {
                        totals.Add(await ScanScopeAsync(target, prefix, hour, windowSec, nowS, deadline, ct), prefix);
                    }
                }
            }
        }

        // 3. Heartbeat for the SDK (lastDrainUtc, mode), shared cursors and lease renewal.
        var endS = nowS + (long)(time.GetUtcNow() - startedLocal).TotalSeconds;
        var newMode = totals.Unsupported ? "degraded" : "normal";
        var cursors = CurrentCursors();
        var due = metaDirty
            || (meta.Mode != newMode && meta.Mode != "paused")
            || endS - meta.LastDrainUtc >= HeartbeatSeconds
            || !SameCursors(meta.Cursors, cursors);
        if (due)
        {
            // Re-read so a lease taken by another PC is never overwritten with a stale copy.
            var fresh = await client.GetEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, ct);
            var latest = fresh is null ? meta : MetaDocument.Parse(fresh.Value) ?? meta;
            if (latest.Lease is { } other && other.MachineId != myId && other.ExpiresUtc > endS)
            {
                status.Set(DrainerStates.LeaseHeldElsewhere, "Another PC took the drain lease for this experience.");
                return new CycleResult(CycleOutcome.LeaseHeldElsewhere, totals.Drained, totals.Remaining, totals.OpenStudio);
            }

            if (latest.Mode != "paused")
            {
                latest.Mode = newMode;
            }

            latest.LastDrainUtc = endS;
            latest.Cursors = cursors;
            latest.Lease = new MetaLease { MachineId = myId, ExpiresUtc = endS + LeaseSeconds };
            await client.PutEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, latest.ToJsonNode(), ct);
        }

        var warning = totals.Unsupported
            ? "Some batches use a newer schema than this app supports. Update Combat Telemetry; those batches stay safe in Roblox until then."
            : null;
        status.CycleSucceeded(serverNow, totals.Remaining, warning);
        if (totals.Drained > 0)
        {
            log.LogInformation("Drained {Count} batch(es) from Open Cloud.", totals.Drained);
        }

        return new CycleResult(CycleOutcome.Completed, totals.Drained, totals.Remaining, totals.OpenStudio, totals.OutOfTime);
    }

    /// <summary>
    /// Where to resume walking hourly scopes. Normally this PC's own cursor; when taking the lease over, the older of
    /// ours and the shared one in _meta, so hours another drainer left behind are never skipped.
    /// </summary>
    private long StartCursor(string prefix, MetaDocument meta, bool takingOver, long nowS)
    {
        var local = settings.GetCursor(prefix);
        long? shared = meta.Cursors is { } c && c.TryGetValue(prefix, out var v) ? v : null;
        if (local is not null && (!takingOver || shared is null))
        {
            return local.Value;
        }

        if (local is not null && shared is not null)
        {
            return Math.Min(local.Value, shared.Value);
        }

        // First run anywhere: start a few hours before the last known drain.
        return shared ?? (ScopeNames.HourStart(meta.LastDrainUtc > 0 ? meta.LastDrainUtc : nowS) - (6 * 3600));
    }

    private Dictionary<string, long>? CurrentCursors()
    {
        var map = new Dictionary<string, long>();
        foreach (var prefix in ScopeNames.Prefixes)
        {
            if (settings.GetCursor(prefix) is { } cursor)
            {
                map[prefix] = cursor;
            }
        }

        return map.Count == 0 ? null : map;
    }

    private static bool SameCursors(Dictionary<string, long>? a, Dictionary<string, long>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a is null || a.All(kv => b!.TryGetValue(kv.Key, out var v) && v == kv.Value));

    private async Task<ScanResult> ScanScopeAsync(
        OpenCloudTarget target, string prefix, long hour, int windowSec, long nowS, DateTimeOffset deadline, CancellationToken ct)
    {
        var scope = ScopeNames.ForHour(prefix, hour);
        var ids = new List<string>();
        string? token = null;
        var pages = 0;
        do
        {
            var page = await client.ListEntriesAsync(target, scope, token, 256, ct);
            ids.AddRange(page.EntryIds);
            token = page.NextPageToken;
            pages++;
        }
        while (token is not null && pages < MaxListPages);

        var keys = new List<(string Id, BatchKey Key)>();
        foreach (var id in ids)
        {
            if (id.StartsWith('_'))
            {
                continue;
            }

            if (BatchKey.TryParse(id, out var key))
            {
                keys.Add((id, key));
            }
            else
            {
                log.LogDebug("Ignoring foreign key {Id} in scope {Scope}.", id, scope);
            }
        }

        var maxPart = keys
            .GroupBy(k => (k.Key.WindowStart, k.Key.Sid))
            .ToDictionary(g => g.Key, g => g.Max(k => k.Key.Part));

        var openKeys = keys.Count(k => !IsClosed(k.Key, windowSec, nowS, maxPart));
        var tailLive = settings.LiveTail && openKeys <= MaxOpenLiveKeysToTail;

        // Pages beyond the cap are still there: never let the cursor pass this hour.
        var result = new ScanResult { Remaining = token is null ? 0 : 1 };
        foreach (var (id, key) in keys.OrderBy(k => k.Key.WindowStart).ThenBy(k => k.Key.Sid, StringComparer.Ordinal).ThenBy(k => k.Key.Part))
        {
            if (time.GetUtcNow() >= deadline)
            {
                result.Remaining++;
                continue;
            }

            if (IsClosed(key, windowSec, nowS, maxPart))
            {
                var higherPart = key.Part < maxPart[(key.WindowStart, key.Sid)];
                var outcome = await DrainEntryAsync(target, scope, id, delete: true, higherPart, nowS, ct);
                if (outcome == EntryOutcome.Unsupported)
                {
                    result.Unsupported = true;
                    result.Remaining++;
                }
                else if (outcome is EntryOutcome.Drained or EntryOutcome.Quarantined)
                {
                    result.Drained++;
                    _lastTail.TryRemove(scope + "/" + id, out _);
                }
                else if (outcome == EntryOutcome.Tailed)
                {
                    // Its own window length says it is still open (e.g. the configured window changed).
                    result.Remaining++;
                    result.Open++;
                }

                continue;
            }

            result.Remaining++;
            result.Open++;
            var isStudio = prefix == ScopeNames.StudioPrefix;
            if (isStudio || (tailLive && TailDue(scope + "/" + id)))
            {
                await DrainEntryAsync(target, scope, id, delete: false, higherPart: false, nowS, ct);
            }
        }

        if (result.Drained > 0)
        {
            status.AddDrained(result.Drained);
        }

        return result;
    }

    private bool TailDue(string fullKey)
    {
        var now = time.GetUtcNow();
        if (_lastTail.TryGetValue(fullKey, out var last) && now - last < LiveTailInterval)
        {
            return false;
        }

        _lastTail[fullKey] = now;
        return true;
    }

    private static bool IsClosed(BatchKey key, int windowSec, long nowS, Dictionary<(long, string), int> maxPart) =>
        nowS > key.WindowStart + windowSec + GraceSeconds || key.Part < maxPart[(key.WindowStart, key.Sid)];

    private enum EntryOutcome
    {
        Drained,
        Tailed,
        Unsupported,
        Quarantined,
        Missing,
    }

    private async Task<EntryOutcome> DrainEntryAsync(
        OpenCloudTarget target, string scope, string id, bool delete, bool higherPart, long nowS, CancellationToken ct)
    {
        var entry = await client.GetEntryAsync(target, scope, id, ct);
        if (entry is null)
        {
            return EntryOutcome.Missing;
        }

        var decoded = BatchDecoder.Decode(entry.Value);
        switch (decoded.Status)
        {
            case DecodeStatus.Ok:
                var batch = decoded.Batch!;
                await ingestor.IngestAsync(batch, "opencloud", ct);
                var closedByOwnWindow = nowS > batch.WindowStart + batch.WindowLength + GraceSeconds;
                if (!delete || !(higherPart || closedByOwnWindow))
                {
                    return EntryOutcome.Tailed;
                }

                // Delete only after the SQLite commit: a crash here means the next cycle re-reads it idempotently.
                await client.DeleteEntryAsync(target, scope, id, ct);
                return EntryOutcome.Drained;

            case DecodeStatus.UnsupportedVersion:
                return EntryOutcome.Unsupported;

            default:
                if (!delete)
                {
                    return EntryOutcome.Tailed;
                }

                log.LogWarning("Quarantining malformed batch {Scope}/{Id}: {Error}", scope, id, decoded.Error);
                await ingestor.QuarantineAsync(scope, id, decoded.Error ?? "malformed", entry.Value.GetRawText(), ct);
                await client.DeleteEntryAsync(target, scope, id, ct);
                return EntryOutcome.Quarantined;
        }
    }

    private sealed class ScanResult
    {
        public int Drained { get; set; }
        public int Remaining { get; set; }
        public int Open { get; set; }
        public bool Unsupported { get; set; }
    }

    private sealed class ScanTotals
    {
        public int Drained { get; private set; }
        public int Remaining { get; private set; }
        public int OpenStudio { get; private set; }
        public bool Unsupported { get; private set; }
        public bool OutOfTime { get; set; }

        public void Add(ScanResult r, string prefix)
        {
            Drained += r.Drained;
            Remaining += r.Remaining;
            Unsupported |= r.Unsupported;
            if (prefix == ScopeNames.StudioPrefix)
            {
                OpenStudio += r.Open;
            }
        }
    }
}
