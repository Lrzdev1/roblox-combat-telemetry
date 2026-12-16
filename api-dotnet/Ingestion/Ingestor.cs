using Microsoft.Data.Sqlite;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Ingestion;

public sealed record IngestResult(string BatchKey, int NewEvents);

/// <summary>
/// Writes a decoded batch into SQLite in one transaction. Idempotent: raw events are unique per (batch_key, idx)
/// and counters are upserted with MAX() per column, so re-reading a batch (live tail, late rewrite) never double counts.
/// </summary>
public sealed class Ingestor(Database db, TimeProvider time)
{
    public long LastBridgeBatchMs { get; private set; }
    public long BridgeBatches { get; private set; }

    public void ResetBridgeStats()
    {
        LastBridgeBatchMs = 0;
        BridgeBatches = 0;
    }

    public async Task<IngestResult> IngestAsync(DecodedBatch batch, string origin, CancellationToken ct = default)
    {
        await db.WriteLock.WaitAsync(ct);
        try
        {
            var result = IngestLocked(batch, origin);
            if (origin == "bridge")
            {
                LastBridgeBatchMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                BridgeBatches++;
            }

            return result;
        }
        finally
        {
            db.WriteLock.Release();
        }
    }

    private IngestResult IngestLocked(DecodedBatch batch, string origin)
    {
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var key = origin == "demo" ? "demo:" + batch.Key : batch.Key;
        var source = origin == "demo" ? "demo" : batch.Source;
        var hourUtc = batch.WindowStart - (batch.WindowStart % 3600);

        using var c = db.Open();
        using var tx = c.BeginTransaction();

        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO batches(batch_key, source, origin, sid, ws, wl, part, place_id, place_version, job_id, sdk, sample, dropped, event_count, first_seen_ms, last_seen_ms, lim_ping_ms, lim_distance_studs)
                VALUES($key, $source, $origin, $sid, $ws, $wl, $part, $pid, $pv, $job, $sdk, $sample, $dropped, $count, $now, $now, $limPing, $limDist)
                ON CONFLICT(batch_key) DO UPDATE SET
                    last_seen_ms = excluded.last_seen_ms,
                    event_count = max(event_count, excluded.event_count),
                    dropped = max(dropped, excluded.dropped),
                    sample = excluded.sample,
                    lim_ping_ms = COALESCE(excluded.lim_ping_ms, lim_ping_ms),
                    lim_distance_studs = COALESCE(excluded.lim_distance_studs, lim_distance_studs)
                """;
            cmd.Parameters.AddWithValue("$limPing", (object?)batch.ReportedLimits?.PingMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$limDist", (object?)batch.ReportedLimits?.DistanceStuds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$origin", origin);
            cmd.Parameters.AddWithValue("$sid", batch.Sid);
            cmd.Parameters.AddWithValue("$ws", batch.WindowStart);
            cmd.Parameters.AddWithValue("$wl", batch.WindowLength);
            cmd.Parameters.AddWithValue("$part", batch.Part);
            cmd.Parameters.AddWithValue("$pid", batch.PlaceId);
            cmd.Parameters.AddWithValue("$pv", batch.PlaceVersion);
            cmd.Parameters.AddWithValue("$job", batch.JobId);
            cmd.Parameters.AddWithValue("$sdk", batch.Sdk);
            cmd.Parameters.AddWithValue("$sample", batch.Sample);
            cmd.Parameters.AddWithValue("$dropped", batch.Dropped);
            cmd.Parameters.AddWithValue("$count", batch.Events.Count);
            cmd.Parameters.AddWithValue("$now", nowMs);
            cmd.ExecuteNonQuery();
        }

        var inserted = 0;
        if (batch.Events.Count > 0)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO events(batch_key, idx, time_ms, source, match_id, event_type, weapon, damage, attacker_ping, defender_ping, distance, attacker_idx, defender_idx, metadata, anomalous, reject_reason, parry_offset_ms)
                VALUES($key, $idx, $time, $source, $match, $type, $weapon, $damage, $aping, $dping, $dist, $a, $d, $meta, $anom, $reason, $parryOffset)
                """;
            var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
            var pIdx = cmd.Parameters.Add("$idx", SqliteType.Integer);
            var pTime = cmd.Parameters.Add("$time", SqliteType.Integer);
            var pSource = cmd.Parameters.Add("$source", SqliteType.Text);
            var pMatch = cmd.Parameters.Add("$match", SqliteType.Text);
            var pType = cmd.Parameters.Add("$type", SqliteType.Integer);
            var pWeapon = cmd.Parameters.Add("$weapon", SqliteType.Text);
            var pDamage = cmd.Parameters.Add("$damage", SqliteType.Real);
            var pAping = cmd.Parameters.Add("$aping", SqliteType.Integer);
            var pDping = cmd.Parameters.Add("$dping", SqliteType.Integer);
            var pDist = cmd.Parameters.Add("$dist", SqliteType.Real);
            var pA = cmd.Parameters.Add("$a", SqliteType.Integer);
            var pD = cmd.Parameters.Add("$d", SqliteType.Integer);
            var pMeta = cmd.Parameters.Add("$meta", SqliteType.Text);
            var pAnom = cmd.Parameters.Add("$anom", SqliteType.Integer);
            var pReason = cmd.Parameters.Add("$reason", SqliteType.Text);
            var pParryOffset = cmd.Parameters.Add("$parryOffset", SqliteType.Real);
            cmd.Prepare();

            foreach (var e in batch.Events)
            {
                pKey.Value = key;
                pIdx.Value = e.Index;
                pTime.Value = e.TimeMs;
                pSource.Value = source;
                pMatch.Value = e.MatchId;
                pType.Value = e.Type;
                pWeapon.Value = e.Weapon;
                pDamage.Value = e.Damage;
                pAping.Value = (object?)e.AttackerPing ?? DBNull.Value;
                pDping.Value = (object?)e.DefenderPing ?? DBNull.Value;
                pDist.Value = (object?)e.Distance ?? DBNull.Value;
                pA.Value = e.AttackerIdx;
                pD.Value = e.DefenderIdx;
                pMeta.Value = (object?)e.MetadataJson ?? DBNull.Value;
                pAnom.Value = batch.KeptAsAnomalous(e) ? 1 : 0;
                pReason.Value = (object?)e.RejectReason ?? DBNull.Value;
                pParryOffset.Value = (object?)e.ParryOffsetMs ?? DBNull.Value;
                inserted += cmd.ExecuteNonQuery();
            }
        }

        if (batch.Aggs.Count > 0)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO batch_agg(batch_key, weapon, source, hour_utc, swings, confirmed, rejected, parry_success, parry_fail, damage_sum, ping_sum, ping_count, dist_sum, dist_count, anomalies)
                VALUES($key, $weapon, $source, $hour, $swings, $confirmed, $rejected, $ps, $pf, $dmg, $ping, $pingN, $dist, $distN, $anom)
                ON CONFLICT(batch_key, weapon) DO UPDATE SET
                    swings = max(swings, excluded.swings),
                    confirmed = max(confirmed, excluded.confirmed),
                    rejected = max(rejected, excluded.rejected),
                    parry_success = max(parry_success, excluded.parry_success),
                    parry_fail = max(parry_fail, excluded.parry_fail),
                    damage_sum = max(damage_sum, excluded.damage_sum),
                    ping_sum = max(ping_sum, excluded.ping_sum),
                    ping_count = max(ping_count, excluded.ping_count),
                    dist_sum = max(dist_sum, excluded.dist_sum),
                    dist_count = max(dist_count, excluded.dist_count),
                    anomalies = max(anomalies, excluded.anomalies)
                """;
            var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
            var pWeapon = cmd.Parameters.Add("$weapon", SqliteType.Text);
            var pSource = cmd.Parameters.Add("$source", SqliteType.Text);
            var pHour = cmd.Parameters.Add("$hour", SqliteType.Integer);
            var pSwings = cmd.Parameters.Add("$swings", SqliteType.Integer);
            var pConfirmed = cmd.Parameters.Add("$confirmed", SqliteType.Integer);
            var pRejected = cmd.Parameters.Add("$rejected", SqliteType.Integer);
            var pPs = cmd.Parameters.Add("$ps", SqliteType.Integer);
            var pPf = cmd.Parameters.Add("$pf", SqliteType.Integer);
            var pDmg = cmd.Parameters.Add("$dmg", SqliteType.Real);
            var pPing = cmd.Parameters.Add("$ping", SqliteType.Real);
            var pPingN = cmd.Parameters.Add("$pingN", SqliteType.Integer);
            var pDist = cmd.Parameters.Add("$dist", SqliteType.Real);
            var pDistN = cmd.Parameters.Add("$distN", SqliteType.Integer);
            var pAnom = cmd.Parameters.Add("$anom", SqliteType.Integer);
            cmd.Prepare();

            // A weapon may appear twice if names collide after cleaning; merge first.
            foreach (var a in MergeAggs(batch.Aggs))
            {
                pKey.Value = key;
                pWeapon.Value = a.Weapon;
                pSource.Value = source;
                pHour.Value = hourUtc;
                pSwings.Value = a.Swings;
                pConfirmed.Value = a.Confirmed;
                pRejected.Value = a.Rejected;
                pPs.Value = a.ParrySuccess;
                pPf.Value = a.ParryFail;
                pDmg.Value = a.DamageSum;
                pPing.Value = a.PingSum;
                pPingN.Value = a.PingCount;
                pDist.Value = a.DistSum;
                pDistN.Value = a.DistCount;
                pAnom.Value = a.Anomalies;
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return new IngestResult(key, inserted);
    }

    private static IEnumerable<DecodedAgg> MergeAggs(IReadOnlyList<DecodedAgg> aggs) =>
        aggs.GroupBy(a => a.Weapon, StringComparer.Ordinal).Select(g => g.Count() == 1 ? g.First() : new DecodedAgg(
            g.Key,
            g.Sum(x => x.Swings),
            g.Sum(x => x.Confirmed),
            g.Sum(x => x.Rejected),
            g.Sum(x => x.ParrySuccess),
            g.Sum(x => x.ParryFail),
            g.Sum(x => x.DamageSum),
            g.Sum(x => x.PingSum),
            g.Sum(x => x.PingCount),
            g.Sum(x => x.DistSum),
            g.Sum(x => x.DistCount),
            g.Sum(x => x.Anomalies)));

    public async Task QuarantineAsync(string scope, string entryId, string reason, string raw, CancellationToken ct = default)
    {
        await db.WriteLock.WaitAsync(ct);
        try
        {
            using var c = db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO quarantine(scope, entry_id, reason, raw, created_ms) VALUES($s, $e, $r, $raw, $now)";
            cmd.Parameters.AddWithValue("$s", scope);
            cmd.Parameters.AddWithValue("$e", entryId);
            cmd.Parameters.AddWithValue("$r", reason);
            cmd.Parameters.AddWithValue("$raw", raw.Length > 1_000_000 ? raw[..1_000_000] : raw);
            cmd.Parameters.AddWithValue("$now", time.GetUtcNow().ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
        finally
        {
            db.WriteLock.Release();
        }
    }

    public async Task DeleteDemoAsync(CancellationToken ct = default)
    {
        await DeleteSourceAsync("demo", ct);
    }

    public async Task DeleteStudioAsync(CancellationToken ct = default)
    {
        await DeleteSourceAsync("studio", ct);
    }

    private async Task DeleteSourceAsync(string source, CancellationToken ct)
    {
        await db.WriteLock.WaitAsync(ct);
        try
        {
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            foreach (var table in new[] { "events", "batch_agg", "batches" })
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE source = $source";
                cmd.Parameters.AddWithValue("$source", source);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
        finally
        {
            db.WriteLock.Release();
        }
    }
}
