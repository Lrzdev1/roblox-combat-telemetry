using System.Text.Json;
using CombatTelemetry.Infrastructure;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Mcp;

namespace CombatTelemetry.Tests;

public class McpTests
{
    private static McpHandler CreateHandler(Harness h) =>
        new(
            new AppOptions { Port = 7878, DataDir = h.Dir, OpenBrowser = false },
            h.Settings,
            h.Queries,
            h.Vault,
            h.Status,
            h.Ingestor,
            h.Snapshots);

    private static JsonElement Call(McpHandler handler, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var res = handler.HandleMessage(doc.RootElement);
        Assert.NotNull(res);
        return JsonDocument.Parse(res!.ToJsonString()).RootElement;
    }

    [Fact]
    public void Initialize_and_tools_list_return_expected_manifest()
    {
        using var h = new Harness(configure: false);
        var mcp = CreateHandler(h);

        var init = Call(mcp, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.Equal(McpHandler.ProtocolVersion, init.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("combat-telemetry", init.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        using var notifDoc = JsonDocument.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Null(mcp.HandleMessage(notifDoc.RootElement));

        var list = Call(mcp, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("get_status", tools);
        Assert.Contains("get_overview", tools);
        Assert.Contains("get_desync_profile", tools);
        Assert.Contains("get_events", tools);
        Assert.Contains("get_event_timeline", tools);
        Assert.Contains("get_weapons", tools);
        Assert.Contains("get_weapon_versions", tools);
        Assert.Contains("get_servers", tools);
        Assert.Contains("list_snapshots", tools);
        Assert.Contains("get_snapshot", tools);
    }

    [Fact]
    public async Task Tools_call_queries_live_telemetry_and_timeline()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;
        var b = new BatchBuilder("studio", "sessmcp00001", ws, 900, 0, t0, limits: new AnomalyLimits(240, 18));
        b.Add(EventTypes.ParryFail, "Katana", 0, 60, 120, 5.0, 1, 2, "mcp-duel", t0 + 1000, true, """{"timingOffsetMs":55}""");
        b.Add(EventTypes.HitRejected, "Katana", 0, 210, 120, 18.0, 1, 2, "mcp-duel", t0 + 1300, true, """{"reason":"out_of_range"}""");
        b.Add(EventTypes.HitConfirmed, "Katana", 25, 60, 70, 5.0, 2, 1, "mcp-duel", t0 + 1800);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(b.ToJsonString()).Batch!, "bridge");

        var mcp = CreateHandler(h);

        var statusRes = Call(mcp, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""");
        var statusPayload = JsonDocument.Parse(statusRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal(3, statusPayload.GetProperty("totals").GetProperty("events").GetInt64());
        Assert.Equal(1, statusPayload.GetProperty("bridge").GetProperty("batches").GetInt64());
        Assert.Equal(240, statusPayload.GetProperty("thresholds").GetProperty("maxPingMs").GetInt32());
        Assert.Equal("studio", statusPayload.GetProperty("thresholds").GetProperty("origin").GetString());

        var eventsRes = Call(mcp, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_events","arguments":{"source":"studio","reason":"out_of_range"}}}""");
        var eventsPayload = JsonDocument.Parse(eventsRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        var targetId = eventsPayload.GetProperty("items")[0].GetProperty("id").GetInt64();

        var timelineRes = Call(mcp, $$"""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_event_timeline","arguments":{"eventId":{{targetId}},"windowMs":5000} } }""");
        var timelinePayload = JsonDocument.Parse(timelineRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal(3, timelinePayload.GetProperty("events").GetArrayLength());

        var profileRes = Call(mcp, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_desync_profile","arguments":{"source":"studio","hours":24}}}""");
        var profilePayload = JsonDocument.Parse(profileRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal("out_of_range", profilePayload.GetProperty("rejectReasons")[0].GetProperty("reason").GetString());
        Assert.Equal(1, profilePayload.GetProperty("parryTiming").GetProperty("lateFail").GetInt64());

        // Missing event returns tool error (isError = true)
        var missingRes = Call(mcp, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"get_event_timeline","arguments":{"eventId":999999}}}""");
        Assert.True(missingRes.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Stdio_runner_processes_multiple_lines()
    {
        using var h = new Harness(configure: false);
        var mcp = CreateHandler(h);
        var input = new StringReader(
            """{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n" +
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n" +
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n");
        var output = new StringWriter();

        await McpHandler.RunStdioAsync(mcp, input, output, CancellationToken.None);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(1, JsonDocument.Parse(lines[0]).RootElement.GetProperty("id").GetInt32());
        Assert.Equal(2, JsonDocument.Parse(lines[1]).RootElement.GetProperty("id").GetInt32());
    }
}
