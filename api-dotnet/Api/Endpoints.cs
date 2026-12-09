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

public static class Endpoints
{
    public const long MaxIngestBytes = 4_194_304; // same ceiling as one DataStore value

    public static string Version { get; } =
        typeof(Endpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", (AppOptions options, SettingsStore settings, KeyVault vault, DrainerStatus drainer, Ingestor ingestor, TelemetryQueries queries) =>
        {
            var snapshot = drainer.Snapshot();
            var totals = queries.Totals();
            var pluginPath = PluginInstaller.InstalledPath();
            var effective = settings.EffectiveAnomalyLimits();
            return Results.Ok(new
            {
                version = Version,
                dataDir = options.DataDir,
                configured = settings.UniverseId is not null && vault.HasKey,
                universeId = settings.UniverseId,
                dataStoreName = settings.DataStoreName,
                drainer = new
                {
                    state = snapshot.State,
                    lastRunUtc = snapshot.LastRunUtc?.UtcDateTime,
                    lastSuccessUtc = snapshot.LastSuccessUtc?.UtcDateTime,
                    lastError = snapshot.LastError,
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

        api.MapGet("/weapons", (TelemetryQueries q, string? source, int? hours) =>
            Results.Ok(new { items = q.Weapons(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours)) }));

        api.MapGet("/weapons/versions", (TelemetryQueries q, string? source, int? hours) =>
            Results.Ok(q.WeaponVersions(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours))));

        api.MapGet("/weapons/names", (TelemetryQueries q) => Results.Ok(new { items = q.WeaponNames() }));

        api.MapGet("/servers", (TelemetryQueries q, string? source, int? hours, int? limit) =>
            Results.Ok(q.Servers(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours), limit ?? 6)));

        api.MapGet("/desync/profile", (TelemetryQueries q, string? source, int? hours, string? weapon) =>
            Results.Ok(q.DesyncProfile(TelemetryQueries.NormalizeSource(source), TelemetryQueries.NormalizeHours(hours), 900, weapon)));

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
            return content is null
                ? Results.NotFound(new { error = "Unknown file." })
                : Results.File(Encoding.UTF8.GetBytes(content), "text/plain; charset=utf-8", file);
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
}
