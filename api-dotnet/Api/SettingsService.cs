using CombatTelemetry.Draining;
using CombatTelemetry.Ingestion;
using CombatTelemetry.OpenCloud;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Api;

public sealed record ReportedLimitsDto(int PingMs, double DistanceStuds, string Source);

public sealed record SettingsDto(
    long? UniverseId,
    string DataStoreName,
    bool HasApiKey,
    int RetentionDays,
    bool LiveTail,
    int Port,
    int AnomalyPingMs,
    double AnomalyDistanceStuds,
    string AnomalyLimitsOrigin,
    ReportedLimitsDto? ReportedLimits);

public sealed record SettingsUpdate(
    long? UniverseId,
    string? ApiKey,
    string? DataStoreName,
    int? RetentionDays,
    bool? LiveTail,
    int? AnomalyPingMs = null,
    double? AnomalyDistanceStuds = null,
    bool? AnomalyLimitsAuto = null);

public sealed record SettingsResult(bool Ok, string? Error);

/// <summary>Validates Open Cloud credentials before saving them and makes sure `_meta` exists so the SDK activates.</summary>
public sealed class SettingsService(SettingsStore settings, KeyVault vault, OpenCloudClient client, DrainerService drainer, Infrastructure.AppOptions options)
{
    public SettingsDto Get()
    {
        var effective = settings.EffectiveAnomalyLimits();
        ReportedLimitsDto? reported = null;
        if (settings.ReportedAnomalyLimits("live") is { } liveLim)
        {
            reported = new ReportedLimitsDto(liveLim.PingMs, liveLim.DistanceStuds, "live");
        }
        else if (settings.ReportedAnomalyLimits("studio") is { } studioLim)
        {
            reported = new ReportedLimitsDto(studioLim.PingMs, studioLim.DistanceStuds, "studio");
        }

        return new(
            settings.UniverseId,
            settings.DataStoreName,
            vault.HasKey,
            settings.RetentionDays,
            settings.LiveTail,
            options.Port,
            effective.Limits.PingMs,
            effective.Limits.DistanceStuds,
            effective.Origin,
            reported);
    }

    public async Task<SettingsResult> UpdateAsync(SettingsUpdate update, CancellationToken ct)
    {
        if (update.RetentionDays is { } days)
        {
            settings.RetentionDays = days;
        }

        if (update.LiveTail is { } tail)
        {
            settings.LiveTail = tail;
        }

        if (update.AnomalyLimitsAuto == true)
        {
            settings.AnomalyOverride = null;
        }
        else if (update.AnomalyLimitsAuto == false
            || update.AnomalyPingMs is not null
            || (update.AnomalyDistanceStuds is { } d && double.IsFinite(d)))
        {
            var current = settings.EffectiveAnomalyLimits().Limits;
            var ping = Math.Clamp(update.AnomalyPingMs ?? current.PingMs, AnomalyLimits.MinPingMs, AnomalyLimits.MaxPingMs);
            var rawDist = update.AnomalyDistanceStuds is { } dist && double.IsFinite(dist) ? dist : current.DistanceStuds;
            var distance = Math.Round(Math.Clamp(rawDist, AnomalyLimits.MinDistanceStuds, AnomalyLimits.MaxDistanceStuds), 1);
            settings.AnomalyOverride = new AnomalyLimits(ping, distance);
        }

        var newUniverse = update.UniverseId ?? settings.UniverseId;
        var newStore = string.IsNullOrWhiteSpace(update.DataStoreName) ? settings.DataStoreName : update.DataStoreName.Trim();
        var newKey = string.IsNullOrWhiteSpace(update.ApiKey) ? vault.Get() : update.ApiKey.Trim();
        var connectionChanged = update.UniverseId is not null || !string.IsNullOrWhiteSpace(update.ApiKey) || !string.IsNullOrWhiteSpace(update.DataStoreName);

        if (!connectionChanged)
        {
            return new SettingsResult(true, null);
        }

        if (newUniverse is null or <= 0)
        {
            return new SettingsResult(false, "Universe ID is required (Creator Hub → your experience → copy Universe ID).");
        }

        if (string.IsNullOrWhiteSpace(newKey))
        {
            return new SettingsResult(false, "API key is required.");
        }

        if (newStore.Length is 0 or > 50)
        {
            return new SettingsResult(false, "Data store name must have 1 to 50 characters.");
        }

        var target = new OpenCloudTarget(newUniverse.Value, newStore, newKey);
        try
        {
            // list → proves the key works for this experience/data store.
            var page = await client.ListEntriesAsync(target, MetaDocument.Scope, null, 1, ct);

            // read + create/update → proves the SDK will be able to see _meta.
            var existing = await client.GetEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, ct);
            var meta = existing is null ? null : MetaDocument.Parse(existing.Value);
            if (meta is null)
            {
                var nowS = (existing?.ServerTime ?? page.ServerTime).ToUnixTimeSeconds();
                await client.PutEntryAsync(target, MetaDocument.Scope, MetaDocument.Key, MetaDocument.CreateDefault(nowS).ToJsonNode(), ct);
            }
        }
        catch (OpenCloudException ex)
        {
            return new SettingsResult(false, ex.Message);
        }

        var universeChanged = settings.UniverseId != newUniverse || settings.DataStoreName != newStore;
        settings.UniverseId = newUniverse;
        settings.DataStoreName = newStore;
        vault.Set(newKey);
        if (universeChanged)
        {
            foreach (var prefix in ScopeNames.Prefixes)
            {
                settings.SetCursor(prefix, null);
            }
        }

        drainer.Trigger();
        return new SettingsResult(true, null);
    }
}
