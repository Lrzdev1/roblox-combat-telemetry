using System.Text.Json;
using CombatTelemetry.Ingestion;

namespace CombatTelemetry.Tests;

public class DecoderAndIngestTests
{
    [Fact]
    public void Decodes_object_and_string_values_identically()
    {
        var b = Harness.Batch("live", "abc123def456", 1765209600, 900, 0, confirmed: 3, rejected: 1);
        var json = b.ToJsonString();

        var fromObject = BatchDecoder.Decode(json);
        var fromString = BatchDecoder.Decode(JsonSerializer.Serialize(json));

        Assert.Equal(DecodeStatus.Ok, fromObject.Status);
        Assert.Equal(DecodeStatus.Ok, fromString.Status);
        Assert.Equal("1765209600_abc123def456_0", fromObject.Batch!.Key);
        Assert.Equal(4, fromString.Batch!.Events.Count);
        Assert.True(fromString.Batch.KeptAsAnomalous(fromString.Batch.Events[3]));
        Assert.Equal(3, fromObject.Batch.Aggs.Single().Confirmed);
    }

    [Fact]
    public void Newer_schema_is_reported_as_unsupported_not_malformed()
    {
        var result = BatchDecoder.Decode("""{"v":2,"src":"live"}""");
        Assert.Equal(DecodeStatus.UnsupportedVersion, result.Status);
        Assert.Equal(2, result.Version);
    }

    [Theory]
    [InlineData("""{"v":1}""")]
    [InlineData("""{"v":1,"src":"prod","sid":"a","ws":1,"wl":1,"t0":1}""")]
    [InlineData("""{"v":1,"src":"live","sid":"a b","ws":1,"wl":1,"t0":1}""")]
    [InlineData("""{"v":1,"src":"live","sid":"a","ws":1,"wl":1,"t0":1,"weapons":["x"],"e":[[0,9,0,0,0,0,0,0,0,0,""]]}""")]
    [InlineData("""{"v":1,"src":"live","sid":"a","ws":1,"wl":1,"t0":1,"weapons":["x"],"e":[[0,1,5,0,0,0,0,0,0,0,""]]}""")]
    [InlineData("not json")]
    public void Malformed_batches_are_rejected(string json)
    {
        Assert.Equal(DecodeStatus.Malformed, BatchDecoder.Decode(json).Status);
    }

    [Fact]
    public void Unknown_values_become_null_and_identity_keys_are_stripped_from_metadata()
    {
        var json = """
            {"v":1,"src":"studio","sid":"s1","ws":100,"wl":300,"t0":100000,"weapons":["Bow"],"matches":["m"],
             "e":[[5,1,0,10,-1,-1,-1,0,0,0,"{\"hitbox\":\"Head\",\"userId\":123,\"nested\":{\"DisplayName\":\"x\",\"ok\":1}}"]],
             "agg":[[0,0,1,0,0,0,10,0,0,0,0,0]]}
            """;
        var e = BatchDecoder.Decode(json).Batch!.Events.Single();
        Assert.Null(e.AttackerPing);
        Assert.Null(e.DefenderPing);
        Assert.Null(e.Distance);
        Assert.Equal(100005, e.TimeMs);
        Assert.Equal("""{"hitbox":"Head","nested":{"ok":1}}""", e.MetadataJson);
    }

    [Fact]
    public async Task Rereading_a_growing_batch_never_double_counts()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);

        var first = Harness.Batch("live", "sess00000001", ws, 900, 0, confirmed: 2);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(first.ToJsonString()).Batch!, "opencloud");

        // The SDK rewrites the same key with more events and cumulative counters.
        var second = Harness.Batch("live", "sess00000001", ws, 900, 0, confirmed: 5, rejected: 1);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(second.ToJsonString()).Batch!, "opencloud");
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(second.ToJsonString()).Batch!, "opencloud");

        var overview = h.Queries.Overview("all", 24);
        Assert.Equal(5, overview.Confirmed);
        Assert.Equal(1, overview.Rejected);
        Assert.Equal(6, h.Queries.Totals().Events);
    }

    [Fact]
    public async Task Weapon_rates_follow_the_contract()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var b = new BatchBuilder("live", "sess00000002", ws, 900, 0, ws * 1000);
        b.Add(EventTypes.HitAttempt, "Spear", 0, 50, -1, -1, 1, 0, "m", ws * 1000);
        b.Add(EventTypes.HitConfirmed, "Spear", 30, 50, 70, 10, 1, 2, "m", ws * 1000);
        b.Add(EventTypes.HitConfirmed, "Spear", 10, 50, 70, 10, 1, 2, "m", ws * 1000);
        b.Add(EventTypes.HitRejected, "Spear", 0, 50, 70, 20, 1, 2, "m", ws * 1000);
        b.Add(EventTypes.ParrySuccess, "Spear", 0, 50, 70, 5, 2, 1, "m", ws * 1000);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(b.ToJsonString()).Batch!, "opencloud");

        var spear = h.Queries.Weapons("all", 24).Single();
        Assert.Equal(4, spear.Attempts);
        Assert.Equal(0.5, spear.HitRate);
        Assert.Equal(0.25, spear.ParrySufferedRate);
        Assert.Equal(20, spear.AvgDamage);
        Assert.Equal(Math.Round(1.0 / 3, 4), spear.RejectionRate);
    }

    [Fact]
    public void Extracts_reject_reason_and_parry_timing_offset_from_metadata()
    {
        var json = """
            {"v":1,"src":"studio","sid":"s2","ws":100,"wl":300,"t0":100000,"weapons":["Katana"],"matches":["m1"],
             "e":[
               [10,2,0,0,120,80,18.2,1,2,0,"{\"reason\":\"Out of Range\"}"],
               [20,3,0,0,60,55,5.0,1,2,0,"{\"timingOffsetMs\":-14.5}"],
               [30,4,0,0,60,180,5.0,1,2,0,"{\"lateMs\":42}"],
               [40,4,0,0,60,70,5.0,1,2,0,"{\"earlyMs\":35}"]
             ],
             "agg":[[0,0,0,1,1,2,0,200,2,18.2,1,1]]}
            """;
        var events = BatchDecoder.Decode(json).Batch!.Events;
        Assert.Equal("out_of_range", events[0].RejectReason);
        Assert.Null(events[0].ParryOffsetMs);
        Assert.Null(events[1].RejectReason);
        Assert.Equal(-14.5, events[1].ParryOffsetMs);
        Assert.Equal(42.0, events[2].ParryOffsetMs);
        Assert.Equal(-35.0, events[3].ParryOffsetMs);
    }

    [Fact]
    public void Decodes_valid_lim_and_falls_back_to_default_when_missing_or_invalid()
    {
        const string validJson = """{"v":1,"src":"live","sid":"s1","ws":900,"wl":900,"t0":900000,"lim":[250,20.5],"weapons":["Katana"],"matches":["m"],"e":[[0,1,0,10,210,50,18,1,2,0,""]],"agg":[[0,0,1,0,0,0,10,260,2,18,1,0]]}""";
        var valid = BatchDecoder.Decode(validJson);
        Assert.Equal(DecodeStatus.Ok, valid.Status);
        Assert.Equal(new AnomalyLimits(250, 20.5), valid.Batch!.ReportedLimits);
        Assert.Equal(new AnomalyLimits(250, 20.5), valid.Batch.Limits);
        Assert.False(valid.Batch.KeptAsAnomalous(valid.Batch.Events[0]));

        const string missingJson = """{"v":1,"src":"live","sid":"s1","ws":900,"wl":900,"t0":900000,"weapons":["Katana"],"matches":["m"],"e":[[0,1,0,10,210,50,18,1,2,0,""]],"agg":[[0,0,1,0,0,0,10,260,2,18,1,1]]}""";
        var missing = BatchDecoder.Decode(missingJson);
        Assert.Equal(DecodeStatus.Ok, missing.Status);
        Assert.Null(missing.Batch!.ReportedLimits);
        Assert.Equal(AnomalyLimits.Default, missing.Batch.Limits);
        Assert.True(missing.Batch.KeptAsAnomalous(missing.Batch.Events[0]));

        string[] invalidLims =
        [
            "[10,15]",       // ping below min (20)
            "[2500,15]",     // ping above max (2000)
            "[180.5,15]",    // fractional ping
            "[180,0.5]",     // distance below min (1)
            "[180,501]",     // distance above max (500)
            "[180]",         // too short
            """["180",15]""",// wrong element type
            "\"bad\"",       // wrong top-level type
        ];
        foreach (var lim in invalidLims)
        {
            var json = $$"""{"v":1,"src":"live","sid":"s1","ws":900,"wl":900,"t0":900000,"lim":{{lim}},"weapons":[],"matches":[],"e":[],"agg":[]}""";
            var res = BatchDecoder.Decode(json);
            Assert.Equal(DecodeStatus.Ok, res.Status);
            Assert.Null(res.Batch!.ReportedLimits);
            Assert.Equal(AnomalyLimits.Default, res.Batch.Limits);
        }
    }

    [Fact]
    public void Migration_v3_adds_lim_columns_and_drops_legacy_threshold_keys()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ct-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "telemetry.db");
            var db = new CombatTelemetry.Storage.Database(dbPath);
            using (var c = db.Open())
            {
                CombatTelemetry.Storage.Database.Exec(c, """
                    CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE batches (
                        batch_key TEXT PRIMARY KEY, source TEXT NOT NULL, origin TEXT NOT NULL,
                        sid TEXT NOT NULL, ws INTEGER NOT NULL, wl INTEGER NOT NULL, part INTEGER NOT NULL,
                        place_id INTEGER NOT NULL, place_version INTEGER NOT NULL, job_id TEXT NOT NULL,
                        sdk TEXT NOT NULL, sample REAL NOT NULL, dropped INTEGER NOT NULL,
                        event_count INTEGER NOT NULL, first_seen_ms INTEGER NOT NULL, last_seen_ms INTEGER NOT NULL
                    );
                    INSERT INTO settings(key, value) VALUES ('anomaly_ping_ms', '220'), ('anomaly_distance_studs', '18'), ('retention_days', '45');
                    PRAGMA user_version = 2;
                    """);
            }

            db.Migrate();

            using (var c = db.Open())
            {
                Assert.True(Convert.ToInt64(CombatTelemetry.Storage.Database.Scalar(c, "PRAGMA user_version;")) >= 3L);
                using var colsCmd = c.CreateCommand();
                colsCmd.CommandText = "PRAGMA table_info(batches);";
                var cols = new HashSet<string>();
                using (var r = colsCmd.ExecuteReader())
                {
                    while (r.Read())
                    {
                        cols.Add(r.GetString(1));
                    }
                }

                Assert.Contains("lim_ping_ms", cols);
                Assert.Contains("lim_distance_studs", cols);
            }

            var store = new CombatTelemetry.Storage.SettingsStore(db);
            Assert.Null(store.Get("anomaly_ping_ms"));
            Assert.Null(store.Get("anomaly_distance_studs"));
            Assert.Equal(45, store.RetentionDays);
            Assert.Null(store.AnomalyOverride);
            var effective = store.EffectiveAnomalyLimits();
            Assert.Equal(AnomalyLimits.Default, effective.Limits);
            Assert.Equal("default", effective.Origin);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Tray_icon_renders_valid_png_and_cli_flags_control_tray()
    {
        var png = CombatTelemetry.Infrastructure.TrayIconArt.RenderPng(32);
        Assert.True(png.Length > 100);
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);

        Assert.True(CombatTelemetry.Infrastructure.AppOptions.Parse([]).EnableTray);
        Assert.False(CombatTelemetry.Infrastructure.AppOptions.Parse(["--no-tray"]).EnableTray);
        Assert.False(CombatTelemetry.Infrastructure.AppOptions.Parse(["--mcp"]).EnableTray);
    }

    [Fact]
    public void Rbxmx_model_generator_produces_valid_xml_and_escapes_cdata()
    {
        const string sample = "-- comment with ]]> terminator\nreturn { ok = true }\n";
        var xml = CombatTelemetry.Studio.SdkFiles.BuildModuleRbxmx("CombatTelemetry", sample);
        var doc = System.Xml.Linq.XDocument.Parse(xml);

        var item = Assert.Single(doc.Root!.Elements("Item"));
        Assert.Equal("ModuleScript", item.Attribute("class")?.Value);
        var props = item.Element("Properties")!;
        Assert.Equal("CombatTelemetry", props.Element("string")?.Value);
        Assert.Equal(sample, props.Element("ProtectedString")?.Value);
    }
}
