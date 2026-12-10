using CombatTelemetry.Ingestion;
using CombatTelemetry.Queries;

namespace CombatTelemetry.Tests;

/// <summary>The dashboard's derived numbers: comparison window, servers and the desync profile.</summary>
public class QueryTests
{
    private static Task Ingest(Harness h, BatchBuilder b) =>
        h.Ingestor.IngestAsync(BatchDecoder.Decode(b.ToJsonString()).Batch!, "opencloud");

    [Fact]
    public async Task Overview_compares_with_the_window_before_it()
    {
        using var h = new Harness(configure: false);
        var now = h.NowS - (h.NowS % 900);

        await Ingest(h, Harness.Batch("live", "sess00000001", now, 900, 0, confirmed: 9, rejected: 1));
        var overview = h.Queries.Overview("all", 24);
        Assert.Null(overview.Previous);

        // 30 h ago sits in the previous 24 h window; 60 h ago is outside both.
        var before = now - (30 * 3600);
        await Ingest(h, Harness.Batch("live", "sess00000002", before - (before % 900), 900, 0, confirmed: 3, rejected: 1));
        var old = now - (60 * 3600);
        await Ingest(h, Harness.Batch("live", "sess00000003", old - (old % 900), 900, 0, confirmed: 50));

        overview = h.Queries.Overview("all", 24);
        Assert.Equal(10, overview.TotalHits);
        // Hourly ping is the mean of both sides of every hit: (9 × (50 + 60) + (250 + 60)) / 20.
        Assert.Equal(65.0, Assert.Single(overview.Series).AvgPingMs);
        Assert.NotNull(overview.Previous);
        Assert.Equal(4, overview.Previous!.TotalHits);
        Assert.Equal(0.25, overview.Previous.RejectionRate);

        // A source filter applies to the comparison window too.
        Assert.Null(h.Queries.Overview("studio", 24).Previous);
    }

    [Fact]
    public async Task Servers_are_ranked_by_hits_with_their_latest_match()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        var busy = new BatchBuilder("live", "sess0000busy", ws, 900, 0, t0);
        for (var i = 0; i < 8; i++)
        {
            busy.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 60, 5, 1, 2, i < 4 ? "arena-1" : "arena-2", t0 + i);
        }

        busy.Add(EventTypes.HitRejected, "Katana", 0, 300, 60, 20, 1, 2, "arena-2", t0 + 100);
        busy.Add(EventTypes.HitRejected, "Katana", 0, 300, 60, 20, 1, 2, "arena-2", t0 + 101);
        await Ingest(h, busy);

        await Ingest(h, Harness.Batch("live", "sess0000calm", ws, 900, 0, confirmed: 3));
        await Ingest(h, Harness.Batch("studio", "sess0studio1", ws, 900, 0, confirmed: 1));

        var servers = h.Queries.Servers("all", 24, 2);
        Assert.Equal(3, servers.Total);
        Assert.Equal(2, servers.Items.Count);

        var top = servers.Items[0];
        Assert.Equal("sess0000busy", top.Sid);
        Assert.Equal(10, top.Hits);
        Assert.Equal(2, top.Rejected);
        Assert.Equal(0.2, top.RejectionRate);
        Assert.Equal("arena-2", top.LastMatchId);
        var hour = Assert.Single(top.Hourly);
        Assert.Equal(10, hour.Hits);
        Assert.Equal(2, hour.Rejected);
        Assert.Equal("sess0000calm", servers.Items[1].Sid);

        var studio = h.Queries.Servers("studio", 24, 6);
        Assert.Equal(1, studio.Total);
        Assert.Equal("sess0studio1", Assert.Single(studio.Items).Sid);
    }

    [Fact]
    public async Task Desync_profile_weights_sampled_hits_and_splits_by_limit()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        // The SDK keeps one normal confirmed hit in four; anomalies and rejections are always kept.
        var b = new BatchBuilder("live", "sess00000001", ws, 900, 0, t0, sample: 0.25);
        for (var i = 0; i < 100; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 60, 5, 1, 2, "m1", t0 + i, keepRaw: i % 4 == 0);
        }

        for (var i = 0; i < 10; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 250, 60, 18, 1, 2, "m1", t0 + 200 + i);
        }

        // Confirmed but over the ping limit: anomalous, so kept and counted once.
        b.Add(EventTypes.HitConfirmed, "Katana", 20, 250, 60, 5, 1, 2, "m1", t0 + 300);
        await Ingest(h, b);

        var profile = h.Queries.DesyncProfile("all", 24, 900);

        var low = Assert.Single(profile.PingBands, band => band.Key == "0-60");
        Assert.Equal(100, low.Hits);
        Assert.Equal(0, low.Rejected);

        var high = Assert.Single(profile.PingBands, band => band.Key == "240+");
        Assert.Equal(11, high.Hits);
        Assert.Equal(10, high.Rejected);

        Assert.Equal(100, Assert.Single(profile.Quadrants, q => q.Key == "within").Hits);
        Assert.Equal(1, Assert.Single(profile.Quadrants, q => q.Key == "ping").Hits);
        var both = Assert.Single(profile.Quadrants, q => q.Key == "both");
        Assert.Equal(10, both.Hits);
        Assert.Equal(1.0, both.RejectionRate);

        // Every raw hit is a point when there are fewer than maxPoints: 25 kept + 10 rejected + 1 anomalous.
        Assert.Equal(36, profile.PointsTotal);
        Assert.Equal(36, profile.Points.Count);
        Assert.Equal(10, profile.Points.Count(p => p[2] == 1));
    }

    [Fact]
    public async Task Desync_estimate_is_calibrated_to_the_exact_counters()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        // Declared sample 0.25, but chance kept one in five; and a full part dropped half the rejections.
        var b = new BatchBuilder("live", "sess00000001", ws, 900, 0, t0, sample: 0.25);
        for (var i = 0; i < 100; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 60, 5, 1, 2, "m1", t0 + i, keepRaw: i % 5 == 0);
        }

        for (var i = 0; i < 10; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 250, 60, 18, 1, 2, "m1", t0 + 200 + i, keepRaw: i % 2 == 0);
        }

        // A small cell whose normal hits all fell outside the sample: they must still count.
        for (var i = 0; i < 4; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Dagger", 10, 40, 60, 3, 1, 2, "m1", t0 + 400 + i, keepRaw: false);
        }

        b.Add(EventTypes.HitRejected, "Dagger", 0, 250, 60, 18, 1, 2, "m1", t0 + 500);
        await Ingest(h, b);

        var profile = h.Queries.DesyncProfile("all", 24, 900);
        var overview = h.Queries.Overview("all", 24);
        Assert.Equal(115, overview.TotalHits);
        Assert.Equal(overview.TotalHits, profile.PingBands.Sum(band => band.Hits));
        Assert.Equal(overview.Rejected, profile.PingBands.Sum(band => band.Rejected));
        Assert.Equal(104, Assert.Single(profile.PingBands, band => band.Key == "0-60").Hits);
        Assert.Equal(11, Assert.Single(profile.Quadrants, q => q.Key == "both").Rejected);
    }

    [Fact]
    public async Task Desync_points_are_capped_per_type_so_neither_crowds_out_the_other()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        var b = new BatchBuilder("live", "sess00000001", ws, 900, 0, t0);
        for (var i = 0; i < 300; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 250, 60, 18, 1, 2, "m1", t0 + i);
        }

        for (var i = 0; i < 40; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 60, 5, 1, 2, "m1", t0 + 1000 + i);
        }

        await Ingest(h, b);

        var profile = h.Queries.DesyncProfile("all", 24, 50);
        Assert.Equal(340, profile.PointsTotal);
        Assert.Equal(40, profile.Points.Count(p => p[2] == 0));
        Assert.InRange(profile.Points.Count(p => p[2] == 1), 45, 50);
    }

    [Fact]
    public async Task Rejection_curve_and_grid_report_rates_only_where_there_is_enough_data()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        var b = new BatchBuilder("live", "sess00000001", ws, 900, 0, t0);
        for (var i = 0; i < 40; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Katana", 20, 50, 40, 5.5, 1, 2, "m1", t0 + i);
        }

        for (var i = 0; i < 10; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 50, 40, 5.5, 1, 2, "m1", t0 + 100 + i);
        }

        // Three hits far out: too few for a rate.
        for (var i = 0; i < 3; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 300, 40, 20, 1, 2, "m1", t0 + 200 + i);
        }

        await Ingest(h, b);
        var profile = h.Queries.DesyncProfile("all", 24, 900);

        var step = Assert.Single(profile.Curve, bin => bin.FromMs == 40);
        Assert.Equal(60, step.ToMs);
        Assert.Equal(50, step.Hits);
        Assert.Equal(0.2, step.Rate);
        Assert.InRange(step.Low!.Value, 0.10, 0.19);
        Assert.InRange(step.High!.Value, 0.21, 0.34);
        Assert.Null(Assert.Single(profile.Curve, bin => bin.FromMs == 300).Rate);

        var cell = Assert.Single(profile.Grid, g => g.PingMs == 40 && g.DistanceStuds == 5);
        Assert.Equal(0.2, cell.Rate);
        Assert.Null(Assert.Single(profile.Grid, g => g.PingMs == 300).Rate);
        Assert.Equal(20, profile.PingStepMs);
    }

    [Fact]
    public void Weighted_interval_shrinks_with_effective_sample_not_row_weight()
    {
        // 100 rows of weight 1 and 25 rows of weight 4 estimate the same 100 hits, but the second is thinner.
        var (rate, low, high) = TelemetryQueries.WeightedRate(100, 10, 100, 12);
        var (thinRate, thinLow, thinHigh) = TelemetryQueries.WeightedRate(100, 10, 25 * 16, 12);
        Assert.Equal(0.1, rate);
        Assert.Equal(0.1, thinRate);
        Assert.True(thinHigh - thinLow > high - low);
        Assert.Equal((null, null, null), TelemetryQueries.WeightedRate(30, 3, 30 * 30, 12));
    }

    [Fact]
    public async Task Weapon_versions_split_stats_by_the_place_version_each_server_ran()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var earlier = ws - 7200;

        async Task Server(string sid, long window, long version, int confirmed, int swings, int parried)
        {
            var t0 = window * 1000;
            var b = new BatchBuilder("live", sid, window, 900, 0, t0, placeVersion: version);
            for (var i = 0; i < confirmed; i++)
            {
                b.Add(EventTypes.HitConfirmed, "Scythe", 30, 40, 60, 5, 1, 2, "m1", t0 + i);
            }

            for (var i = 0; i < swings; i++)
            {
                b.Add(EventTypes.HitAttempt, "Scythe", 0, 40, 60, -1, 1, 2, "m1", t0 + 100 + i);
            }

            for (var i = 0; i < parried; i++)
            {
                b.Add(EventTypes.ParrySuccess, "Scythe", 0, 40, 60, 4, 1, 2, "m1", t0 + 200 + i);
            }

            await Ingest(h, b);
        }

        // Attempts are swings + hits (parries are counted against the attempts, as in the weapons view).
        await Server("sessold00001", earlier, 144, confirmed: 30, swings: 10, parried: 5);
        await Server("sessnew00001", ws, 145, confirmed: 45, swings: 5, parried: 0);
        await Server("sessstudio01", ws, 0, confirmed: 9, swings: 0, parried: 0);

        var result = h.Queries.WeaponVersions("all", 24);
        Assert.Equal([144L, 145L], result.Versions.Select(v => v.PlaceVersion));
        Assert.All(result.Versions, v => Assert.Equal(1, v.Servers));
        Assert.Equal(40, result.Versions[0].Attempts);

        var before = Assert.Single(result.Weapons, w => w.PlaceVersion == 144);
        var after = Assert.Single(result.Weapons, w => w.PlaceVersion == 145);
        Assert.Equal(0.75, before.HitRate);
        Assert.Equal(0.125, before.ParrySufferedRate);
        Assert.Equal(0.9, after.HitRate);
        Assert.Equal(0.0, after.ParrySufferedRate);
        Assert.DoesNotContain(result.Weapons, w => w.PlaceVersion == 0);
    }

    [Fact]
    public async Task Reject_reasons_parry_timing_thresholds_and_event_context_work_end_to_end()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        var b = new BatchBuilder("live", "sess00000099", ws, 900, 0, t0);
        b.Add(EventTypes.HitAttempt, "Katana", 0, 50, -1, -1, 1, 0, "duel-1", t0 + 1000);
        b.Add(EventTypes.ParryFail, "Katana", 0, 50, 90, 6, 1, 2, "duel-1", t0 + 1400, true, """{"timingOffsetMs":45}""");
        b.Add(EventTypes.HitRejected, "Katana", 0, 140, 90, 12, 1, 2, "duel-1", t0 + 1700, true, """{"reason":"out_of_range"}""");
        b.Add(EventTypes.HitRejected, "Katana", 0, 220, 90, 8, 1, 2, "duel-1", t0 + 2100, true, """{"reason":"ping_window"}""");
        b.Add(EventTypes.ParrySuccess, "Katana", 0, 50, 60, 5, 2, 1, "duel-1", t0 + 2600, true, """{"timingOffsetMs":-10}""");
        // Unrelated pair in same match and far-away event in time
        b.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 40, 4, 3, 4, "duel-1", t0 + 1800);
        b.Add(EventTypes.HitConfirmed, "Katana", 20, 40, 40, 4, 1, 2, "duel-1", t0 + 20_000);
        await Ingest(h, b);

        // Custom thresholds: ping 120 ms, distance 10 studs
        h.Settings.AnomalyOverride = new(120, 10);

        var profile = h.Queries.DesyncProfile("all", 24, 900);
        Assert.Equal(120, profile.MaxPingMs);
        Assert.Equal(10, profile.MaxDistanceStuds);
        Assert.Equal(2, profile.RejectReasons.Count);
        Assert.Contains(profile.RejectReasons, r => r.Reason == "out_of_range" && r.Count == 1);
        Assert.Contains(profile.RejectReasons, r => r.Reason == "ping_window" && r.Count == 1);

        Assert.Equal(2, profile.ParryTiming.Total);
        Assert.Equal(0, profile.ParryTiming.EarlyFail);
        Assert.Equal(1, profile.ParryTiming.LateFail);
        Assert.Equal(45, profile.ParryTiming.MedianFailOffsetMs);

        // With 120ms/10st thresholds, the 140ms / 12st rejected hit sits in "both"
        Assert.Equal(1, Assert.Single(profile.Quadrants, q => q.Key == "both").Rejected);

        // Filter by reason
        var byReason = h.Queries.Events(new EventFilter("all", 24, EventTypes.HitRejected, null, null, null, false, 50, "out_of_range"));
        var target = Assert.Single(byReason.Items);
        Assert.Equal("out_of_range", target.RejectReason);

        // Fight timeline context around the rejected hit: includes P1/P2 events within ±5s, excludes P3/P4 and t0+20s
        var ctx = h.Queries.EventContext(target.Id, 5000);
        Assert.NotNull(ctx);
        Assert.Equal(target.Id, ctx!.FocusEventId);
        Assert.Equal(5, ctx.Events.Count);
        Assert.Equal("HIT_ATTEMPT", ctx.Events[0].EventType);
        Assert.Equal("PARRY_SUCCESS", ctx.Events[^1].EventType);
    }

    [Fact]
    public async Task Event_context_stays_on_the_focus_events_server()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        // Two servers reuse the same custom match id and the same per-server player indices (P1, P2).
        var a = new BatchBuilder("live", "sessAAAAAAAA", ws, 900, 0, t0);
        a.Add(EventTypes.ParryFail, "Katana", 0, 80, 90, 6, 1, 2, "round-3", t0 + 1000, true, """{"timingOffsetMs":40}""");
        a.Add(EventTypes.HitRejected, "Katana", 0, 210, 90, 7, 1, 2, "round-3", t0 + 1500, true, """{"reason":"ping_window"}""");
        await Ingest(h, a);

        var b = new BatchBuilder("live", "sessBBBBBBBB", ws, 900, 0, t0);
        b.Add(EventTypes.HitConfirmed, "Spear", 20, 60, 70, 5, 1, 2, "round-3", t0 + 1200);
        b.Add(EventTypes.ParrySuccess, "Spear", 0, 60, 70, 5, 2, 1, "round-3", t0 + 1300, true, """{"timingOffsetMs":-5}""");
        await Ingest(h, b);

        var focus = Assert.Single(h.Queries.Events(new EventFilter("all", 24, EventTypes.HitRejected, null, null, null, false, 50)).Items);
        var ctx = h.Queries.EventContext(focus.Id, 5000);

        Assert.NotNull(ctx);
        Assert.Equal(2, ctx!.Events.Count);
        Assert.All(ctx.Events, e => Assert.Equal("Katana", e.WeaponName));
    }

    [Fact]
    public async Task Desync_profile_filters_by_weapon_and_delete_studio_preserves_live()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        var live = new BatchBuilder("live", "sess0000live", ws, 900, 0, t0);
        live.Add(EventTypes.HitRejected, "Spear", 0, 80, 70, 20, 1, 2, "m1", t0 + 10, true, """{"reason":"out_of_range"}""");
        live.Add(EventTypes.ParryFail, "Spear", 0, 80, 70, 8, 1, 2, "m1", t0 + 20, true, """{"timingOffsetMs":60}""");
        live.Add(EventTypes.HitRejected, "Katana", 0, 220, 70, 6, 1, 2, "m1", t0 + 30, true, """{"reason":"ping_window"}""");
        live.Add(EventTypes.ParryFail, "Katana", 0, 80, 70, 5, 1, 2, "m1", t0 + 40, true, """{"timingOffsetMs":-40}""");
        await Ingest(h, live);

        var studio = new BatchBuilder("studio", "sess00studio", ws, 900, 0, t0);
        studio.Add(EventTypes.HitConfirmed, "Dagger", 15, 20, 20, 4, 1, 2, "s1", t0 + 50);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(studio.ToJsonString()).Batch!, "bridge");

        Assert.True(h.Queries.Totals().HasStudio);

        var spearOnly = h.Queries.DesyncProfile("live", 24, 900, weapon: "Spear");
        Assert.Equal("out_of_range", Assert.Single(spearOnly.RejectReasons).Reason);
        Assert.Equal(1, spearOnly.ParryTiming.LateFail);
        Assert.Equal(0, spearOnly.ParryTiming.EarlyFail);

        var katanaOnly = h.Queries.DesyncProfile("live", 24, 900, weapon: "Katana");
        Assert.Equal("ping_window", Assert.Single(katanaOnly.RejectReasons).Reason);
        Assert.Equal(1, katanaOnly.ParryTiming.EarlyFail);
        Assert.Equal(0, katanaOnly.ParryTiming.LateFail);

        await h.Ingestor.DeleteStudioAsync();
        Assert.False(h.Queries.Totals().HasStudio);
        Assert.Equal(4, h.Queries.Totals().Events);
    }

    [Fact]
    public async Task Retention_prunes_old_raw_events_without_breaking_version_aggregates()
    {
        using var h = new Harness(configure: false);
        h.Settings.RetentionDays = 7;
        // 10 days ago: beyond raw retention (7d) but well within aggregate retention (400d).
        var oldWs = (h.NowS - (10 * 86_400)) / 900 * 900;
        var b = new BatchBuilder("live", "sess00000old", oldWs, 900, 0, oldWs * 1000, placeVersion: 99);
        b.Add(EventTypes.HitConfirmed, "Katana", 25, 40, 50, 5, 1, 2, "m-old", oldWs * 1000);
        await Ingest(h, b);

        var retention = new CombatTelemetry.Storage.RetentionService(
            h.Db,
            h.Settings,
            h.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CombatTelemetry.Storage.RetentionService>.Instance);
        var removed = await retention.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.Equal(0, h.Queries.Totals().Events);
        // Batches row was preserved so WeaponVersions join still returns v99.
        var versions = h.Queries.WeaponVersions("live", 336);
        Assert.Equal(99, Assert.Single(versions.Versions).PlaceVersion);
    }

    [Fact]
    public async Task Custom_limits_in_batch_keep_weighted_estimate_unbiased_unlike_missing_lim()
    {
        // A game running CT.Init({ AnomalyPingMs = 250, AnomalyDistanceStuds = 20, NormalEventSampleRate = 0.25 }):
        // hits at 210 ms are normal for the SDK and sampled at 25%, while hits at 280 ms are anomalous and always kept.
        async Task<DesyncProfileDto> RunScenario(AnomalyLimits? reportedLimits)
        {
            using var h = new Harness(configure: false);
            var ws = h.NowS - (h.NowS % 900);
            var t0 = ws * 1000;
            var b = new BatchBuilder("live", "sess000bias1", ws, 900, 0, t0, sample: 0.25, limits: reportedLimits);
            // 100 normal confirmed hits at 60 ms (25 kept)
            for (var i = 0; i < 100; i++)
            {
                b.Add(EventTypes.HitConfirmed, "Katana", 20, 60, 50, 5, 1, 2, "m1", t0 + i, keepRaw: i % 4 == 0);
            }

            // 100 confirmed hits at 210 ms — sampled at 25% by the SDK because 210 <= 250
            for (var i = 0; i < 100; i++)
            {
                b.Add(EventTypes.HitConfirmed, "Katana", 20, 210, 50, 5, 1, 2, "m1", t0 + 200 + i, keepRaw: i % 4 == 0);
            }

            // 10 rejected hits at 210 ms (always kept)
            for (var i = 0; i < 10; i++)
            {
                b.Add(EventTypes.HitRejected, "Katana", 0, 210, 50, 5, 1, 2, "m1", t0 + 400 + i, keepRaw: true);
            }

            await Ingest(h, b);
            return h.Queries.DesyncProfile("live", 24, 900);
        }

        var withLim = await RunScenario(new AnomalyLimits(250, 20));
        Assert.Equal(250, withLim.MaxPingMs);
        Assert.Equal(20, withLim.MaxDistanceStuds);
        Assert.Equal("live", withLim.LimitsOrigin);
        // Under 250 ms limits, 210 ms sits in band 167-250; exact count is 100 confirmed + 10 rejected = 110.
        var midBand = Assert.Single(withLim.PingBands, band => band.MinMs < 210 && (band.MaxMs ?? int.MaxValue) >= 210);
        Assert.Equal(110, midBand.Hits);
        Assert.Equal(10, midBand.Rejected);
        Assert.Equal(Math.Round(10.0 / 110.0, 4), midBand.RejectionRate);

        // Same sampled data without "lim": app treats 210 ms as anomalous (weight 1) → ~35 hits instead of 110.
        var withoutLim = await RunScenario(null);
        Assert.Equal(180, withoutLim.MaxPingMs);
        var biasedBand = Assert.Single(withoutLim.PingBands, band => band.MinMs < 210 && (band.MaxMs ?? int.MaxValue) >= 210);
        Assert.Equal(35, biasedBand.Hits);
        Assert.True(biasedBand.RejectionRate > 0.25);
    }

    [Fact]
    public async Task Effective_anomaly_limits_follow_precedence_and_auto_clears_override()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        // 1. Nothing reported yet → default
        var def = h.Settings.EffectiveAnomalyLimits("all");
        Assert.Equal(AnomalyLimits.Default, def.Limits);
        Assert.Equal("default", def.Origin);

        // 2. Studio batch reports 220 / 18; a later Studio playtest in the same window updates it to 240 / 19
        var studio = new BatchBuilder("studio", "sess0studio2", ws, 900, 0, t0, limits: new AnomalyLimits(220, 18));
        studio.Add(EventTypes.HitConfirmed, "Katana", 20, 50, 50, 5, 1, 2, "m1", t0);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(studio.ToJsonString()).Batch!, "bridge");

        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var studio2 = new BatchBuilder("studio", "sess0studio3", ws, 900, 0, t0, limits: new AnomalyLimits(240, 19));
        studio2.Add(EventTypes.HitConfirmed, "Katana", 20, 50, 50, 5, 1, 2, "m1", t0 + 5000);
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(studio2.ToJsonString()).Batch!, "bridge");

        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(new AnomalyLimits(240, 19), "studio"), h.Settings.EffectiveAnomalyLimits("all"));
        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(new AnomalyLimits(240, 19), "studio"), h.Settings.EffectiveAnomalyLimits("studio"));
        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(AnomalyLimits.Default, "default"), h.Settings.EffectiveAnomalyLimits("demo"));

        // 3. Live batch reports 260 / 22 → live wins for all/live, studio still wins when viewing studio
        var live = new BatchBuilder("live", "sess000live2", ws, 900, 0, t0, limits: new AnomalyLimits(260, 22));
        live.Add(EventTypes.HitConfirmed, "Katana", 20, 50, 50, 5, 1, 2, "m1", t0);
        await Ingest(h, live);

        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(new AnomalyLimits(260, 22), "live"), h.Settings.EffectiveAnomalyLimits("all"));
        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(new AnomalyLimits(260, 22), "live"), h.Settings.EffectiveAnomalyLimits("live"));
        Assert.Equal(new CombatTelemetry.Storage.EffectiveAnomalyLimits(new AnomalyLimits(240, 19), "studio"), h.Settings.EffectiveAnomalyLimits("studio"));

        // 4. SettingsService manual override wins everywhere, fills missing field from effective, clamps, and exposes ReportedLimits
        var client = new CombatTelemetry.OpenCloud.OpenCloudClient(
            new HttpClient(h.Cloud) { BaseAddress = new Uri(CombatTelemetry.OpenCloud.OpenCloudClient.BaseUrl) },
            new CombatTelemetry.OpenCloud.OpsLimiter(h.Clock, 100_000));
        var drainerService = new CombatTelemetry.Draining.DrainerService(
            h.Drainer,
            h.Status,
            h.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CombatTelemetry.Draining.DrainerService>.Instance);
        var svc = new CombatTelemetry.Api.SettingsService(
            h.Settings,
            h.Vault,
            client,
            drainerService,
            new CombatTelemetry.Infrastructure.AppOptions { Port = 7878, DataDir = h.Dir });

        await svc.UpdateAsync(new CombatTelemetry.Api.SettingsUpdate(null, null, null, null, null, AnomalyPingMs: 300), CancellationToken.None);
        var dto = svc.Get();
        Assert.Equal(300, dto.AnomalyPingMs);
        Assert.Equal(22, dto.AnomalyDistanceStuds); // completed from effective (live)
        Assert.Equal("manual", dto.AnomalyLimitsOrigin);
        Assert.NotNull(dto.ReportedLimits);
        Assert.Equal(260, dto.ReportedLimits!.PingMs);
        Assert.Equal("live", dto.ReportedLimits.Source);
        Assert.Equal("manual", h.Settings.EffectiveAnomalyLimits("studio").Origin);

        // 5. AnomalyLimitsAuto = true clears the override back to reported
        await svc.UpdateAsync(new CombatTelemetry.Api.SettingsUpdate(null, null, null, null, null, AnomalyLimitsAuto: true), CancellationToken.None);
        dto = svc.Get();
        Assert.Equal(260, dto.AnomalyPingMs);
        Assert.Equal(22, dto.AnomalyDistanceStuds);
        Assert.Equal("live", dto.AnomalyLimitsOrigin);
    }

    [Fact]
    public async Task Reject_reasons_share_uses_full_window_total_and_adds_other_row_past_twelve()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;
        var b = new BatchBuilder("live", "sess0reasons", ws, 900, 0, t0);

        // 14 distinct reasons: top 12 have 2 hits each (24), bottom 2 have 1 hit each (2) → total 26.
        for (var i = 1; i <= 12; i++)
        {
            var reason = $"r{i:D2}";
            b.Add(EventTypes.HitRejected, "Katana", 0, 200, 50, 10, 1, 2, "m1", t0 + (i * 10), true, $$"""{"reason":"{{reason}}"}""");
            b.Add(EventTypes.HitRejected, "Katana", 0, 200, 50, 10, 1, 2, "m1", t0 + (i * 10) + 1, true, $$"""{"reason":"{{reason}}"}""");
        }

        b.Add(EventTypes.HitRejected, "Katana", 0, 200, 50, 10, 1, 2, "m1", t0 + 500, true, """{"reason":"tail_a"}""");
        b.Add(EventTypes.HitRejected, "Katana", 0, 200, 50, 10, 1, 2, "m1", t0 + 501, true, """{"reason":"tail_b"}""");
        await Ingest(h, b);

        var profile = h.Queries.DesyncProfile("live", 24, 900);
        Assert.Equal(13, profile.RejectReasons.Count);
        Assert.Equal(26, profile.RejectReasons.Sum(r => r.Count));
        Assert.Equal(Math.Round(2.0 / 26.0, 4), profile.RejectReasons[0].Share);
        Assert.False(profile.RejectReasons[0].IsOther);

        var other = profile.RejectReasons[^1];
        Assert.True(other.IsOther);
        Assert.Equal("other", other.Reason);
        Assert.Equal(2, other.Count);
        Assert.Equal(Math.Round(2.0 / 26.0, 4), other.Share);
    }

    [Fact]
    public async Task Anomalies_only_filter_matches_display_limits_across_mixed_batches()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;

        // Batch 1 (180/15): 60 ms normal (anomalous=0), 195 ms anomalous (anomalous=1)
        var b1 = new BatchBuilder("live", "sess0mixed01", ws - 900, 900, 0, (ws - 900) * 1000, limits: new AnomalyLimits(180, 15));
        b1.Add(EventTypes.HitConfirmed, "Katana", 20, 60, 50, 5, 1, 2, "m1", (ws - 900) * 1000);
        b1.Add(EventTypes.HitConfirmed, "Katana", 20, 195, 50, 5, 1, 2, "m1", ((ws - 900) * 1000) + 1);
        await Ingest(h, b1);

        // Batch 2 (250/20): 210 ms normal under 250 (stored with anomalous=0!), 280 ms anomalous (anomalous=1)
        var b2 = new BatchBuilder("live", "sess0mixed02", ws, 900, 0, t0, limits: new AnomalyLimits(250, 20));
        b2.Add(EventTypes.HitConfirmed, "Katana", 20, 210, 50, 5, 1, 2, "m1", t0);
        b2.Add(EventTypes.HitConfirmed, "Katana", 20, 280, 50, 5, 1, 2, "m1", t0 + 1);
        await Ingest(h, b2);

        // Default auto display follows latest live (250/20 >= MAX(180, 250)): only 280 ms is anomalous.
        var auto = h.Queries.Events(new EventFilter("live", 24, null, null, null, null, true, 50));
        Assert.Equal(280, Assert.Single(auto.Items).AttackerPingMs);

        // Manual override 180/15 (< MAX(180, 250)): MUST return 195 ms, 210 ms (even though stored anomalous=0!), and 280 ms.
        h.Settings.AnomalyOverride = new AnomalyLimits(180, 15);
        var strict = h.Queries.Events(new EventFilter("live", 24, null, null, null, null, true, 50));
        Assert.Equal(3, strict.Total);
        Assert.Equal([280, 210, 195], strict.Items.Select(e => e.AttackerPingMs!.Value).ToArray());

        // Manual override 260/20 (>= MAX(180, 250)): only 280 ms.
        h.Settings.AnomalyOverride = new AnomalyLimits(260, 20);
        var loose = h.Queries.Events(new EventFilter("live", 24, null, null, null, null, true, 50));
        Assert.Equal(280, Assert.Single(loose.Items).AttackerPingMs);
    }

    [Fact]
    public async Task Snapshots_create_export_import_and_delete_roundtrip()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;
        var b = new BatchBuilder("studio", "sess0snap001", ws, 900, 0, t0);
        b.Add(EventTypes.HitConfirmed, "Katana", 25, 50, 60, 5, 1, 2, "m1", t0);
        b.Add(EventTypes.HitRejected, "Katana", 0, 220, 60, 18, 1, 2, "m1", t0 + 100, true, """{"reason":"out_of_range"}""");
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(b.ToJsonString()).Batch!, "bridge");

        var created = h.Snapshots.Create("Before BetterReplication", "Baseline Studio playtest", "studio", 24, h.Queries);
        Assert.Equal("Before BetterReplication", created.Name);
        Assert.Equal(2, created.Data.Overview.TotalHits);
        Assert.Empty(created.Data.Profile.Points); // scatter points stripped to keep snapshots compact
        Assert.Single(created.Data.Weapons);

        var exported = h.Snapshots.Export(created.Id);
        Assert.NotNull(exported);
        Assert.Equal(CombatTelemetry.Storage.SnapshotStore.SchemaVersion, exported!.V);

        // Import into a second fresh Harness (simulating a teammate importing the shared JSON)
        using var teammate = new Harness(configure: false);
        var json = System.Text.Json.JsonSerializer.Serialize(exported, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var imported = teammate.Snapshots.Import(doc.RootElement);
        Assert.Equal("Before BetterReplication", imported.Name);
        Assert.Equal(2, imported.Data.Overview.TotalHits);
        Assert.Single(teammate.Snapshots.List());

        // Reject unsupported schema version
        using var badDoc = System.Text.Json.JsonDocument.Parse("""{"v":99,"name":"bad"}""");
        Assert.Throws<ArgumentException>(() => teammate.Snapshots.Import(badDoc.RootElement));

        Assert.True(h.Snapshots.Delete(created.Id));
        Assert.Empty(h.Snapshots.List());
    }

    [Fact]
    public async Task Csv_exporters_escape_metadata_and_format_weapon_rows()
    {
        using var h = new Harness(configure: false);
        var ws = h.NowS - (h.NowS % 900);
        var t0 = ws * 1000;
        var b = new BatchBuilder("live", "sess0csv0001", ws, 900, 0, t0);
        b.Add(EventTypes.HitRejected, "Katana", 0, 210, 60, 17.5, 1, 2, "m1", t0, true, """{"reason":"out_of_range","hitbox":"Head"}""");
        b.Add(EventTypes.HitConfirmed, "Katana", 25, 50, 60, 5.2, 1, 2, "m1", t0 + 100);
        await Ingest(h, b);

        var events = h.Queries.Events(new EventFilter("live", 24, null, null, null, null, false, 100)).Items;
        var eventsCsv = CombatTelemetry.Api.Endpoints.FormatEventsCsv(events);
        Assert.Contains("id,time,source,match_id,event_type", eventsCsv);
        Assert.Contains("\"{\"\"reason\"\":\"\"out_of_range\"\",\"\"hitbox\"\":\"\"Head\"\"}\"", eventsCsv);

        var weapons = h.Queries.Weapons("live", 24);
        var weaponsCsv = CombatTelemetry.Api.Endpoints.FormatWeaponsCsv(weapons);
        Assert.Contains("weapon_name,attempts,swings,confirmed,rejected", weaponsCsv);
        Assert.Contains("Katana,2,0,1,1", weaponsCsv);
    }
}
