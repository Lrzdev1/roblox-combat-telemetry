using System.Globalization;
using CombatTelemetry.Ingestion;

namespace CombatTelemetry.Storage;

/// <summary>Display limits and where they come from: "manual", "live", "studio" (reported by the SDK) or "default".</summary>
public sealed record EffectiveAnomalyLimits(AnomalyLimits Limits, string Origin);

/// <summary>Key/value settings persisted in SQLite.</summary>
public sealed class SettingsStore(Database db)
{
    public const string DefaultDataStoreName = "CombatTelemetry_v1";

    public string? Get(string key)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string? value)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        if (value is null)
        {
            cmd.CommandText = "DELETE FROM settings WHERE key = $k";
        }
        else
        {
            cmd.CommandText = "INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            cmd.Parameters.AddWithValue("$v", value);
        }

        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    public long? GetLong(string key) =>
        long.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    public void SetLong(string key, long? value) =>
        Set(key, value?.ToString(CultureInfo.InvariantCulture));

    public double? GetDouble(string key) =>
        double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    public void SetDouble(string key, double? value) =>
        Set(key, value?.ToString(CultureInfo.InvariantCulture));

    public long? UniverseId
    {
        get => GetLong("universe_id");
        set => SetLong("universe_id", value);
    }

    public string DataStoreName
    {
        get => Get("datastore_name") ?? DefaultDataStoreName;
        set => Set("datastore_name", string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    public int RetentionDays
    {
        get => (int)Math.Clamp(GetLong("retention_days") ?? 14, 1, 365);
        set => SetLong("retention_days", Math.Clamp(value, 1, 365));
    }

    public bool LiveTail
    {
        get => Get("live_tail") == "1";
        set => Set("live_tail", value ? "1" : "0");
    }

    /// <summary>Display limits pinned by hand in Setup; null follows what the game's SDK reports.</summary>
    public AnomalyLimits? AnomalyOverride
    {
        get
        {
            var ping = GetLong("anomaly_override_ping_ms");
            var distance = GetDouble("anomaly_override_distance_studs");
            return ping is null || distance is null ? null : AnomalyLimits.TryCreate(ping.Value, distance.Value);
        }
        set
        {
            SetLong("anomaly_override_ping_ms", value?.PingMs);
            SetDouble("anomaly_override_distance_studs", value?.DistanceStuds);
        }
    }

    /// <summary>Limits in the most recent batch of a source that reports them (null: none yet).</summary>
    public AnomalyLimits? ReportedAnomalyLimits(string source)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT lim_ping_ms, lim_distance_studs FROM batches
            WHERE source = $source AND lim_ping_ms IS NOT NULL
            ORDER BY ws DESC, last_seen_ms DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$source", source);
        using var r = cmd.ExecuteReader();
        return r.Read() && !r.IsDBNull(1) ? AnomalyLimits.TryCreate(r.GetInt64(0), r.GetDouble(1)) : null;
    }

    /// <summary>
    /// Limits the dashboard draws and filters with (chart lines, ping bands, quadrants, "anomalies only"): the manual
    /// override, else what the game's SDK reports (the viewed source first, the published game before Studio), else the
    /// defaults. Sampling never depends on these: each batch is classified with its own reported limits at ingest.
    /// </summary>
    public EffectiveAnomalyLimits EffectiveAnomalyLimits(string viewSource = "all")
    {
        if (AnomalyOverride is { } manual)
        {
            return new EffectiveAnomalyLimits(manual, "manual");
        }

        string[] order = viewSource switch
        {
            "studio" => ["studio", "live"],
            "demo" => [],
            _ => ["live", "studio"],
        };
        foreach (var source in order)
        {
            if (ReportedAnomalyLimits(source) is { } reported)
            {
                return new EffectiveAnomalyLimits(reported, source);
            }
        }

        return new EffectiveAnomalyLimits(AnomalyLimits.Default, "default");
    }

    /// <summary>Stable random id of this PC, used for the drain lease in _meta.</summary>
    public string MachineId
    {
        get
        {
            var id = Get("machine_id");
            if (id is null)
            {
                id = Guid.NewGuid().ToString("N")[..16];
                Set("machine_id", id);
            }

            return id;
        }
    }

    /// <summary>Last fully drained UTC hour (unix seconds) for a scope prefix ("l-" or "s-").</summary>
    public long? GetCursor(string prefix) => GetLong("cursor_" + prefix);

    public void SetCursor(string prefix, long? hourUtc) => SetLong("cursor_" + prefix, hourUtc);
}
