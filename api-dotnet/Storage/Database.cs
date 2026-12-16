using Microsoft.Data.Sqlite;

namespace CombatTelemetry.Storage;

/// <summary>SQLite connection factory + schema migrations. One file per profile: telemetry.db (WAL).</summary>
public sealed class Database
{
    private sealed record Target(string FilePath, string ConnectionString);

    private volatile Target _target;

    /// <summary>Serialises writers inside this process so transactions never fight over the write lock.</summary>
    public SemaphoreSlim WriteLock { get; } = new(1, 1);

    public string FilePath => _target.FilePath;

    public Database(string filePath)
    {
        _target = CreateTarget(filePath);
    }

    /// <summary>Points every later <see cref="Open"/> at another database file (profile switch).</summary>
    public void SwitchTo(string filePath)
    {
        _target = CreateTarget(filePath);
        SqliteConnection.ClearAllPools();
    }

    private static Target CreateTarget(string filePath) => new(filePath, new SqliteConnectionStringBuilder
    {
        DataSource = filePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = true,
        DefaultTimeout = 30,
    }.ToString());

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_target.ConnectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    public void Migrate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        using var c = Open();
        var version = Convert.ToInt64(Scalar(c, "PRAGMA user_version;"));
        if (version < 1)
        {
            // auto_vacuum must be chosen before the first table exists.
            Exec(c, "PRAGMA auto_vacuum=INCREMENTAL;");
            Exec(c, "PRAGMA journal_mode=WAL;");
            using var tx = c.BeginTransaction();
            Exec(c, SchemaV1, tx);
            Exec(c, "PRAGMA user_version=1;", tx);
            tx.Commit();
            version = 1;
        }
        else
        {
            Exec(c, "PRAGMA journal_mode=WAL;");
        }

        if (version < 2)
        {
            using var tx = c.BeginTransaction();
            Exec(c, SchemaV2, tx);
            Exec(c, "PRAGMA user_version=2;", tx);
            tx.Commit();
        }

        if (version < 3)
        {
            using var tx = c.BeginTransaction();
            Exec(c, SchemaV3, tx);
            Exec(c, "PRAGMA user_version=3;", tx);
            tx.Commit();
        }

        if (version < 4)
        {
            using var tx = c.BeginTransaction();
            Exec(c, SchemaV4, tx);
            Exec(c, "PRAGMA user_version=4;", tx);
            tx.Commit();
        }
    }

    public static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private const string SchemaV1 = """
        CREATE TABLE settings (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        -- One row per batch key (<ws>_<sid>_<part>), whatever the transport.
        CREATE TABLE batches (
            batch_key      TEXT PRIMARY KEY,
            source         TEXT NOT NULL,
            origin         TEXT NOT NULL,          -- opencloud | bridge | demo
            sid            TEXT NOT NULL,
            ws             INTEGER NOT NULL,
            wl             INTEGER NOT NULL,
            part           INTEGER NOT NULL,
            place_id       INTEGER NOT NULL,
            place_version  INTEGER NOT NULL,
            job_id         TEXT NOT NULL,
            sdk            TEXT NOT NULL,
            sample         REAL NOT NULL,
            dropped        INTEGER NOT NULL,
            event_count    INTEGER NOT NULL,
            first_seen_ms  INTEGER NOT NULL,
            last_seen_ms   INTEGER NOT NULL
        );
        CREATE INDEX ix_batches_ws ON batches(ws);
        CREATE INDEX ix_batches_origin ON batches(origin, last_seen_ms);

        -- Raw (sampled) events. Unique per (batch_key, idx) so re-reading a batch never duplicates.
        CREATE TABLE events (
            id             INTEGER PRIMARY KEY,
            batch_key      TEXT NOT NULL,
            idx            INTEGER NOT NULL,
            time_ms        INTEGER NOT NULL,
            source         TEXT NOT NULL,
            match_id       TEXT NOT NULL,
            event_type     INTEGER NOT NULL,
            weapon         TEXT NOT NULL,
            damage         REAL NOT NULL,
            attacker_ping  INTEGER,
            defender_ping  INTEGER,
            distance       REAL,
            attacker_idx   INTEGER NOT NULL,
            defender_idx   INTEGER NOT NULL,
            metadata       TEXT,
            anomalous      INTEGER NOT NULL,
            UNIQUE (batch_key, idx)
        );
        CREATE INDEX ix_events_time ON events(time_ms DESC);
        CREATE INDEX ix_events_type_time ON events(event_type, time_ms DESC);
        CREATE INDEX ix_events_weapon_time ON events(weapon, time_ms DESC);
        CREATE INDEX ix_events_anomalous_time ON events(time_ms DESC) WHERE anomalous = 1;

        -- Exact counters per batch and weapon (never sampled). Upserted with MAX() per column.
        CREATE TABLE batch_agg (
            batch_key      TEXT NOT NULL,
            weapon         TEXT NOT NULL,
            source         TEXT NOT NULL,
            hour_utc       INTEGER NOT NULL,       -- unix seconds, start of the UTC hour of the window
            swings         INTEGER NOT NULL,
            confirmed      INTEGER NOT NULL,
            rejected       INTEGER NOT NULL,
            parry_success  INTEGER NOT NULL,
            parry_fail     INTEGER NOT NULL,
            damage_sum     REAL NOT NULL,
            ping_sum       REAL NOT NULL,
            ping_count     INTEGER NOT NULL,
            dist_sum       REAL NOT NULL,
            dist_count     INTEGER NOT NULL,
            anomalies      INTEGER NOT NULL,
            PRIMARY KEY (batch_key, weapon)
        );
        CREATE INDEX ix_agg_hour ON batch_agg(hour_utc, source);

        -- Payloads that could not be decoded, kept so a bad entry never wedges the drain.
        CREATE TABLE quarantine (
            id          INTEGER PRIMARY KEY,
            scope       TEXT NOT NULL,
            entry_id    TEXT NOT NULL,
            reason      TEXT NOT NULL,
            raw         TEXT NOT NULL,
            created_ms  INTEGER NOT NULL
        );
        """;

    private const string SchemaV2 = """
        ALTER TABLE events ADD COLUMN reject_reason TEXT;
        ALTER TABLE events ADD COLUMN parry_offset_ms REAL;
        CREATE INDEX IF NOT EXISTS ix_events_match_time ON events(match_id, time_ms);
        CREATE INDEX IF NOT EXISTS ix_events_reason ON events(reject_reason) WHERE reject_reason IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_events_parry_offset ON events(parry_offset_ms) WHERE parry_offset_ms IS NOT NULL;
        """;

    // Anomaly limits each batch was classified with ("lim"; NULL = older SDK, which used 180 ms / 15 studs).
    // The old manual threshold settings meant "type the CT.Init values here"; the app now reads them from the batches,
    // so they are dropped instead of becoming a sticky override.
    private const string SchemaV3 = """
        ALTER TABLE batches ADD COLUMN lim_ping_ms INTEGER;
        ALTER TABLE batches ADD COLUMN lim_distance_studs REAL;
        CREATE INDEX IF NOT EXISTS ix_batches_lim ON batches(source, ws) WHERE lim_ping_ms IS NOT NULL;
        DELETE FROM settings WHERE key IN ('anomaly_ping_ms', 'anomaly_distance_studs');
        """;

    private const string SchemaV4 = """
        CREATE TABLE IF NOT EXISTS snapshots (
            id          INTEGER PRIMARY KEY,
            name        TEXT NOT NULL,
            note        TEXT,
            source      TEXT NOT NULL,
            hours       INTEGER NOT NULL,
            created_ms  INTEGER NOT NULL,
            payload     TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_snapshots_created ON snapshots(created_ms DESC);
        """;
}
