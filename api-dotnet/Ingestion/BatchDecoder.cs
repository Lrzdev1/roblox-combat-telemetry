using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CombatTelemetry.Ingestion;

public static class EventTypes
{
    public const int HitAttempt = 0;
    public const int HitConfirmed = 1;
    public const int HitRejected = 2;
    public const int ParrySuccess = 3;
    public const int ParryFail = 4;

    public static readonly string[] Names = ["HIT_ATTEMPT", "HIT_CONFIRMED", "HIT_REJECTED", "PARRY_SUCCESS", "PARRY_FAIL"];

    public static string Name(int code) => code >= 0 && code < Names.Length ? Names[code] : "UNKNOWN";

    public static int? Parse(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var i = Array.FindIndex(Names, n => string.Equals(n, name.Trim(), StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : null;
    }

    /// <summary>Anomaly rule from docs/CONTRACTS.md §1.</summary>
    public static bool IsAnomalous(int type, double? distance, int? attackerPing, int? defenderPing, int maxPingMs = AnomalyLimits.DefaultPingMs, double maxDistanceStuds = AnomalyLimits.DefaultDistanceStuds) =>
        type == HitRejected || distance > maxDistanceStuds || attackerPing > maxPingMs || defenderPing > maxPingMs;

    public static bool IsAnomalous(int type, double? distance, int? attackerPing, int? defenderPing, AnomalyLimits limits) =>
        IsAnomalous(type, distance, attackerPing, defenderPing, limits.PingMs, limits.DistanceStuds);
}

/// <summary>
/// Ping / distance limits above which an event is anomalous. The SDK reports the limits each batch was classified
/// with ("lim"); batches from older SDKs omit it and were classified with the defaults.
/// </summary>
public readonly record struct AnomalyLimits(int PingMs, double DistanceStuds)
{
    public const int DefaultPingMs = 180;
    public const double DefaultDistanceStuds = 15;
    public const int MinPingMs = 20;
    public const int MaxPingMs = 2000;
    public const double MinDistanceStuds = 1;
    public const double MaxDistanceStuds = 500;

    public static AnomalyLimits Default => new(DefaultPingMs, DefaultDistanceStuds);

    /// <summary>Same bounds the SDK applies in Init; anything outside them was not produced by the SDK.</summary>
    public static AnomalyLimits? TryCreate(double pingMs, double distanceStuds) =>
        double.IsFinite(pingMs) && double.IsFinite(distanceStuds)
        && pingMs >= MinPingMs && pingMs <= MaxPingMs && pingMs == Math.Floor(pingMs)
        && distanceStuds >= MinDistanceStuds && distanceStuds <= MaxDistanceStuds
            ? new AnomalyLimits((int)pingMs, distanceStuds)
            : null;
}

public sealed record DecodedEvent(
    int Index,
    long TimeMs,
    int Type,
    string Weapon,
    double Damage,
    int? AttackerPing,
    int? DefenderPing,
    double? Distance,
    int AttackerIdx,
    int DefenderIdx,
    string MatchId,
    string? MetadataJson,
    string? RejectReason = null,
    double? ParryOffsetMs = null)
{
    public bool IsAnomalousUnder(AnomalyLimits limits) => EventTypes.IsAnomalous(Type, Distance, AttackerPing, DefenderPing, limits);
}

public sealed record DecodedAgg(
    string Weapon,
    long Swings,
    long Confirmed,
    long Rejected,
    long ParrySuccess,
    long ParryFail,
    double DamageSum,
    double PingSum,
    long PingCount,
    double DistSum,
    long DistCount,
    long Anomalies);

public sealed record DecodedBatch(
    int Version,
    string Sdk,
    string Source,
    string Sid,
    string JobId,
    long PlaceId,
    long PlaceVersion,
    long WindowStart,
    int WindowLength,
    int Part,
    long T0,
    double Sample,
    long Dropped,
    IReadOnlyList<DecodedEvent> Events,
    IReadOnlyList<DecodedAgg> Aggs,
    AnomalyLimits? ReportedLimits = null)
{
    public string Key => $"{WindowStart}_{Sid}_{Part}";

    /// <summary>The limits this batch was classified with: what the SDK reported, else the defaults older SDKs used.</summary>
    public AnomalyLimits Limits => ReportedLimits ?? AnomalyLimits.Default;

    /// <summary>
    /// Whether the SDK kept this row regardless of sampling. The weighted estimator relies on this being exactly the
    /// SDK's own decision, so it uses the batch's limits, never the dashboard's display limits.
    /// </summary>
    public bool KeptAsAnomalous(DecodedEvent e) => e.IsAnomalousUnder(Limits);
}

public enum DecodeStatus
{
    Ok,
    UnsupportedVersion,
    Malformed,
}

public sealed record DecodeResult(DecodeStatus Status, DecodedBatch? Batch, string? Error, int? Version = null)
{
    public static DecodeResult Fail(string error) => new(DecodeStatus.Malformed, null, error);
}

/// <summary>Validates and decodes batch format v1 (docs/CONTRACTS.md §2). Never throws on bad input.</summary>
public static class BatchDecoder
{
    public const int SupportedVersion = 1;
    public const int MaxEventsPerBatch = 200_000;
    private const int MaxNameLength = 64;
    private const int MaxMetadataLength = 4096;
    private static readonly HashSet<string> Sources = ["live", "studio", "demo"];
    private static readonly JsonDocumentOptions DocOptions = new() { MaxDepth = 16 };

    public static DecodeResult Decode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, DocOptions);
            return Decode(doc.RootElement);
        }
        catch (JsonException ex)
        {
            return DecodeResult.Fail("Invalid JSON: " + ex.Message);
        }
    }

    public static DecodeResult Decode(JsonElement value)
    {
        try
        {
            // Values written by the SDK are JSON strings containing the batch object.
            if (value.ValueKind == JsonValueKind.String)
            {
                var inner = value.GetString() ?? string.Empty;
                using var innerDoc = JsonDocument.Parse(inner, DocOptions);
                return DecodeObject(innerDoc.RootElement);
            }

            return DecodeObject(value);
        }
        catch (JsonException ex)
        {
            return DecodeResult.Fail("Invalid JSON: " + ex.Message);
        }
        catch (FormatException ex)
        {
            return DecodeResult.Fail(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return DecodeResult.Fail(ex.Message);
        }
    }

    private static DecodeResult DecodeObject(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return DecodeResult.Fail("Batch must be a JSON object.");
        }

        // Luau numbers are doubles: accept 1 and 1.0 alike, but never a fractional version.
        if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number
            || !vEl.TryGetDouble(out var vRaw) || vRaw != Math.Floor(vRaw) || vRaw > int.MaxValue || vRaw < int.MinValue)
        {
            return DecodeResult.Fail("Missing schema version 'v'.");
        }
        var version = (int)vRaw;

        if (version > SupportedVersion)
        {
            return new DecodeResult(DecodeStatus.UnsupportedVersion, null, $"Batch schema v{version} is newer than this app supports (v{SupportedVersion}).", version);
        }

        if (version < 1)
        {
            return DecodeResult.Fail($"Invalid schema version {version}.");
        }

        var source = RequiredString(root, "src");
        if (!Sources.Contains(source))
        {
            return DecodeResult.Fail($"Invalid source '{source}'.");
        }

        var sid = RequiredString(root, "sid");
        if (sid.Length is < 1 or > 32 || !sid.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-'))
        {
            return DecodeResult.Fail("Invalid session id 'sid'.");
        }

        var ws = RequiredLong(root, "ws");
        var wl = (int)RequiredLong(root, "wl");
        var t0 = RequiredLong(root, "t0");
        if (ws <= 0 || wl is <= 0 or > 86_400 || t0 <= 0)
        {
            return DecodeResult.Fail("Invalid window/time fields (ws, wl, t0).");
        }

        var part = (int)OptionalLong(root, "part", 0);
        if (part < 0)
        {
            return DecodeResult.Fail("Invalid part.");
        }

        var weapons = StringArray(root, "weapons");
        var matches = StringArray(root, "matches");

        var events = new List<DecodedEvent>();
        if (root.TryGetProperty("e", out var eEl) && eEl.ValueKind == JsonValueKind.Array)
        {
            var count = eEl.GetArrayLength();
            if (count > MaxEventsPerBatch)
            {
                return DecodeResult.Fail($"Too many events in one batch ({count}).");
            }

            var idx = 0;
            foreach (var row in eEl.EnumerateArray())
            {
                var ev = DecodeEvent(row, idx, t0, weapons, matches, sid);
                if (ev is null)
                {
                    return DecodeResult.Fail($"Malformed event row #{idx}.");
                }

                events.Add(ev);
                idx++;
            }
        }

        var aggs = new List<DecodedAgg>();
        if (root.TryGetProperty("agg", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var row in aEl.EnumerateArray())
            {
                var agg = DecodeAgg(row, weapons);
                if (agg is null)
                {
                    return DecodeResult.Fail($"Malformed agg row #{i}.");
                }

                aggs.Add(agg);
                i++;
            }
        }

        var batch = new DecodedBatch(
            version,
            Clean(OptionalString(root, "sdk"), 32),
            source,
            sid,
            Clean(OptionalString(root, "job"), 64),
            OptionalLong(root, "pid", 0),
            OptionalLong(root, "pv", 0),
            ws,
            wl,
            part,
            t0,
            Math.Clamp(OptionalDouble(root, "sample", 1), 0, 1),
            Math.Max(0, OptionalLong(root, "dropped", 0)),
            events,
            aggs,
            ReadLimits(root));
        return new DecodeResult(DecodeStatus.Ok, batch, null, version);
    }

    private static DecodedEvent? DecodeEvent(JsonElement row, int idx, long t0, string[] weapons, string[] matches, string sid)
    {
        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 10)
        {
            return null;
        }

        var dt = (long)Num(row[0]);
        var type = (int)Num(row[1]);
        var weaponIdx = (int)Num(row[2]);
        if (dt < 0 || type is < 0 or > 4 || weaponIdx < 0 || weaponIdx >= weapons.Length)
        {
            return null;
        }

        var damage = Num(row[3]);
        if (!double.IsFinite(damage))
        {
            damage = 0;
        }

        var matchIdx = (int)Num(row[9]);
        var matchId = matchIdx >= 0 && matchIdx < matches.Length ? matches[matchIdx] : "srv-" + sid;

        string? metadata = null;
        string? rejectReason = null;
        double? parryOffsetMs = null;
        if (row.GetArrayLength() > 10 && row[10].ValueKind == JsonValueKind.String)
        {
            (metadata, rejectReason, parryOffsetMs) = ParseMetadataAndFields(row[10].GetString(), type);
        }

        return new DecodedEvent(
            idx,
            t0 + dt,
            type,
            weapons[weaponIdx],
            Math.Round(damage, 3),
            NullableInt(row[4]),
            NullableInt(row[5]),
            NullableDistance(row[6]),
            Math.Max(0, (int)Num(row[7])),
            Math.Max(0, (int)Num(row[8])),
            matchId,
            metadata,
            rejectReason,
            parryOffsetMs);
    }

    private static DecodedAgg? DecodeAgg(JsonElement row, string[] weapons)
    {
        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 12)
        {
            return null;
        }

        var w = (int)Num(row[0]);
        if (w < 0 || w >= weapons.Length)
        {
            return null;
        }

        static long L(JsonElement e) => Math.Max(0, (long)Num(e));
        static double D(JsonElement e)
        {
            var v = Num(e);
            return double.IsFinite(v) ? Math.Max(0, v) : 0;
        }

        return new DecodedAgg(weapons[w], L(row[1]), L(row[2]), L(row[3]), L(row[4]), L(row[5]), D(row[6]), D(row[7]), L(row[8]), D(row[9]), L(row[10]), L(row[11]));
    }

    /// <summary>Identity keys the SDK already strips; removed again here as defense in depth (zero-PII rule).</summary>
    private static readonly HashSet<string> IdentityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "userId", "user_id", "name", "displayName", "display_name", "username", "user_name",
    };

    private static (string? Metadata, string? RejectReason, double? ParryOffsetMs) ParseMetadataAndFields(string? raw, int eventType)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxMetadataLength)
        {
            return (null, null, null);
        }

        try
        {
            var node = JsonNode.Parse(raw, documentOptions: DocOptions);
            if (node is not JsonObject obj)
            {
                return (null, null, null);
            }

            StripIdentity(obj);
            if (obj.Count == 0)
            {
                return (null, null, null);
            }

            string? rejectReason = null;
            if (eventType == EventTypes.HitRejected)
            {
                rejectReason = ExtractReason(obj);
            }

            double? parryOffsetMs = null;
            if (eventType is EventTypes.ParrySuccess or EventTypes.ParryFail)
            {
                parryOffsetMs = ExtractParryOffset(obj);
            }

            return (obj.ToJsonString(), rejectReason, parryOffsetMs);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static string? ExtractReason(JsonObject obj)
    {
        foreach (var key in new[] { "reason", "rejectReason", "reject_reason" })
        {
            if (obj.TryGetPropertyValue(key, out var val) && val is JsonValue jv && jv.TryGetValue<string>(out var text))
            {
                var cleaned = CleanReason(text);
                if (cleaned is not null)
                {
                    return cleaned;
                }
            }
        }

        return null;
    }

    private static string? CleanReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, 48));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= 48)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or ' ')
            {
                sb.Append(ch == ' ' ? '_' : char.ToLowerInvariant(ch));
            }
        }

        var result = sb.ToString().Trim('_');
        return result.Length == 0 ? null : result;
    }

    private static double? ExtractParryOffset(JsonObject obj)
    {
        foreach (var key in new[] { "timingOffsetMs", "timing_offset_ms", "parryOffsetMs", "offsetMs" })
        {
            if (TryReadFiniteDouble(obj, key, out var value))
            {
                return Math.Round(Math.Clamp(value, -2000, 2000), 1);
            }
        }

        if (TryReadFiniteDouble(obj, "lateMs", out var late) && late >= 0)
        {
            return Math.Round(Math.Clamp(late, 0, 2000), 1);
        }

        if (TryReadFiniteDouble(obj, "earlyMs", out var early) && early >= 0)
        {
            return Math.Round(-Math.Clamp(early, 0, 2000), 1);
        }

        return null;
    }

    private static bool TryReadFiniteDouble(JsonObject obj, string key, out double value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv)
        {
            return false;
        }

        if (jv.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            value = d;
            return true;
        }

        return false;
    }

    private static void StripIdentity(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).Where(IdentityKeys.Contains).ToList())
                {
                    obj.Remove(key);
                }

                foreach (var (_, child) in obj)
                {
                    StripIdentity(child);
                }

                break;
            case JsonArray arr:
                foreach (var child in arr)
                {
                    StripIdentity(child);
                }

                break;
        }
    }

    private static double Num(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetDouble() : throw new FormatException("Expected a number.");

    private static int? NullableInt(JsonElement e)
    {
        var v = Num(e);
        return v < 0 || !double.IsFinite(v) ? null : (int)Math.Min(v, 1_000_000);
    }

    private static double? NullableDistance(JsonElement e)
    {
        var v = Num(e);
        return v < 0 || !double.IsFinite(v) ? null : Math.Round(v, 1);
    }

    private static string RequiredString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : throw new FormatException($"Missing string field '{name}'.");

    private static string OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : string.Empty;

    private static long RequiredLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
            ? (long)el.GetDouble()
            : throw new FormatException($"Missing number field '{name}'.");

    private static long OptionalLong(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? (long)el.GetDouble() : fallback;

    /// <summary>Optional "lim": [pingMs, distanceStuds]. Missing or invalid means the batch used the defaults.</summary>
    private static AnomalyLimits? ReadLimits(JsonElement root)
    {
        if (!root.TryGetProperty("lim", out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 2
            || el[0].ValueKind != JsonValueKind.Number || el[1].ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return AnomalyLimits.TryCreate(el[0].GetDouble(), el[1].GetDouble());
    }

    private static double OptionalDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : fallback;

    private static string[] StringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return el.EnumerateArray()
            .Select(x => x.ValueKind == JsonValueKind.String ? Clean(x.GetString() ?? string.Empty, MaxNameLength) : string.Empty)
            .Select(x => x.Length == 0 ? "unknown" : x)
            .ToArray();
    }

    private static string Clean(string value, int maxLength)
    {
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value)
        {
            if (sb.Length >= maxLength)
            {
                break;
            }

            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Trim();
    }
}
