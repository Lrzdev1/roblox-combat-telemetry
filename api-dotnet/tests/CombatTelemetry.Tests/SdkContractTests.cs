using System.Text.Json;
using CombatTelemetry.Ingestion;

namespace CombatTelemetry.Tests;

/// <summary>
/// End-to-end contract check: batches produced by the real Luau SDK (run on the Luau VM by
/// tools/sdk-harness, see run.sh) must decode and ingest cleanly in the app.
/// The harness output is optional so plain `dotnet test` still works on machines without Rust;
/// set CT_SDK_HARNESS_OUT to make a missing output a failure (CI).
/// </summary>
public class SdkContractTests
{
    private static string? HarnessOutDir()
    {
        var fromEnv = Environment.GetEnvironmentVariable("CT_SDK_HARNESS_OUT");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "sdk-harness", "out");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static List<(string Scenario, string Key, string Value)> LoadHarnessBatches()
    {
        var dir = HarnessOutDir();
        var required = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CT_SDK_HARNESS_OUT"));
        if (dir == null || !Directory.Exists(dir) || Directory.GetFiles(dir, "*.json").Length == 0)
        {
            Assert.False(required, $"CT_SDK_HARNESS_OUT is set but has no harness output: {dir}");
            return [];
        }

        var list = new List<(string, string, string)>();
        foreach (var file in Directory.GetFiles(dir, "*.json").Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var b in doc.RootElement.GetProperty("batches").EnumerateArray())
            {
                list.Add((Path.GetFileNameWithoutExtension(file), b.GetProperty("key").GetString() ?? "", b.GetProperty("value").GetString()!));
            }
        }
        return list;
    }

    [Fact]
    public void Every_sdk_batch_decodes_and_its_key_matches_the_datastore_key()
    {
        var batches = LoadHarnessBatches();
        foreach (var (scenario, key, value) in batches)
        {
            var result = BatchDecoder.Decode(value);
            Assert.True(result.Status == DecodeStatus.Ok, $"{scenario}/{key}: {result.Status} {result.Error}");
            var batch = result.Batch!;

            // DataStore batches: the drainer trusts the key layout <ws>_<sid>_<part>.
            if (key.Length > 0)
            {
                Assert.Equal(key, batch.Key);
            }

            Assert.Equal(0, batch.WindowStart % batch.WindowLength);
            if (batch.Dropped == 0 && batch.Events.Count > 0)
            {
                var keptAnomalies = batch.Events.Count(batch.KeptAsAnomalous);
                var aggAnomalies = batch.Aggs.Sum(a => a.Anomalies);
                Assert.Equal(aggAnomalies, keptAnomalies);
            }

            foreach (var e in batch.Events)
            {
                Assert.InRange(e.Type, 0, EventTypes.Names.Length - 1);
                if (e.MetadataJson != null)
                {
                    Assert.DoesNotContain("userId", e.MetadataJson, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("displayName", e.MetadataJson, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task Sdk_batches_ingest_idempotently()
    {
        var batches = LoadHarnessBatches();
        if (batches.Count == 0)
        {
            return;
        }

        using var h = new Harness();
        foreach (var (_, _, value) in batches)
        {
            await h.Ingestor.IngestAsync(BatchDecoder.Decode(value).Batch!, "sdk-harness");
        }
        var first = Counts(h);

        // Re-ingesting the same batches (a retry, or a rewrite already seen) changes nothing.
        foreach (var (_, _, value) in batches)
        {
            await h.Ingestor.IngestAsync(BatchDecoder.Decode(value).Batch!, "sdk-harness");
        }
        Assert.Equal(first, Counts(h));
        Assert.True(first.Events > 0 && first.Batches > 0);
    }

    private static (long Batches, long Events, long AggRows, long Confirmed, long Rejected) Counts(Harness h)
    {
        using var c = h.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM batches), (SELECT COUNT(*) FROM events), (SELECT COUNT(*) FROM batch_agg),
                   (SELECT COALESCE(SUM(confirmed), 0) FROM batch_agg), (SELECT COALESCE(SUM(rejected), 0) FROM batch_agg)
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
    }

    [Theory]
    [InlineData("1", DecodeStatus.Ok)]
    [InlineData("1.0", DecodeStatus.Ok)]
    [InlineData("1.5", DecodeStatus.Malformed)]
    [InlineData("2.0", DecodeStatus.UnsupportedVersion)]
    public void Schema_version_accepts_luau_doubles(string v, DecodeStatus expected)
    {
        var json = $$"""{"v":{{v}},"src":"live","sid":"abc","ws":900,"wl":900,"t0":900,"part":0,"weapons":[],"e":[],"agg":[]}""";
        Assert.Equal(expected, BatchDecoder.Decode(json).Status);
    }
}
