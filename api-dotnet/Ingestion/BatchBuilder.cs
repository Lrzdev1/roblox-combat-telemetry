using System.Text.Json.Nodes;

namespace CombatTelemetry.Ingestion;

/// <summary>
/// Builds batch v1 payloads exactly like the Luau SDK does (docs/CONTRACTS.md §2). Used by the demo generator and
/// by tests to simulate game servers, so both exercise the real decoder.
/// </summary>
public sealed class BatchBuilder(
    string source,
    string sid,
    long windowStart,
    int windowLength,
    int part,
    long t0,
    double sample = 1,
    long placeVersion = 0,
    string jobId = "",
    AnomalyLimits? limits = null)
{
    private readonly AnomalyLimits _limits = limits ?? AnomalyLimits.Default;
    private readonly List<string> _weapons = [];
    private readonly Dictionary<string, int> _weaponIdx = new(StringComparer.Ordinal);
    private readonly List<string> _matches = [];
    private readonly Dictionary<string, int> _matchIdx = new(StringComparer.Ordinal);
    private readonly List<JsonArray> _events = [];
    private readonly SortedDictionary<int, Counters> _agg = [];

    public int EventCount => _events.Count;
    public long WindowStartMs => t0;

    public BatchBuilder Add(
        int type,
        string weapon,
        double damage,
        int attackerPing,
        int defenderPing,
        double distance,
        int attackerIdx,
        int defenderIdx,
        string matchId,
        long timeMs,
        bool keepRaw = true,
        string metadataJson = "")
    {
        var w = Intern(_weapons, _weaponIdx, weapon);
        var m = Intern(_matches, _matchIdx, matchId);
        if (!_agg.TryGetValue(w, out var c))
        {
            c = new Counters();
            _agg[w] = c;
        }

        var dist = distance < 0 ? -1 : Math.Round(distance, 1);
        var anomalous = EventTypes.IsAnomalous(type, dist < 0 ? null : dist, attackerPing < 0 ? null : attackerPing, defenderPing < 0 ? null : defenderPing, _limits);
        switch (type)
        {
            case EventTypes.HitAttempt:
                c.Swings++;
                break;
            case EventTypes.HitConfirmed:
                c.Confirmed++;
                c.DamageSum += damage;
                break;
            case EventTypes.HitRejected:
                c.Rejected++;
                break;
            case EventTypes.ParrySuccess:
                c.ParrySuccess++;
                break;
            case EventTypes.ParryFail:
                c.ParryFail++;
                break;
        }

        if (type <= EventTypes.HitRejected)
        {
            if (attackerPing >= 0)
            {
                c.PingSum += attackerPing;
                c.PingCount++;
            }

            if (defenderPing >= 0)
            {
                c.PingSum += defenderPing;
                c.PingCount++;
            }
        }

        if (type is EventTypes.HitConfirmed or EventTypes.HitRejected && dist >= 0)
        {
            c.DistSum += dist;
            c.DistCount++;
        }

        if (anomalous)
        {
            c.Anomalies++;
        }

        if (keepRaw)
        {
            _events.Add(new JsonArray(
                Math.Max(0, timeMs - t0),
                type,
                w,
                Math.Round(type == EventTypes.HitConfirmed ? damage : 0, 2),
                attackerPing,
                defenderPing,
                dist,
                attackerIdx,
                defenderIdx,
                m,
                metadataJson));
        }

        return this;
    }

    public JsonObject ToJson()
    {
        var agg = new JsonArray();
        foreach (var (w, c) in _agg)
        {
            agg.Add(new JsonArray(w, c.Swings, c.Confirmed, c.Rejected, c.ParrySuccess, c.ParryFail,
                Math.Round(c.DamageSum, 2), c.PingSum, c.PingCount, Math.Round(c.DistSum, 1), c.DistCount, c.Anomalies));
        }

        var obj = new JsonObject
        {
            ["v"] = 1,
            ["sdk"] = "0.1.0",
            ["src"] = source,
            ["sid"] = sid,
            ["job"] = jobId,
            ["pid"] = 0,
            ["pv"] = placeVersion,
            ["ws"] = windowStart,
            ["wl"] = windowLength,
            ["part"] = part,
            ["t0"] = t0,
            ["sample"] = sample,
            ["dropped"] = 0,
        };
        if (limits is { } lim)
        {
            obj["lim"] = new JsonArray(lim.PingMs, lim.DistanceStuds);
        }

        obj["weapons"] = new JsonArray(_weapons.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        obj["matches"] = new JsonArray(_matches.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        obj["e"] = new JsonArray(_events.Select(x => (JsonNode)x.DeepClone()).ToArray());
        obj["agg"] = agg;
        return obj;
    }

    public string ToJsonString() => ToJson().ToJsonString();

    public string Key => $"{windowStart}_{sid}_{part}";

    private static int Intern(List<string> list, Dictionary<string, int> index, string value)
    {
        if (!index.TryGetValue(value, out var i))
        {
            i = list.Count;
            list.Add(value);
            index[value] = i;
        }

        return i;
    }

    private sealed class Counters
    {
        public long Swings;
        public long Confirmed;
        public long Rejected;
        public long ParrySuccess;
        public long ParryFail;
        public double DamageSum;
        public double PingSum;
        public long PingCount;
        public double DistSum;
        public long DistCount;
        public long Anomalies;
    }
}
