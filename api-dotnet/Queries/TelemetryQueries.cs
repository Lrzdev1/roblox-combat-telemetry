using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Queries;

public sealed record SeriesPoint(string HourUtc, long Confirmed, long Rejected, long ParrySuccess, long ParryFail, long Anomalies, double? AvgPingMs);

public sealed record OverviewDto(
    long TotalHits,
    long Confirmed,
    long Rejected,
    double? RejectionRate,
    double? AvgPingMs,
    long ParrySuccess,
    long ParryFail,
    double? ParryRate,
    long Swings,
    long Anomalies,
    IReadOnlyList<SeriesPoint> Series,
    PeriodTotals? Previous);

/// <summary>The same totals for the window right before the selected one (null when it has no data).</summary>
public sealed record PeriodTotals(long TotalHits, double? RejectionRate, double? AvgPingMs, double? ParryRate, long Anomalies);

public sealed record ServerDto(
    string Sid,
    string Source,
    string JobId,
    long PlaceVersion,
    string? LastMatchId,
    long Hits,
    long Rejected,
    double? RejectionRate,
    double? AvgPingMs,
    long Anomalies,
    string LastSeen,
    IReadOnlyList<HourCell> Hourly);

/// <summary>Exact hits and rejections of one server in one UTC hour.</summary>
public sealed record HourCell(string HourUtc, long Hits, long Rejected);

public sealed record ServersDto(IReadOnlyList<ServerDto> Items, long Total, string SinceUtc);

/// <summary>Estimated hits and rejections in one slice. Raw confirmed hits are sampled, so each one counts 1/sample.</summary>
public sealed record SliceDto(string Key, int? MinMs, int? MaxMs, long Hits, long Rejected, double? RejectionRate);

/// <summary>
/// Estimated rejection rate in one ping step, with a 95% Wilson interval computed on the effective sample size
/// (Kish) of the weighted raw hits. Rate and interval are null when the step holds too few raw hits to say anything.
/// </summary>
public sealed record CurveBin(int FromMs, int? ToMs, long Hits, long Rejected, double? Rate, double? Low, double? High);

/// <summary>One ping × distance cell: estimated hits and rejection rate (null when too few raw hits).</summary>
public sealed record GridCell(int PingMs, double DistanceStuds, long Hits, long Rejected, double? Rate);

public sealed record RejectReasonDto(string Reason, long Count, double Share, bool IsOther = false);

public sealed record ParryTimingBinDto(int FromMs, int ToMs, long Success, long Fail);

public sealed record ParryTimingDto(
    long Total,
    long EarlyFail,
    long LateFail,
    double? MedianOffsetMs,
    double? MedianFailOffsetMs,
    int StepMs,
    IReadOnlyList<ParryTimingBinDto> Bins);

public sealed record DesyncProfileDto(
    IReadOnlyList<SliceDto> PingBands,
    IReadOnlyList<SliceDto> Quadrants,
    IReadOnlyList<double[]> Points,
    long PointsTotal,
    IReadOnlyList<CurveBin> Curve,
    IReadOnlyList<GridCell> Grid,
    int PingStepMs,
    double DistanceStepStuds,
    int MaxPingMs,
    double MaxDistanceStuds,
    IReadOnlyList<RejectReasonDto> RejectReasons,
    ParryTimingDto ParryTiming,
    string LimitsOrigin = "default");

public sealed record EventDto(
    long Id,
    string Time,
    string Source,
    string MatchId,
    string EventType,
    string WeaponName,
    double Damage,
    int? AttackerPingMs,
    int? DefenderPingMs,
    double? DistanceStuds,
    string Attacker,
    string Defender,
    JsonElement? Metadata,
    bool Anomalous,
    string? RejectReason = null,
    double? ParryOffsetMs = null);

public sealed record EventContextDto(
    long FocusEventId,
    string MatchId,
    string Attacker,
    string Defender,
    int WindowMs,
    IReadOnlyList<EventDto> Events);

public sealed record EventsDto(IReadOnlyList<EventDto> Items, long Total);

public sealed record WeaponDto(
    string WeaponName,
    long Attempts,
    long Swings,
    long Confirmed,
    long Rejected,
    long ParrySuccess,
    long ParryFail,
    double? HitRate,
    double? RejectionRate,
    double? ParrySufferedRate,
    double? AvgDamage,
    double? AvgPingMs,
    long Anomalies);

/// <summary>One published place version seen in the window: when it ran (game time) and how much it was played.</summary>
public sealed record VersionDto(long PlaceVersion, string From, string To, long Servers, long Attempts);

/// <summary>Exact per-weapon counters under one place version (same definitions as <see cref="WeaponDto"/>).</summary>
public sealed record VersionWeaponDto(
    long PlaceVersion,
    string WeaponName,
    long Attempts,
    long Confirmed,
    long Rejected,
    long ParrySuccess,
    double? HitRate,
    double? ParrySufferedRate,
    double? RejectionRate,
    double? AvgDamage);

public sealed record WeaponVersionsDto(IReadOnlyList<VersionDto> Versions, IReadOnlyList<VersionWeaponDto> Weapons);

public sealed record EventFilter(
    string Source,
    int Hours,
    int? Type,
    string? Weapon,
    int? MinPing,
    double? MinDistance,
    bool AnomaliesOnly,
    int Limit,
    string? RejectReason = null);

public sealed class TelemetryQueries(Database db, TimeProvider time, SettingsStore? settings = null)
{
    public const int MaxHours = 336;

    private EffectiveAnomalyLimits EffectiveLimits(string source) =>
        settings?.EffectiveAnomalyLimits(source) ?? new EffectiveAnomalyLimits(AnomalyLimits.Default, "default");

    public static string NormalizeSource(string? source) =>
        source is "live" or "studio" or "demo" ? source : "all";

    public static int NormalizeHours(int? hours) => Math.Clamp(hours ?? 24, 1, MaxHours);

    private long SinceHourUtc(int hours)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var since = now - (hours * 3600L);
        return since - (since % 3600);
    }

    private long SinceMs(int hours) => time.GetUtcNow().ToUnixTimeMilliseconds() - (hours * 3_600_000L);

    public OverviewDto Overview(string source, int hours)
    {
        using var c = db.Open();
        var since = SinceHourUtc(hours);
        var sourceClause = source == "all" ? string.Empty : " AND source = $source";

        long confirmed = 0, rejected = 0, ps = 0, pf = 0, swings = 0, anomalies = 0, pingCount = 0;
        double pingSum = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT COALESCE(SUM(confirmed),0), COALESCE(SUM(rejected),0), COALESCE(SUM(parry_success),0), COALESCE(SUM(parry_fail),0),
                       COALESCE(SUM(swings),0), COALESCE(SUM(anomalies),0), COALESCE(SUM(ping_sum),0), COALESCE(SUM(ping_count),0)
                FROM batch_agg WHERE hour_utc >= $since{sourceClause}
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                confirmed = r.GetInt64(0);
                rejected = r.GetInt64(1);
                ps = r.GetInt64(2);
                pf = r.GetInt64(3);
                swings = r.GetInt64(4);
                anomalies = r.GetInt64(5);
                pingSum = r.GetDouble(6);
                pingCount = r.GetInt64(7);
            }
        }

        var series = new List<SeriesPoint>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT hour_utc, SUM(confirmed), SUM(rejected), SUM(parry_success), SUM(parry_fail), SUM(anomalies),
                       SUM(ping_sum), SUM(ping_count)
                FROM batch_agg WHERE hour_utc >= $since{sourceClause}
                GROUP BY hour_utc ORDER BY hour_utc
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var hourPings = r.GetInt64(7);
                series.Add(new SeriesPoint(
                    IsoSeconds(r.GetInt64(0)), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                    hourPings > 0 ? Math.Round(r.GetDouble(6) / hourPings, 1) : null));
            }
        }

        var previous = PeriodTotalsBetween(c, since - (hours * 3600L), since, source);
        var hits = confirmed + rejected;
        return new OverviewDto(
            hits,
            confirmed,
            rejected,
            Ratio(rejected, hits),
            pingCount > 0 ? Math.Round(pingSum / pingCount, 1) : null,
            ps,
            pf,
            Ratio(ps, ps + pf),
            swings,
            anomalies,
            series,
            previous);
    }

    private static PeriodTotals? PeriodTotalsBetween(SqliteConnection c, long fromHour, long toHour, string source)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT COALESCE(SUM(confirmed),0), COALESCE(SUM(rejected),0), COALESCE(SUM(parry_success),0), COALESCE(SUM(parry_fail),0),
                   COALESCE(SUM(anomalies),0), COALESCE(SUM(ping_sum),0), COALESCE(SUM(ping_count),0)
            FROM batch_agg WHERE hour_utc >= $from AND hour_utc < $to{(source == "all" ? string.Empty : " AND source = $source")}
            """;
        cmd.Parameters.AddWithValue("$from", fromHour);
        cmd.Parameters.AddWithValue("$to", toHour);
        cmd.Parameters.AddWithValue("$source", source);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }

        long confirmed = r.GetInt64(0), rejected = r.GetInt64(1), ps = r.GetInt64(2), pf = r.GetInt64(3), pingCount = r.GetInt64(6);
        if (confirmed + rejected + ps + pf == 0)
        {
            return null;
        }

        return new PeriodTotals(
            confirmed + rejected,
            Ratio(rejected, confirmed + rejected),
            pingCount > 0 ? Math.Round(r.GetDouble(5) / pingCount, 1) : null,
            Ratio(ps, ps + pf),
            r.GetInt64(4));
    }

    /// <summary>Servers (SDK sessions) ranked by hits, from the exact counters.</summary>
    public ServersDto Servers(string source, int hours, int limit)
    {
        using var c = db.Open();
        var since = SinceHourUtc(hours);
        var sourceClause = source == "all" ? string.Empty : " AND a.source = $source";
        var items = new List<ServerDto>();
        long total;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(DISTINCT b.sid) FROM batch_agg a JOIN batches b ON b.batch_key = a.batch_key WHERE a.hour_utc >= $since{sourceClause}";
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            total = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT b.sid, MAX(b.source), MAX(b.job_id), MAX(b.place_version),
                       SUM(a.confirmed) + SUM(a.rejected) AS hits, SUM(a.rejected), SUM(a.ping_sum), SUM(a.ping_count), SUM(a.anomalies),
                       MAX(b.last_seen_ms)
                FROM batch_agg a JOIN batches b ON b.batch_key = a.batch_key
                WHERE a.hour_utc >= $since{sourceClause}
                GROUP BY b.sid ORDER BY hits DESC, b.sid LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var hits = r.GetInt64(4);
                var rejected = r.GetInt64(5);
                var pingCount = r.GetInt64(7);
                items.Add(new ServerDto(
                    r.GetString(0), r.GetString(1), r.IsDBNull(2) ? string.Empty : r.GetString(2), r.IsDBNull(3) ? 0 : r.GetInt64(3), null,
                    hits, rejected, Ratio(rejected, hits), pingCount > 0 ? Math.Round(r.GetDouble(6) / pingCount, 1) : null,
                    r.GetInt64(8), IsoMs(r.GetInt64(9)), []));
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT e.match_id FROM events e JOIN batches b ON b.batch_key = e.batch_key
                WHERE b.sid = $sid ORDER BY e.time_ms DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("$sid", items[i].Sid);
            items[i] = items[i] with { LastMatchId = cmd.ExecuteScalar() as string };
        }

        if (items.Count > 0)
        {
            using var cmd = c.CreateCommand();
            var names = items.Select((_, i) => $"$sid{i}").ToList();
            cmd.CommandText = $"""
                SELECT b.sid, a.hour_utc, SUM(a.confirmed) + SUM(a.rejected), SUM(a.rejected)
                FROM batch_agg a JOIN batches b ON b.batch_key = a.batch_key
                WHERE a.hour_utc >= $since AND b.sid IN ({string.Join(", ", names)}){sourceClause}
                GROUP BY b.sid, a.hour_utc ORDER BY a.hour_utc
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            for (var i = 0; i < items.Count; i++)
            {
                cmd.Parameters.AddWithValue(names[i], items[i].Sid);
            }

            var hourly = items.ToDictionary(item => item.Sid, _ => new List<HourCell>(), StringComparer.Ordinal);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                hourly[r.GetString(0)].Add(new HourCell(IsoSeconds(r.GetInt64(1)), r.GetInt64(2), r.GetInt64(3)));
            }

            for (var i = 0; i < items.Count; i++)
            {
                items[i] = items[i] with { Hourly = hourly[items[i].Sid] };
            }
        }

        return new ServersDto(items, total, IsoSeconds(since));
    }

    private static (string Key, int? Min, int? Max)[] BuildPingBands(int maxPing)
    {
        var b1 = Math.Max(10, (int)Math.Round(maxPing / 3.0));
        var b2 = Math.Max(b1 + 10, (int)Math.Round(maxPing * 2.0 / 3.0));
        var b3 = Math.Max(b2 + 10, maxPing);
        var b4 = b3 + Math.Max(20, b3 - b2);
        return
        [
            ($"0-{b1}", 0, b1),
            ($"{b1}-{b2}", b1, b2),
            ($"{b2}-{b3}", b2, b3),
            ($"{b3}-{b4}", b3, b4),
            ($"{b4}+", b4, null),
        ];
    }

    private const int CurveStepMs = 20;
    private const int CurveSteps = 25;          // 0..480 ms, then 480+
    private const int ParryTimingStepMs = 20;
    private const int ParryTimingMinMs = -200;
    private const int ParryTimingBins = 20;     // -200..+200 ms
    // 2.5 studs puts the 15-stud limit on a cell edge (as 20 ms does for 180 ms). The SQL literal is spelled out so
    // the query never depends on the current culture's decimal separator.
    private const double GridDistanceStep = 2.5;
    private const string GridDistanceStepSql = "2.5";
    private const int GridDistanceSteps = 12;   // 0..27.5, then 27.5+
    private const double MinCurveSample = 12;   // effective raw hits before a step gets a rate
    private const double MinCellSample = 6;

    /// <summary>
    /// Rate and 95% Wilson interval of weighted hits. The weights make the raw rows unequal, so the interval uses
    /// Kish's effective sample size (Σw)² / Σw² instead of the row count; below <paramref name="minSample"/> the
    /// step is too thin to report.
    /// </summary>
    public static (double? Rate, double? Low, double? High) WeightedRate(double hits, double rejected, double sumSquares, double minSample)
    {
        if (hits <= 0 || sumSquares <= 0)
        {
            return (null, null, null);
        }

        var n = hits * hits / sumSquares;
        if (n < minSample)
        {
            return (null, null, null);
        }

        var p = Math.Clamp(rejected / hits, 0, 1);
        const double z = 1.96;
        var z2 = z * z;
        var denominator = 1 + (z2 / n);
        var centre = (p + (z2 / (2 * n))) / denominator;
        var half = z * Math.Sqrt((p * (1 - p) / n) + (z2 / (4 * n * n))) / denominator;
        return (Math.Round(p, 4), Math.Round(Math.Max(0, centre - half), 4), Math.Round(Math.Min(1, centre + half), 4));
    }

    /// <summary>
    /// Raw hits in the window with the number of real hits each one stands for. The SDK keeps every anomalous event
    /// and a sample of normal ones, and may drop events when a part overflows. Instead of trusting 1/sample, the
    /// weights are calibrated per stratum (batches with the same sample rate) against the exact counters of the
    /// batches the window touches: normal confirmed raw hits share the confirmed hits not kept as anomalies, and
    /// rejected raw hits share the exact rejected count. Pooling per stratum (not per batch and weapon) matters:
    /// small cells often keep no normal hit at all, and their hits would vanish from the estimate.
    /// </summary>
    private static string WeightedHits(string sourceClause, string weaponClause)
    {
        var aggSource = sourceClause.Replace("e.source", "a.source", StringComparison.Ordinal);
        var aggWeapon = weaponClause.Replace("e.weapon", "a.weapon", StringComparison.Ordinal);
        return $"""
            WITH touched AS (SELECT DISTINCT batch_key FROM events e WHERE e.time_ms >= $since{sourceClause}{weaponClause}),
            raw AS (
                SELECT COALESCE(b.sample, 1.0) AS s,
                       SUM(CASE WHEN e.event_type = 1 AND e.anomalous = 0 THEN 1 ELSE 0 END) AS normal,
                       SUM(CASE WHEN e.event_type = 1 AND e.anomalous = 1 THEN 1 ELSE 0 END) AS anomalous,
                       SUM(CASE WHEN e.event_type = 2 THEN 1 ELSE 0 END) AS rejected
                FROM events e LEFT JOIN batches b ON b.batch_key = e.batch_key
                WHERE e.event_type IN (1, 2) AND e.batch_key IN touched{sourceClause}{weaponClause}
                GROUP BY s),
            exact AS (
                SELECT COALESCE(b.sample, 1.0) AS s, SUM(a.confirmed) AS confirmed, SUM(a.rejected) AS rejected
                FROM batch_agg a LEFT JOIN batches b ON b.batch_key = a.batch_key
                WHERE a.batch_key IN touched{aggSource}{aggWeapon}
                GROUP BY s),
            weights AS (
                SELECT raw.s,
                       CASE WHEN raw.normal > 0 AND x.confirmed - raw.anomalous >= raw.normal
                            THEN (x.confirmed - raw.anomalous) * 1.0 / raw.normal
                            ELSE 1.0 / MAX(raw.s, 0.01) END AS normal_w,
                       CASE WHEN raw.rejected > 0 AND x.rejected > raw.rejected
                            THEN x.rejected * 1.0 / raw.rejected ELSE 1.0 END AS rejected_w
                FROM raw LEFT JOIN exact x ON x.s = raw.s),
            hits AS (
                SELECT MAX(COALESCE(e.attacker_ping, -1), COALESCE(e.defender_ping, -1)) AS p,
                       e.distance AS d,
                       e.event_type AS t,
                       CASE WHEN e.event_type = 2 THEN w.rejected_w WHEN e.anomalous = 1 THEN 1.0 ELSE w.normal_w END AS w
                FROM events e
                LEFT JOIN batches b ON b.batch_key = e.batch_key
                JOIN weights w ON w.s = COALESCE(b.sample, 1.0)
                WHERE e.time_ms >= $since AND e.event_type IN (1, 2){sourceClause}{weaponClause})
            """;
    }

    /// <summary>
    /// Where hit validation breaks: estimated hits and rejection rate per ping band and per ping/distance quadrant,
    /// plus a sample of (ping, distance, rejected) points. See <see cref="WeightedHits"/> for the estimate.
    /// </summary>
    public DesyncProfileDto DesyncProfile(string source, int hours, int maxPoints, string? weapon = null)
    {
        using var c = db.Open();
        // Same window as the exact counters (whole UTC hours), so the bands add up to the overview totals.
        var sinceMs = SinceHourUtc(hours) * 1000L;
        var sourceClause = source == "all" ? string.Empty : " AND e.source = $source";
        var cleanWeapon = string.IsNullOrWhiteSpace(weapon) ? null : weapon.Trim();
        var weaponClause = cleanWeapon is null ? string.Empty : " AND e.weapon = $weapon";
        const string ping = "MAX(COALESCE(e.attacker_ping, -1), COALESCE(e.defender_ping, -1))";
        var weighted = WeightedHits(sourceClause, weaponClause);

        void BindCommon(SqliteCommand cmd)
        {
            cmd.Parameters.AddWithValue("$since", sinceMs);
            cmd.Parameters.AddWithValue("$source", source);
            if (cleanWeapon is not null)
            {
                cmd.Parameters.AddWithValue("$weapon", cleanWeapon);
            }
        }

        var effective = EffectiveLimits(source);
        var maxPing = effective.Limits.PingMs;
        var maxDist = effective.Limits.DistanceStuds;
        var bandDefs = BuildPingBands(maxPing);
        var b1 = bandDefs[0].Max!.Value;
        var b2 = bandDefs[1].Max!.Value;
        var b3 = bandDefs[2].Max!.Value;
        var b4 = bandDefs[3].Max!.Value;

        var bands = bandDefs.Select(band => new SliceDto(band.Key, band.Min, band.Max, 0, 0, null)).ToList();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                {weighted}
                SELECT CASE WHEN p <= $b1 THEN 0 WHEN p <= $b2 THEN 1 WHEN p <= $b3 THEN 2 WHEN p <= $b4 THEN 3 ELSE 4 END AS band,
                       SUM(w), SUM(CASE WHEN t = 2 THEN w ELSE 0.0 END)
                FROM hits WHERE p >= 0 GROUP BY band
                """;
            BindCommon(cmd);
            cmd.Parameters.AddWithValue("$b1", b1);
            cmd.Parameters.AddWithValue("$b2", b2);
            cmd.Parameters.AddWithValue("$b3", b3);
            cmd.Parameters.AddWithValue("$b4", b4);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var i = r.GetInt32(0);
                var hits = (long)Math.Round(r.GetDouble(1));
                var rejected = (long)Math.Round(r.GetDouble(2));
                bands[i] = bands[i] with { Hits = hits, Rejected = rejected, RejectionRate = Ratio(rejected, hits) };
            }
        }

        string[] quadrantKeys = ["within", "ping", "distance", "both"];
        var quadrants = quadrantKeys.Select(k => new SliceDto(k, null, null, 0, 0, null)).ToList();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                {weighted}
                SELECT (CASE WHEN p > $maxPing THEN 1 ELSE 0 END) + (CASE WHEN d > $maxDist THEN 2 ELSE 0 END) AS q,
                       SUM(w), SUM(CASE WHEN t = 2 THEN w ELSE 0.0 END)
                FROM hits WHERE p >= 0 AND d IS NOT NULL GROUP BY q
                """;
            BindCommon(cmd);
            cmd.Parameters.AddWithValue("$maxPing", maxPing);
            cmd.Parameters.AddWithValue("$maxDist", maxDist);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var i = r.GetInt32(0);
                var hits = (long)Math.Round(r.GetDouble(1));
                var rejected = (long)Math.Round(r.GetDouble(2));
                quadrants[i] = quadrants[i] with { Hits = hits, Rejected = rejected, RejectionRate = Ratio(rejected, hits) };
            }
        }

        // Up to maxPoints of each kind, every Nth row so the sample spans the whole window.
        var points = new List<double[]>();
        long pointsTotal = 0;
        foreach (var type in new[] { 1, 2 })
        {
            using var cmd = c.CreateCommand();
            var filter = $"e.time_ms >= $since AND e.event_type = {type} AND e.distance IS NOT NULL AND {ping} >= 0{sourceClause}{weaponClause}";
            cmd.CommandText = $"SELECT COUNT(*) FROM events e WHERE {filter}";
            BindCommon(cmd);
            var count = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            pointsTotal += count;

            cmd.CommandText = $"""
                SELECT p, d FROM (
                    SELECT {ping} AS p, e.distance AS d, ROW_NUMBER() OVER (ORDER BY e.time_ms) AS rn
                    FROM events e WHERE {filter})
                WHERE rn % $step = 0 LIMIT $max
                """;
            cmd.Parameters.AddWithValue("$step", Math.Max(1, (count + maxPoints - 1) / Math.Max(1, maxPoints)));
            cmd.Parameters.AddWithValue("$max", Math.Clamp(maxPoints, 1, 5000));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                points.Add([r.GetInt32(0), Math.Round(r.GetDouble(1), 1), type == 2 ? 1 : 0]);
            }
        }

        // Rejection rate along ping, in fixed steps; the last step is open-ended.
        var curve = new List<CurveBin>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                {weighted}
                SELECT MIN(p / {CurveStepMs}, {CurveSteps - 1}) AS bin, SUM(w), SUM(CASE WHEN t = 2 THEN w ELSE 0.0 END), SUM(w * w)
                FROM hits WHERE p >= 0 GROUP BY bin ORDER BY bin
                """;
            BindCommon(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var bin = r.GetInt32(0);
                var (rate, low, high) = WeightedRate(r.GetDouble(1), r.GetDouble(2), r.GetDouble(3), MinCurveSample);
                curve.Add(new CurveBin(
                    bin * CurveStepMs,
                    bin == CurveSteps - 1 ? null : (bin + 1) * CurveStepMs,
                    (long)Math.Round(r.GetDouble(1)),
                    (long)Math.Round(r.GetDouble(2)),
                    rate,
                    low,
                    high));
            }
        }

        // Rejection rate over ping × distance; the last row and column are open-ended.
        var grid = new List<GridCell>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                {weighted}
                SELECT MIN(p / {CurveStepMs}, {CurveSteps - 1}) AS pi, MIN(CAST(d / {GridDistanceStepSql} AS INTEGER), {GridDistanceSteps - 1}) AS di,
                       SUM(w), SUM(CASE WHEN t = 2 THEN w ELSE 0.0 END), SUM(w * w)
                FROM hits WHERE p >= 0 AND d IS NOT NULL AND d >= 0 GROUP BY pi, di
                """;
            BindCommon(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var (rate, _, _) = WeightedRate(r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), MinCellSample);
                grid.Add(new GridCell(
                    r.GetInt32(0) * CurveStepMs,
                    r.GetInt32(1) * GridDistanceStep,
                    (long)Math.Round(r.GetDouble(2)),
                    (long)Math.Round(r.GetDouble(3)),
                    rate));
            }
        }

        var reasonRows = new List<(string Reason, long Count)>();
        long reasonTotal = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT r, n, SUM(n) OVER () AS total
                FROM (
                    SELECT COALESCE(e.reject_reason, 'unspecified') AS r, COUNT(*) AS n
                    FROM events e
                    WHERE e.time_ms >= $since AND e.event_type = 2{sourceClause}{weaponClause}
                    GROUP BY r
                )
                ORDER BY n DESC, r ASC LIMIT 12
                """;
            BindCommon(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                reasonRows.Add((r.GetString(0), r.GetInt64(1)));
                reasonTotal = r.GetInt64(2);
            }
        }

        var rejectReasons = reasonRows
            .Select(x => new RejectReasonDto(x.Reason, x.Count, Ratio(x.Count, reasonTotal) ?? 0))
            .ToList();
        var shownReasons = reasonRows.Sum(x => x.Count);
        if (reasonTotal > shownReasons)
        {
            var otherCount = reasonTotal - shownReasons;
            rejectReasons.Add(new RejectReasonDto("other", otherCount, Ratio(otherCount, reasonTotal) ?? 0, IsOther: true));
        }

        var parrySuccessBins = new long[ParryTimingBins];
        var parryFailBins = new long[ParryTimingBins];
        var allOffsets = new List<double>();
        var failOffsets = new List<double>();
        long earlyFail = 0, lateFail = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT e.event_type, e.parry_offset_ms
                FROM events e
                WHERE e.time_ms >= $since AND e.event_type IN (3, 4) AND e.parry_offset_ms IS NOT NULL{sourceClause}{weaponClause}
                """;
            BindCommon(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var type = r.GetInt32(0);
                var offset = r.GetDouble(1);
                allOffsets.Add(offset);
                var idx = Math.Clamp((int)Math.Floor((offset - ParryTimingMinMs) / ParryTimingStepMs), 0, ParryTimingBins - 1);
                if (type == EventTypes.ParrySuccess)
                {
                    parrySuccessBins[idx]++;
                }
                else
                {
                    parryFailBins[idx]++;
                    failOffsets.Add(offset);
                    if (offset < 0)
                    {
                        earlyFail++;
                    }
                    else
                    {
                        lateFail++;
                    }
                }
            }
        }

        var parryBins = Enumerable.Range(0, ParryTimingBins)
            .Select(i => new ParryTimingBinDto(
                ParryTimingMinMs + (i * ParryTimingStepMs),
                ParryTimingMinMs + ((i + 1) * ParryTimingStepMs),
                parrySuccessBins[i],
                parryFailBins[i]))
            .ToList();
        var parryTiming = new ParryTimingDto(
            allOffsets.Count,
            earlyFail,
            lateFail,
            Median(allOffsets),
            Median(failOffsets),
            ParryTimingStepMs,
            parryBins);

        return new DesyncProfileDto(
            bands,
            quadrants,
            points,
            pointsTotal,
            curve,
            grid,
            CurveStepMs,
            GridDistanceStep,
            maxPing,
            maxDist,
            rejectReasons,
            parryTiming,
            effective.Origin);
    }

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        values.Sort();
        var mid = values.Count / 2;
        var result = values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
        return Math.Round(result, 1);
    }

    public EventsDto Events(EventFilter f, int maxLimit = 500)
    {
        using var c = db.Open();
        var limits = EffectiveLimits(f.Source).Limits;
        var maxPing = limits.PingMs;
        var maxDist = limits.DistanceStuds;
        var sinceMs = SinceMs(f.Hours);

        var where = new List<string> { "time_ms >= $since" };
        if (f.Source != "all")
        {
            where.Add("source = $source");
        }

        if (f.Type is not null)
        {
            where.Add("event_type = $type");
        }

        if (!string.IsNullOrWhiteSpace(f.Weapon))
        {
            where.Add("weapon = $weapon");
        }

        if (f.MinPing is not null)
        {
            where.Add("(COALESCE(attacker_ping,-1) >= $minPing OR COALESCE(defender_ping,-1) >= $minPing)");
        }

        if (f.MinDistance is not null)
        {
            where.Add("COALESCE(distance,-1) >= $minDist");
        }

        if (f.AnomaliesOnly)
        {
            const string displayCondition = "(event_type = 2 OR COALESCE(distance,-1) > $maxDist OR COALESCE(attacker_ping,-1) > $maxPing OR COALESCE(defender_ping,-1) > $maxPing)";
            where.Add(CanUseAnomalousIndex(c, f.Source, sinceMs / 1000L, maxPing, maxDist)
                ? $"anomalous = 1 AND {displayCondition}"
                : displayCondition);
        }

        if (!string.IsNullOrWhiteSpace(f.RejectReason))
        {
            if (string.Equals(f.RejectReason.Trim(), "unspecified", StringComparison.OrdinalIgnoreCase))
            {
                where.Add("event_type = 2 AND reject_reason IS NULL");
            }
            else
            {
                where.Add("reject_reason = $reason");
            }
        }

        var whereSql = string.Join(" AND ", where);

        void Bind(SqliteCommand cmd)
        {
            cmd.Parameters.AddWithValue("$since", sinceMs);
            cmd.Parameters.AddWithValue("$source", f.Source);
            cmd.Parameters.AddWithValue("$type", (object?)f.Type ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$weapon", (object?)f.Weapon?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$minPing", (object?)f.MinPing ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$minDist", (object?)f.MinDistance ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$maxPing", maxPing);
            cmd.Parameters.AddWithValue("$maxDist", maxDist);
            cmd.Parameters.AddWithValue("$reason", (object?)f.RejectReason?.Trim().ToLowerInvariant() ?? DBNull.Value);
        }

        long total;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM events WHERE {whereSql}";
            Bind(cmd);
            total = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var items = new List<EventDto>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT id, time_ms, source, match_id, event_type, weapon, damage, attacker_ping, defender_ping, distance, attacker_idx, defender_idx, metadata, anomalous, reject_reason, parry_offset_ms
                FROM events WHERE {whereSql}
                ORDER BY time_ms DESC, id DESC LIMIT $limit
                """;
            Bind(cmd);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(f.Limit, 1, Math.Max(1, maxLimit)));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(ReadEventDto(r, maxPing, maxDist));
            }
        }

        return new EventsDto(items, total);
    }

    /// <summary>
    /// Every batch stores events.anomalous under its own limits ("lim"). When the display limits are at least as high
    /// as every batch's limits in the window, any event anomalous under the display limits is guaranteed to have
    /// anomalous = 1, so SQLite can use the partial index ix_events_anomalous_time.
    /// </summary>
    private static bool CanUseAnomalousIndex(SqliteConnection c, string source, long sinceS, int displayPing, double displayDist)
    {
        using var cmd = c.CreateCommand();
        var sourceClause = source == "all" ? string.Empty : " AND source = $source";
        cmd.CommandText = $"""
            SELECT MAX(COALESCE(lim_ping_ms, {AnomalyLimits.DefaultPingMs})),
                   MAX(COALESCE(lim_distance_studs, {AnomalyLimits.DefaultDistanceStuds.ToString(CultureInfo.InvariantCulture)}))
            FROM batches
            WHERE ws >= $since{sourceClause}
            """;
        cmd.Parameters.AddWithValue("$since", sinceS - 86_400);
        cmd.Parameters.AddWithValue("$source", source);
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.IsDBNull(0) || r.IsDBNull(1))
        {
            return false;
        }

        return displayPing >= r.GetInt64(0) && displayDist >= r.GetDouble(1);
    }

    public EventContextDto? EventContext(long eventId, int windowMs = 5000)
    {
        windowMs = Math.Clamp(windowMs, 1000, 30_000);
        using var c = db.Open();
        long focusTimeMs;
        string source;
        string matchId;
        int attackerIdx;
        int defenderIdx;
        string? sid;

        // P1..Pn are per-server indices and games may reuse match ids across servers (CT.SetMatchId("round-3")),
        // so the fight is the focus event's server + match, never the match id alone.
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT e.time_ms, e.source, e.match_id, e.attacker_idx, e.defender_idx, b.sid
                FROM events e LEFT JOIN batches b ON b.batch_key = e.batch_key
                WHERE e.id = $id
                """;
            cmd.Parameters.AddWithValue("$id", eventId);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
            {
                return null;
            }

            focusTimeMs = r.GetInt64(0);
            source = r.GetString(1);
            matchId = r.GetString(2);
            attackerIdx = r.GetInt32(3);
            defenderIdx = r.GetInt32(4);
            sid = r.IsDBNull(5) ? null : r.GetString(5);
        }

        var actors = new HashSet<int>();
        if (attackerIdx > 0)
        {
            actors.Add(attackerIdx);
        }

        if (defenderIdx > 0)
        {
            actors.Add(defenderIdx);
        }

        var actorFilter = string.Empty;
        if (actors.Count > 0)
        {
            var list = string.Join(", ", actors);
            actorFilter = $" AND (e.attacker_idx IN ({list}) OR e.defender_idx IN ({list}))";
        }

        var serverFilter = sid is null ? string.Empty : " AND b.sid = $sid";

        var effective = EffectiveLimits(source);
        var maxPing = effective.Limits.PingMs;
        var maxDist = effective.Limits.DistanceStuds;
        var events = new List<EventDto>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT e.id, e.time_ms, e.source, e.match_id, e.event_type, e.weapon, e.damage, e.attacker_ping, e.defender_ping, e.distance,
                       e.attacker_idx, e.defender_idx, e.metadata, e.anomalous, e.reject_reason, e.parry_offset_ms
                FROM events e LEFT JOIN batches b ON b.batch_key = e.batch_key
                WHERE e.source = $source AND e.match_id = $match AND e.time_ms BETWEEN $from AND $to{actorFilter}{serverFilter}
                ORDER BY e.time_ms ASC, e.id ASC LIMIT 60
                """;
            cmd.Parameters.AddWithValue("$sid", (object?)sid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$match", matchId);
            cmd.Parameters.AddWithValue("$from", focusTimeMs - windowMs);
            cmd.Parameters.AddWithValue("$to", focusTimeMs + windowMs);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                events.Add(ReadEventDto(r, maxPing, maxDist));
            }
        }

        return new EventContextDto(eventId, matchId, Actor(attackerIdx), Actor(defenderIdx), windowMs, events);
    }

    private static EventDto ReadEventDto(SqliteDataReader r, int maxPing, double maxDist)
    {
        var type = r.GetInt32(4);
        var aPing = r.IsDBNull(7) ? (int?)null : r.GetInt32(7);
        var dPing = r.IsDBNull(8) ? (int?)null : r.GetInt32(8);
        var dist = r.IsDBNull(9) ? (double?)null : r.GetDouble(9);
        var anomalous = EventTypes.IsAnomalous(type, dist, aPing, dPing, maxPing, maxDist);
        return new EventDto(
            r.GetInt64(0),
            IsoMs(r.GetInt64(1)),
            r.GetString(2),
            r.GetString(3),
            EventTypes.Name(type),
            r.GetString(5),
            r.GetDouble(6),
            aPing,
            dPing,
            dist,
            Actor(r.GetInt32(10)),
            Actor(r.GetInt32(11)),
            r.IsDBNull(12) ? null : ParseMetadata(r.GetString(12)),
            anomalous,
            r.IsDBNull(14) ? null : r.GetString(14),
            r.IsDBNull(15) ? null : r.GetDouble(15));
    }

    public IReadOnlyList<WeaponDto> Weapons(string source, int hours)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        var sourceClause = source == "all" ? string.Empty : " AND source = $source";
        cmd.CommandText = $"""
            SELECT weapon, SUM(swings), SUM(confirmed), SUM(rejected), SUM(parry_success), SUM(parry_fail),
                   SUM(damage_sum), SUM(ping_sum), SUM(ping_count), SUM(anomalies)
            FROM batch_agg WHERE hour_utc >= $since{sourceClause}
            GROUP BY weapon
            """;
        cmd.Parameters.AddWithValue("$since", SinceHourUtc(hours));
        cmd.Parameters.AddWithValue("$source", source);
        using var r = cmd.ExecuteReader();
        var list = new List<WeaponDto>();
        while (r.Read())
        {
            var swings = r.GetInt64(1);
            var confirmed = r.GetInt64(2);
            var rejected = r.GetInt64(3);
            var ps = r.GetInt64(4);
            var pf = r.GetInt64(5);
            var damageSum = r.GetDouble(6);
            var pingSum = r.GetDouble(7);
            var pingCount = r.GetInt64(8);
            var attempts = swings + confirmed + rejected;
            list.Add(new WeaponDto(
                r.GetString(0),
                attempts,
                swings,
                confirmed,
                rejected,
                ps,
                pf,
                Ratio(confirmed, attempts),
                Ratio(rejected, confirmed + rejected),
                Ratio(ps, attempts),
                confirmed > 0 ? Math.Round(damageSum / confirmed, 2) : null,
                pingCount > 0 ? Math.Round(pingSum / pingCount, 1) : null,
                r.GetInt64(9)));
        }

        return list.OrderByDescending(w => w.Attempts).ThenBy(w => w.WeaponName, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Weapon stats split by the place version the server was running, newest versions last. A Roblox server keeps
    /// the version it started with, so every batch belongs to exactly one version. Version 0 (Studio, or an SDK that
    /// could not read it) is left out: there is nothing to compare it with.
    /// </summary>
    public WeaponVersionsDto WeaponVersions(string source, int hours, int maxVersions = 8)
    {
        using var c = db.Open();
        var since = SinceHourUtc(hours);
        var sourceClause = source == "all" ? string.Empty : " AND a.source = $source";

        var versions = new List<VersionDto>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT b.place_version, MIN(b.ws), MAX(b.ws + b.wl), COUNT(DISTINCT b.sid),
                       SUM(a.swings) + SUM(a.confirmed) + SUM(a.rejected)
                FROM batch_agg a JOIN batches b ON b.batch_key = a.batch_key
                WHERE a.hour_utc >= $since AND b.place_version > 0{sourceClause}
                GROUP BY b.place_version ORDER BY b.place_version DESC LIMIT $max
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$max", Math.Clamp(maxVersions, 2, 50));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                versions.Add(new VersionDto(r.GetInt64(0), IsoSeconds(r.GetInt64(1)), IsoSeconds(r.GetInt64(2)), r.GetInt64(3), r.GetInt64(4)));
            }
        }

        versions.Reverse();
        var weapons = new List<VersionWeaponDto>();
        if (versions.Count == 0)
        {
            return new WeaponVersionsDto(versions, weapons);
        }

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT b.place_version, a.weapon, SUM(a.swings), SUM(a.confirmed), SUM(a.rejected), SUM(a.parry_success), SUM(a.damage_sum)
                FROM batch_agg a JOIN batches b ON b.batch_key = a.batch_key
                WHERE a.hour_utc >= $since AND b.place_version >= $oldest{sourceClause}
                GROUP BY b.place_version, a.weapon ORDER BY b.place_version, a.weapon
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$oldest", versions[0].PlaceVersion);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var confirmed = r.GetInt64(3);
                var rejected = r.GetInt64(4);
                var parried = r.GetInt64(5);
                var attempts = r.GetInt64(2) + confirmed + rejected;
                weapons.Add(new VersionWeaponDto(
                    r.GetInt64(0),
                    r.GetString(1),
                    attempts,
                    confirmed,
                    rejected,
                    parried,
                    Ratio(confirmed, attempts),
                    Ratio(parried, attempts),
                    Ratio(rejected, confirmed + rejected),
                    confirmed > 0 ? Math.Round(r.GetDouble(6) / confirmed, 2) : null));
            }
        }

        return new WeaponVersionsDto(versions, weapons);
    }

    public IReadOnlyList<string> WeaponNames()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT weapon FROM batch_agg UNION SELECT DISTINCT weapon FROM events ORDER BY 1";
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read())
        {
            names.Add(r.GetString(0));
        }

        return names;
    }

    public (long Events, long Batches, bool HasDemo, bool HasStudio) Totals()
    {
        using var c = db.Open();
        var events = Convert.ToInt64(Database.Scalar(c, "SELECT COUNT(*) FROM events"), CultureInfo.InvariantCulture);
        var batches = Convert.ToInt64(Database.Scalar(c, "SELECT COUNT(*) FROM batches"), CultureInfo.InvariantCulture);
        var hasDemo = Database.Scalar(c, "SELECT 1 FROM batches WHERE origin = 'demo' LIMIT 1") is not null;
        var hasStudio = Database.Scalar(c, "SELECT 1 FROM batches WHERE source = 'studio' LIMIT 1") is not null;
        return (events, batches, hasDemo, hasStudio);
    }

    private static double? Ratio(long numerator, long denominator) =>
        denominator > 0 ? Math.Round((double)numerator / denominator, 4) : null;

    private static string Actor(int idx) => idx > 0 ? "P" + idx.ToString(CultureInfo.InvariantCulture) : "NPC";

    public static string IsoMs(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string IsoSeconds(long s) => IsoMs(s * 1000);

    private static JsonElement? ParseMetadata(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
