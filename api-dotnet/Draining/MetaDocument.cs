using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CombatTelemetry.Draining;

/// <summary>The `_meta` control entry (scope "global"), written only by the app. See docs/CONTRACTS.md §3.</summary>
public sealed class MetaDocument
{
    public const string Scope = "global";
    public const string Key = "_meta";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public int V { get; set; } = 1;
    public long LastDrainUtc { get; set; }
    public MetaLease? Lease { get; set; }
    public int MaxBacklogHours { get; set; } = 72;
    public int HardStopHours { get; set; } = 336;
    public int MaxSupportedV { get; set; } = 1;
    public string Mode { get; set; } = "normal";
    public int LiveWindowSec { get; set; } = 900;
    public int StudioWindowSec { get; set; } = 300;
    public double? NormalSampleRate { get; set; }

    /// <summary>
    /// Drain cursor per scope prefix ("l-", "s-"): every hour up to and including this one is fully drained.
    /// Shared so a PC that takes over the lease resumes where the previous drainer stopped.
    /// </summary>
    public Dictionary<string, long>? Cursors { get; set; }

    /// <summary>Unknown fields written by newer versions are preserved on rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static MetaDocument CreateDefault(long nowUtc) => new() { LastDrainUtc = nowUtc };

    /// <summary>Parses a value that may be a JSON object or a JSON string containing one.</summary>
    public static MetaDocument? Parse(JsonElement value)
    {
        try
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                return JsonSerializer.Deserialize<MetaDocument>(value.GetString() ?? "null", Json);
            }

            return value.ValueKind == JsonValueKind.Object ? value.Deserialize<MetaDocument>(Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public JsonNode ToJsonNode() => JsonSerializer.SerializeToNode(this, Json)!;

    public int WindowSecondsFor(string scopePrefix) =>
        Math.Clamp(scopePrefix == ScopeNames.StudioPrefix ? StudioWindowSec : LiveWindowSec, 10, 3600);
}

public sealed class MetaLease
{
    public string MachineId { get; set; } = string.Empty;
    public long ExpiresUtc { get; set; }
}

/// <summary>Scope and key naming from docs/CONTRACTS.md §3.</summary>
public static class ScopeNames
{
    public const string LivePrefix = "l-";
    public const string StudioPrefix = "s-";
    public static readonly string[] Prefixes = [LivePrefix, StudioPrefix];

    public static string ForHour(string prefix, long hourStartUtc) =>
        prefix + DateTimeOffset.FromUnixTimeSeconds(hourStartUtc).UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);

    public static long HourStart(long unixSeconds) => unixSeconds - (((unixSeconds % 3600) + 3600) % 3600);
}

/// <summary>Batch key "&lt;ws&gt;_&lt;sid&gt;_&lt;part&gt;".</summary>
public readonly record struct BatchKey(long WindowStart, string Sid, int Part)
{
    public static bool TryParse(string id, out BatchKey key)
    {
        key = default;
        var parts = id.Split('_');
        if (parts.Length != 3 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ws) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var part) ||
            parts[1].Length == 0)
        {
            return false;
        }

        key = new BatchKey(ws, parts[1], part);
        return true;
    }

    public override string ToString() => $"{WindowStart}_{Sid}_{Part}";
}
