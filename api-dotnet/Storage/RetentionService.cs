using System.Globalization;

namespace CombatTelemetry.Storage;

/// <summary>Hourly cleanup: raw events beyond the retention window, old batch rows and quarantine entries.</summary>
public sealed class RetentionService(Database db, SettingsStore settings, TimeProvider time, ILogger<RetentionService> log) : BackgroundService
{
    /// <summary>Counters are tiny; keep them much longer so balance trends survive raw-event retention.</summary>
    public const int AggregateRetentionDays = 400;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), time, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Retention cleanup failed.");
            }

            await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken);
        }
    }

    public async Task<long> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var rawCutoffMs = now.AddDays(-settings.RetentionDays).ToUnixTimeMilliseconds();
        var aggCutoffS = now.AddDays(-AggregateRetentionDays).ToUnixTimeSeconds();
        var quarantineCutoffMs = now.AddDays(-30).ToUnixTimeMilliseconds();
        long deleted = 0;

        while (!ct.IsCancellationRequested)
        {
            var n = await WriteAsync(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DELETE FROM events WHERE id IN (SELECT id FROM events WHERE time_ms < $cutoff LIMIT 20000)";
                cmd.Parameters.AddWithValue("$cutoff", rawCutoffMs);
                return cmd.ExecuteNonQuery();
            }, ct);
            deleted += n;
            if (n < 20000)
            {
                break;
            }
        }

        await WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            // Keep batches rows aligned with batch_agg retention so place_version / server joins keep working.
            cmd.CommandText = """
                DELETE FROM batches WHERE ws < $agg;
                DELETE FROM batch_agg WHERE hour_utc < $agg;
                DELETE FROM quarantine WHERE created_ms < $q;
                PRAGMA incremental_vacuum(4000);
                """;
            cmd.Parameters.AddWithValue("$agg", aggCutoffS);
            cmd.Parameters.AddWithValue("$q", quarantineCutoffMs);
            return cmd.ExecuteNonQuery();
        }, ct);

        if (deleted > 0)
        {
            log.LogInformation("Retention removed {Count} raw events older than {Days} days.", deleted.ToString(CultureInfo.InvariantCulture), settings.RetentionDays);
        }

        return deleted;
    }

    private async Task<int> WriteAsync(Func<Microsoft.Data.Sqlite.SqliteConnection, int> action, CancellationToken ct)
    {
        await db.WriteLock.WaitAsync(ct);
        try
        {
            using var c = db.Open();
            return action(c);
        }
        finally
        {
            db.WriteLock.Release();
        }
    }
}
