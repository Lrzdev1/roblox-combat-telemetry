using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using CombatTelemetry.Demo;
using CombatTelemetry.Draining;
using CombatTelemetry.Infrastructure;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Queries;
using CombatTelemetry.Storage;
using CombatTelemetry.Studio;

namespace CombatTelemetry.Api;

public sealed record DemoRequest(int? Hours);
public sealed record ProfileRequest(string? Name);
public sealed record CreateSnapshotRequest(string? Name, string? Note, string? Source, int? Hours);

public static class Endpoints
{
    public const long MaxIngestBytes = 4_194_304; // same ceiling as one DataStore value

    public static string Version { get; } =
        typeof(Endpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", (AppOptions options, SettingsStore settings, KeyVault vault, DrainerStatus drainer, Ingestor ingestor, TelemetryQueries queries, ProfileService profiles) =>
        {
            var snapshot = drainer.Snapshot();
            var allProfiles = profiles.List();
            var active = profiles.Active;
            var totals = queries.Totals();
            var pluginPath = PluginInstaller.InstalledPath();
            var effective = settings.EffectiveAnomalyLimits();
            return Results.Ok(new
            {
                version = Version,
                dataDir = options.DataDir,
                profile = new { id = active.Id, name = active.Name, count = allProfiles.Count },
                profileIssues = allProfiles
                    .Where(p => !p.Active && p.ErrorKind == DrainerErrorKinds.Auth)
                    .Select(p => new { id = p.Id, name = p.Name, errorKind = p.ErrorKind, lastError = p.LastError }),
                configured = settings.UniverseId is not null && vault.HasKey,
                universeId = settings.UniverseId,
                dataStoreName = settings.DataStoreName,
                drainer = new
                {
                    state = snapshot.State,
                    lastRunUtc = snapshot.LastRunUtc?.UtcDateTime,
                    lastSuccessUtc = snapshot.LastSuccessUtc?.UtcDateTime,
                    lastError = snapshot.LastError,
                    errorKind = snapshot.ErrorKind,
                    pendingKeys = snapshot.PendingKeys,
                    drainedKeys = snapshot.DrainedKeys,
                },
                bridge = new
                {
                    lastBatchUtc = ingestor.LastBridgeBatchMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ingestor.LastBridgeBatchMs).UtcDateTime : (DateTime?)null,
                    batches = ingestor.BridgeBatches,
                    pluginInstalled = pluginPath is not null,
                    pluginPath,
                },
                totals = new { events = totals.Events, batches = totals.Batches },
                hasDemoData = totals.HasDemo,
                hasStudioData = totals.HasStudio,
                thresholds = new
                {
                    maxPingMs = effective.Limits.PingMs,
                    maxDistanceStuds = effective.Limits.DistanceStuds,
                    origin = effective.Origin,
                },
            });
        });

        api.MapGet("/overview", (TelemetryQueries q, string? source, int? hours) =>
            Results.Ok(q.Overview(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours))));

        api.MapGet("/events", (TelemetryQueries q, string? source, int? hours, string? type, string? weapon, int? minPing, double? minDistance, bool? anomaliesOnly, int? limit, string? reason) =>
        {
            var parsedType = EventTypes.Parse(type);
            if (!string.IsNullOrWhiteSpace(type) && parsedType is null)
            {
                return Results.BadRequest(new { error = $"Unknown event type '{type}'." });
            }

            var filter = new EventFilter(
                TelemetryQueries.NormalizeSource(source),
                TelemetryQueries.NormalizeHours(hours),
                parsedType,
                string.IsNullOrWhiteSpace(weapon) ? null : weapon,
                minPing,
                minDistance,
                anomaliesOnly ?? false,
                limit ?? 200,
                string.IsNullOrWhiteSpace(reason) ? null : reason);
            return Results.Ok(q.Events(filter));
        });

        api.MapGet("/events/{id:long}/context", (TelemetryQueries q, long id, int? windowMs) =>
        {
            var ctx = q.EventContext(id, windowMs ?? 5000);
            return ctx is null ? Results.NotFound(new { error = "Event not found." }) : Results.Ok(ctx);
        });

        api.MapGet("/events/export", (TelemetryQueries q, TimeProvider time, string? format, string? source, int? hours, string? type, string? weapon, int? minPing, double? minDistance, bool? anomaliesOnly, int? limit, string? reason) =>
        {
            var parsedType = EventTypes.Parse(type);
            if (!string.IsNullOrWhiteSpace(type) && parsedType is null)
            {
                return Results.BadRequest(new { error = $"Unknown event type '{type}'." });
            }

            var normSource = TelemetryQueries.NormalizeSource(source);
            var normHours = TelemetryQueries.NormalizeHours(hours);
            var filter = new EventFilter(
                normSource,
                normHours,
                parsedType,
                string.IsNullOrWhiteSpace(weapon) ? null : weapon,
                minPing,
                minDistance,
                anomaliesOnly ?? false,
                Math.Clamp(limit ?? 5000, 1, 10_000),
                string.IsNullOrWhiteSpace(reason) ? null : reason);
            var result = q.Events(filter, maxLimit: 10_000);

            if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            {
                var payload = JsonSerializer.Serialize(new
                {
                    exportedAtUtc = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                    filters = new
                    {
                        source = normSource,
                        hours = normHours,
                        type,
                        weapon = filter.Weapon,
                        reason = filter.RejectReason,
                        minPing = filter.MinPing,
                        minDistance = filter.MinDistance,
                        anomaliesOnly = filter.AnomaliesOnly,
                    },
                    total = result.Total,
                    included = result.Items.Count,
                    items = result.Items,
                }, ExportJsonOptions);
                return Results.File(Encoding.UTF8.GetBytes(payload), "application/json; charset=utf-8", $"combat-events-{normSource}-{normHours}h.json");
            }

            var csv = FormatEventsCsv(result.Items);
            return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"combat-events-{normSource}-{normHours}h.csv");
        });

        api.MapGet("/weapons", (TelemetryQueries q, string? source, int? hours) =>
            Results.Ok(new { items = q.Weapons(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours)) }));

        api.MapGet("/weapons/export", (TelemetryQueries q, TimeProvider time, string? format, string? source, int? hours) =>
        {
            var normSource = TelemetryQueries.NormalizeSource(source);
            var normHours = TelemetryQueries.NormalizeHours(hours);
            var weapons = q.Weapons(normSource, normHours);
            if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            {
                var versions = q.WeaponVersions(normSource, normHours);
                var payload = JsonSerializer.Serialize(new
                {
                    exportedAtUtc = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                    source = normSource,
                    hours = normHours,
                    items = weapons,
                    versions,
                }, ExportJsonOptions);
                return Results.File(Encoding.UTF8.GetBytes(payload), "application/json; charset=utf-8", $"combat-weapons-{normSource}-{normHours}h.json");
            }

            var csv = FormatWeaponsCsv(weapons);
            return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"combat-weapons-{normSource}-{normHours}h.csv");
        });

        api.MapGet("/snapshots", (SnapshotStore store) => Results.Ok(new { items = store.List() }));

        api.MapGet("/snapshots/{id:long}", (SnapshotStore store, long id) =>
        {
            var snap = store.Get(id);
            return snap is null ? Results.NotFound(new { error = "Snapshot not found." }) : Results.Ok(snap);
        });

        api.MapGet("/snapshots/{id:long}/export", (SnapshotStore store, long id) =>
        {
            var snap = store.Export(id);
            if (snap is null)
            {
                return Results.NotFound(new { error = "Snapshot not found." });
            }

            var payload = JsonSerializer.Serialize(snap, ExportJsonOptions);
            var fileName = $"{Slugify(snap.Name)}.ct-snapshot.json";
            return Results.File(Encoding.UTF8.GetBytes(payload), "application/json; charset=utf-8", fileName);
        });

        api.MapPost("/snapshots", (SnapshotStore store, TelemetryQueries q, CreateSnapshotRequest body) =>
        {
            try
            {
                var created = store.Create(
                    body.Name ?? string.Empty,
                    body.Note,
                    TelemetryQueries.NormalizeSource(body.Source),
                    TelemetryQueries.NormalizeHours(body.Hours),
                    q);
                return Results.Created($"/api/snapshots/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapPost("/snapshots/import", async (HttpContext ctx, SnapshotStore store, CancellationToken ct) =>
        {
            var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
            {
                sizeFeature.MaxRequestBodySize = SnapshotStore.MaxImportBytes;
            }

            if (ctx.Request.ContentLength > SnapshotStore.MaxImportBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(ctx.Request.Body, new JsonDocumentOptions { MaxDepth = 16 }, ct);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = "Invalid snapshot JSON: " + ex.Message });
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            using (doc)
            {
                try
                {
                    var created = store.Import(doc.RootElement);
                    return Results.Created($"/api/snapshots/{created.Id}", created);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }
        });

        api.MapDelete("/snapshots/{id:long}", (SnapshotStore store, long id) =>
            store.Delete(id) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Snapshot not found." }));

        api.MapGet("/weapons/versions", (TelemetryQueries q, string? source, int? hours) =>
            Results.Ok(q.WeaponVersions(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours))));

        api.MapGet("/weapons/names", (TelemetryQueries q) => Results.Ok(new { items = q.WeaponNames() }));

        api.MapGet("/servers", (TelemetryQueries q, string? source, int? hours, int? limit) =>
            Results.Ok(q.Servers(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours), limit ?? 6)));

        api.MapGet("/desync/profile", (TelemetryQueries q, string? source, int? hours, string? weapon) =>
            Results.Ok(q.DesyncProfile(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours), 900, weapon)));

        api.MapGet("/profiles", (ProfileService profiles) => Results.Ok(new { activeId = profiles.Active.Id, items = profiles.List() }));

        api.MapPost("/profiles", (ProfileService profiles, ProfileRequest body) =>
            ProfileCommand(() =>
            {
                var created = profiles.Create(body.Name ?? string.Empty);
                return new { ok = true, profile = created };
            }));

        api.MapPost("/profiles/{id}/rename", (ProfileService profiles, string id, ProfileRequest body) =>
            ProfileCommand(() => new { ok = true, profile = profiles.Rename(id, body.Name ?? string.Empty) }));

        api.MapPost("/profiles/{id}/activate", async (ProfileService profiles, DrainerService drainer, string id, CancellationToken ct) =>
            await ProfileCommandAsync(async () =>
            {
                await profiles.ActivateAsync(id, ct);
                drainer.Trigger();
                return new { ok = true };
            }));

        api.MapDelete("/profiles/{id}", async (ProfileService profiles, string id, CancellationToken ct) =>
            await ProfileCommandAsync(async () =>
            {
                await profiles.DeleteAsync(id, ct);
                return new { ok = true };
            }));

        api.MapGet("/settings", (SettingsService s) => Results.Ok(s.Get()));

        api.MapPost("/settings", async (SettingsService s, SettingsUpdate body, CancellationToken ct) =>
            Results.Ok(await s.UpdateAsync(body, ct)));

        api.MapPost("/drain", (DrainerService drainer) =>
        {
            drainer.Trigger();
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/demo", async (DemoGenerator demo, HttpRequest request, CancellationToken ct) =>
        {
            DemoRequest? body = null;
            if (request.ContentLength > 0)
            {
                body = await request.ReadFromJsonAsync<DemoRequest>(ct);
            }

            var (batches, events) = await demo.GenerateAsync(body?.Hours ?? 24, ct);
            return Results.Ok(new { ok = true, batches, events });
        });

        api.MapDelete("/demo", async (Ingestor ingestor, CancellationToken ct) =>
        {
            await ingestor.DeleteDemoAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/sdk/{file}", (string file, SdkFiles files) =>
        {
            var content = files.Read(file);
            if (content is null)
            {
                return Results.NotFound(new { error = "Unknown file." });
            }

            var mime = file.EndsWith(".rbxmx", StringComparison.OrdinalIgnoreCase)
                ? "application/xml; charset=utf-8"
                : "text/plain; charset=utf-8";
            return Results.File(Encoding.UTF8.GetBytes(content), mime, file);
        });

        api.MapPost("/studio/install-plugin", (PluginInstaller installer) =>
        {
            var result = installer.Install();
            return Results.Ok(new { ok = result.Ok, path = result.Path, error = result.Error });
        });

        api.MapDelete("/studio/data", async (Ingestor ingestor, CancellationToken ct) =>
        {
            await ingestor.DeleteStudioAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/shutdown", (IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        {
            loggers.CreateLogger("Shutdown").LogInformation("Shutdown requested from the web UI.");
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                lifetime.StopApplication();
            });
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/v1/ingest", async (HttpContext ctx, Ingestor ingestor, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
            {
                sizeFeature.MaxRequestBodySize = MaxIngestBytes;
            }

            if (ctx.Request.ContentLength > MaxIngestBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(ctx.Request.Body, new JsonDocumentOptions { MaxDepth = 16 }, ct);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = "Invalid JSON: " + ex.Message });
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            using (doc)
            {
                var decoded = BatchDecoder.Decode(doc.RootElement);
                if (decoded.Status != DecodeStatus.Ok)
                {
                    loggers.CreateLogger("Ingest").LogWarning("Rejected bridge batch: {Error}", decoded.Error);
                    return Results.BadRequest(new { error = decoded.Error });
                }

                var result = await ingestor.IngestAsync(decoded.Batch!, "bridge", ct);
                return Results.Json(new { accepted = result.NewEvents }, statusCode: StatusCodes.Status202Accepted);
            }
        });

        // Unknown API routes must not fall through to the SPA.
        api.MapFallback(() => Results.NotFound(new { error = "Not found." }));
    }

    private static IResult ProfileCommand(Func<object> action)
    {
        try
        {
            return Results.Ok(action());
        }
        catch (ProfileException ex)
        {
            return Results.Ok(new { ok = false, error = ex.Message });
        }
    }

    private static async Task<IResult> ProfileCommandAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (ProfileException ex)
        {
            return Results.Ok(new { ok = false, error = ex.Message });
        }
        catch (IOException ex)
        {
            return Results.Ok(new { ok = false, error = "Could not change the profile folder: " + ex.Message });
        }
    }

    private static readonly JsonSerializerOptions ExportJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string FormatEventsCsv(IReadOnlyList<EventDto> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("id,time,source,match_id,event_type,weapon,damage,attacker_ping_ms,defender_ping_ms,distance_studs,attacker,defender,anomalous,reject_reason,parry_offset_ms,metadata");
        foreach (var e in items)
        {
            var meta = e.Metadata.HasValue ? e.Metadata.Value.GetRawText() : string.Empty;
            sb.Append(e.Id.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(CsvCell(e.Time)).Append(',')
              .Append(CsvCell(e.Source)).Append(',')
              .Append(CsvCell(e.MatchId)).Append(',')
              .Append(CsvCell(e.EventType)).Append(',')
              .Append(CsvCell(e.WeaponName)).Append(',')
              .Append(e.Damage.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(e.AttackerPingMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(e.DefenderPingMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(e.DistanceStuds?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(CsvCell(e.Attacker)).Append(',')
              .Append(CsvCell(e.Defender)).Append(',')
              .Append(e.Anomalous ? "true" : "false").Append(',')
              .Append(CsvCell(e.RejectReason)).Append(',')
              .Append(e.ParryOffsetMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .AppendLine(CsvCell(meta));
        }

        return sb.ToString();
    }

    public static string FormatWeaponsCsv(IReadOnlyList<WeaponDto> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("weapon_name,attempts,swings,confirmed,rejected,parry_success,parry_fail,hit_rate,rejection_rate,parry_suffered_rate,avg_damage,avg_ping_ms,anomalies");
        foreach (var w in items)
        {
            sb.Append(CsvCell(w.WeaponName)).Append(',')
              .Append(w.Attempts.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.Swings.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.Confirmed.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.Rejected.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.ParrySuccess.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.ParryFail.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(w.HitRate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(w.RejectionRate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(w.ParrySufferedRate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(w.AvgDamage?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(w.AvgPingMs?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .AppendLine(w.Anomalies.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static string CsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return value;
    }

    private static string Slugify(string value)
    {
        var sb = new StringBuilder();
        var prevDash = false;
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "snapshot" : slug[..Math.Min(slug.Length, 48)];
    }
}
