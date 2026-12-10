using System.Text.Json;
using System.Text.Json.Nodes;
using CombatTelemetry.Api;
using CombatTelemetry.Draining;
using CombatTelemetry.Infrastructure;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Queries;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Mcp;

/// <summary>
/// Local-only Model Context Protocol (MCP) JSON-RPC 2.0 server exposing read-only combat telemetry tools
/// over both Streamable HTTP (POST /mcp) and stdio (--mcp).
/// </summary>
public sealed class McpHandler(
    AppOptions options,
    SettingsStore settings,
    TelemetryQueries queries,
    KeyVault? vault = null,
    DrainerStatus? drainer = null,
    Ingestor? ingestor = null,
    SnapshotStore? snapshots = null)
{
    public const string ProtocolVersion = "2025-03-26";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static readonly JsonArray ToolsManifest = BuildToolsManifest();

    /// <summary>Handles one JSON-RPC message. Returns null for notifications (no response required).</summary>
    public JsonObject? HandleMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(null, -32600, "Invalid Request: expected JSON object.");
        }

        var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
        JsonNode? id = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;

        if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
        {
            return hasId ? ErrorResponse(id, -32600, "Invalid Request: missing method.") : null;
        }

        var method = methodEl.GetString()!;
        var hasParams = root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object;

        // Notifications have no id and expect no JSON-RPC response.
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        return method switch
        {
            "initialize" => ResultResponse(id, new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject(),
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "combat-telemetry",
                    ["version"] = Endpoints.Version,
                },
            }),
            "ping" => ResultResponse(id, new JsonObject()),
            "tools/list" => ResultResponse(id, new JsonObject
            {
                ["tools"] = ToolsManifest.DeepClone(),
            }),
            "tools/call" => HandleToolCall(id, hasParams ? paramsEl : default),
            _ => ErrorResponse(id, -32601, $"Method not found: '{method}'."),
        };
    }

    private JsonObject HandleToolCall(JsonNode? id, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("name", out var nameEl) ||
            nameEl.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, -32602, "Invalid params: 'name' is required.");
        }

        var name = nameEl.GetString()!;
        var args = paramsEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object
            ? argsEl
            : default;

        try
        {
            var payload = name switch
            {
                "get_status" => CallGetStatus(),
                "get_overview" => queries.Overview(
                    TelemetryQueries.NormalizeSource(OptString(args, "source")),
                    TelemetryQueries.NormalizeHours(OptInt(args, "hours"))),
                "get_desync_profile" => queries.DesyncProfile(
                    TelemetryQueries.NormalizeSource(OptString(args, "source")),
                    TelemetryQueries.NormalizeHours(OptInt(args, "hours")),
                    Math.Clamp(OptInt(args, "maxPoints") ?? 200, 10, 900),
                    OptString(args, "weapon")),
                "get_events" => CallGetEvents(args),
                "get_event_timeline" => CallGetEventTimeline(args),
                "get_weapons" => new
                {
                    items = queries.Weapons(
                        TelemetryQueries.NormalizeSource(OptString(args, "source")),
                        TelemetryQueries.NormalizeHours(OptInt(args, "hours"))),
                },
                "get_weapon_versions" => queries.WeaponVersions(
                    TelemetryQueries.NormalizeSource(OptString(args, "source")),
                    TelemetryQueries.NormalizeHours(OptInt(args, "hours"))),
                "get_servers" => queries.Servers(
                    TelemetryQueries.NormalizeSource(OptString(args, "source")),
                    TelemetryQueries.NormalizeHours(OptInt(args, "hours")),
                    Math.Clamp(OptInt(args, "limit") ?? 10, 1, 100)),
                "list_snapshots" => new { items = snapshots?.List() ?? [] },
                "get_snapshot" => CallGetSnapshot(args),
                _ => throw new KeyNotFoundException($"Unknown tool '{name}'."),
            };

            return ToolTextResult(id, JsonSerializer.Serialize(payload, Json), isError: false);
        }
        catch (KeyNotFoundException ex)
        {
            return ErrorResponse(id, -32602, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return ToolTextResult(id, ex.Message, isError: true);
        }
        catch (Exception ex)
        {
            return ToolTextResult(id, "Tool error: " + ex.Message, isError: true);
        }
    }

    private object CallGetStatus()
    {
        var totals = queries.Totals();
        var snap = drainer?.Snapshot();
        var pluginPath = Studio.PluginInstaller.InstalledPath();
        var effective = settings.EffectiveAnomalyLimits();
        return new
        {
            version = Endpoints.Version,
            dataDir = options.DataDir,
            configured = settings.UniverseId is not null && (vault?.HasKey ?? false),
            universeId = settings.UniverseId,
            dataStoreName = settings.DataStoreName,
            thresholds = new
            {
                maxPingMs = effective.Limits.PingMs,
                maxDistanceStuds = effective.Limits.DistanceStuds,
                origin = effective.Origin,
            },
            drainer = snap is null ? null : new
            {
                state = snap.State,
                lastRunUtc = snap.LastRunUtc?.UtcDateTime,
                lastSuccessUtc = snap.LastSuccessUtc?.UtcDateTime,
                lastError = snap.LastError,
                pendingKeys = snap.PendingKeys,
                drainedKeys = snap.DrainedKeys,
            },
            bridge = new
            {
                lastBatchUtc = ingestor is not null && ingestor.LastBridgeBatchMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ingestor.LastBridgeBatchMs).UtcDateTime
                    : (DateTime?)null,
                batches = ingestor?.BridgeBatches ?? 0,
                pluginInstalled = pluginPath is not null,
                pluginPath,
            },
            totals = new { events = totals.Events, batches = totals.Batches },
            hasDemoData = totals.HasDemo,
            hasStudioData = totals.HasStudio,
        };
    }

    private object CallGetEvents(JsonElement args)
    {
        var typeText = OptString(args, "type");
        var parsedType = EventTypes.Parse(typeText);
        if (!string.IsNullOrWhiteSpace(typeText) && parsedType is null)
        {
            throw new ArgumentException($"Unknown event type '{typeText}'. Expected one of: {string.Join(", ", EventTypes.Names)}.");
        }

        var filter = new EventFilter(
            TelemetryQueries.NormalizeSource(OptString(args, "source")),
            TelemetryQueries.NormalizeHours(OptInt(args, "hours")),
            parsedType,
            OptString(args, "weapon"),
            OptInt(args, "minPing"),
            OptDouble(args, "minDistance"),
            OptBool(args, "anomaliesOnly") ?? false,
            Math.Clamp(OptInt(args, "limit") ?? 50, 1, 200),
            OptString(args, "reason"));
        return queries.Events(filter);
    }

    private object CallGetEventTimeline(JsonElement args)
    {
        var eventId = OptLong(args, "eventId");
        if (eventId is null or <= 0)
        {
            throw new ArgumentException("Parameter 'eventId' (positive integer) is required.");
        }

        var windowMs = OptInt(args, "windowMs") ?? 5000;
        var ctx = queries.EventContext(eventId.Value, windowMs);
        if (ctx is null)
        {
            throw new ArgumentException($"Event {eventId.Value} was not found.");
        }

        return ctx;
    }

    private object CallGetSnapshot(JsonElement args)
    {
        var snapshotId = OptLong(args, "snapshotId");
        if (snapshotId is null or <= 0)
        {
            throw new ArgumentException("Parameter 'snapshotId' (positive integer) is required.");
        }

        var snap = snapshots?.Get(snapshotId.Value);
        if (snap is null)
        {
            throw new ArgumentException($"Snapshot {snapshotId.Value} was not found.");
        }

        return snap;
    }

    public static async Task RunStdioAsync(McpHandler handler, TextReader input, TextWriter output, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? response;
            try
            {
                using var doc = JsonDocument.Parse(line);
                response = handler.HandleMessage(doc.RootElement);
            }
            catch (JsonException ex)
            {
                response = ErrorResponse(null, -32700, "Parse error: " + ex.Message);
            }

            if (response is not null)
            {
                await output.WriteLineAsync(response.ToJsonString());
                await output.FlushAsync(ct);
            }
        }
    }

    public static void MapHttp(WebApplication app)
    {
        app.MapPost("/mcp", async (HttpContext ctx, McpHandler handler, CancellationToken ct) =>
        {
            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(ctx.Request.Body, new JsonDocumentOptions { MaxDepth = 16 }, ct);
            }
            catch (JsonException ex)
            {
                await WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, ErrorResponse(null, -32700, "Parse error: " + ex.Message), ct);
                return;
            }

            using (doc)
            {
                var response = handler.HandleMessage(doc.RootElement);
                if (response is null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                    ctx.Response.ContentLength = 0;
                    return;
                }

                await WriteJsonAsync(ctx, StatusCodes.Status200OK, response, ct);
            }
        });
    }

    private static async Task WriteJsonAsync(HttpContext ctx, int statusCode, JsonObject payload, CancellationToken ct)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString());
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ct);
    }

    private static JsonObject ResultResponse(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject ToolTextResult(JsonNode? id, string text, bool isError) => ResultResponse(id, new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = text,
        }),
        ["isError"] = isError,
    });

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static string? OptString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? OptInt(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v
            : null;

    private static long? OptLong(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v)
            ? v
            : null;

    private static double? OptDouble(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) && double.IsFinite(v)
            ? v
            : null;

    private static bool? OptBool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : null;

    private static JsonArray BuildToolsManifest()
    {
        static JsonObject Prop(string type, string description, string[]? enumValues = null)
        {
            var o = new JsonObject { ["type"] = type, ["description"] = description };
            if (enumValues is not null)
            {
                o["enum"] = new JsonArray(enumValues.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
            }

            return o;
        }

        static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
        {
            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
            };
            if (required is { Length: > 0 })
            {
                schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
            }

            return new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
            };
        }

        static JsonObject CommonScopeProps() => new()
        {
            ["source"] = Prop("string", "Telemetry source filter.", ["all", "live", "studio", "demo"]),
            ["hours"] = Prop("integer", "Look-back window in hours (1 to 336, default 24)."),
        };

        var eventProps = CommonScopeProps();
        eventProps["type"] = Prop("string", "Filter by event type.", EventTypes.Names);
        eventProps["weapon"] = Prop("string", "Exact weapon name filter.");
        eventProps["reason"] = Prop("string", "Filter rejected hits by rejection reason (e.g. out_of_range, ping_window, unspecified).");
        eventProps["minPing"] = Prop("integer", "Minimum attacker or defender ping in ms.");
        eventProps["minDistance"] = Prop("number", "Minimum distance in studs.");
        eventProps["anomaliesOnly"] = Prop("boolean", "If true, return only anomalous events.");
        eventProps["limit"] = Prop("integer", "Maximum events to return (1 to 200, default 50).");

        var profileProps = CommonScopeProps();
        profileProps["weapon"] = Prop("string", "Optional exact weapon name to scope the desync profile, rejection reasons and parry timing histogram.");
        profileProps["maxPoints"] = Prop("integer", "Max scatter points per hit type (10 to 900, default 200).");

        var serverProps = CommonScopeProps();
        serverProps["limit"] = Prop("integer", "Maximum servers to return (1 to 100, default 10).");

        return new JsonArray(
            Tool("get_status", "Get Combat Telemetry app status, totals, active anomaly thresholds, Studio bridge stats and Open Cloud drainer state.", new JsonObject()),
            Tool("get_overview", "Get combat health totals (hits, rejection rate, average ping, parry rate, hourly series and previous-window comparison).", CommonScopeProps()),
            Tool("get_desync_profile", "Get desync diagnosis: ping bands, ping x distance quadrants, rejection curve, rejection reason breakdown, and parry timing offset distribution.", profileProps),
            Tool("get_events", "Query raw combat telemetry events (newest first) including rejection reasons, parry timing offsets and metadata.", eventProps),
            Tool("get_event_timeline", "Get the chronological combat sequence (+/- windowMs) around a specific event id for the same match and participants.", new JsonObject
            {
                ["eventId"] = Prop("integer", "Numeric id of the event returned by get_events."),
                ["windowMs"] = Prop("integer", "Window before and after the event in milliseconds (1000 to 30000, default 5000)."),
            }, ["eventId"]),
            Tool("get_weapons", "Get exact per-weapon combat balance counters (attempts, hit rate, parry suffered rate, rejection rate, average damage and ping).", CommonScopeProps()),
            Tool("get_weapon_versions", "Compare weapon balance stats across Roblox published place versions to audit before/after patch impact.", CommonScopeProps()),
            Tool("get_servers", "List game server sessions ranked by hit volume with rejection rate, average ping and hourly heat cells.", serverProps),
            Tool("list_snapshots", "List saved or imported playtest snapshots for before/after comparison.", new JsonObject()),
            Tool("get_snapshot", "Get full overview, desync profile and weapon balance counters of a saved playtest snapshot.", new JsonObject
            {
                ["snapshotId"] = Prop("integer", "Numeric id of the snapshot returned by list_snapshots."),
            }, ["snapshotId"]));
    }
}
