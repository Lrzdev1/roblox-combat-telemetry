using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json.Nodes;
using CombatTelemetry.Draining;
using CombatTelemetry.OpenCloud;

namespace CombatTelemetry.Tests;

public class DrainerTests
{
    [Fact]
    public async Task Not_configured_does_nothing()
    {
        using var h = new Harness(configure: false);
        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);
        Assert.Equal(CycleOutcome.NotConfigured, result.Outcome);
        Assert.Empty(h.Cloud.Log);
    }

    [Fact]
    public async Task Drains_closed_batches_tails_open_studio_batches_and_takes_the_lease()
    {
        using var h = new Harness();
        var closedWs = (h.NowS - 3600) / 900 * 900;
        var closedScope = Harness.Scope("l-", closedWs);
        var closedKey = $"{closedWs}_aaaaaaaaaaaa_0";
        h.Cloud.Put(closedScope, closedKey, Harness.SdkValue(Harness.Batch("live", "aaaaaaaaaaaa", closedWs, 900, 0, confirmed: 4, rejected: 2)));

        var openWs = h.NowS / 300 * 300;
        var studioScope = Harness.Scope("s-", openWs);
        var studioKey = $"{openWs}_bbbbbbbbbbbb_0";
        h.Cloud.Put(studioScope, studioKey, Harness.SdkValue(Harness.Batch("studio", "bbbbbbbbbbbb", openWs, 300, 0, confirmed: 3)));

        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.Drained);
        Assert.Equal(1, result.OpenStudioKeys);
        Assert.False(h.Cloud.Has(closedScope, closedKey));      // drained → deleted
        Assert.True(h.Cloud.Has(studioScope, studioKey));       // still open → only read
        Assert.Equal(9, h.Queries.Totals().Events);             // 6 live + 3 studio (tail)
        Assert.Equal(6, h.Queries.Overview("live", 24).TotalHits);
        Assert.Equal(h.Settings.MachineId, h.Meta()!.Lease!.MachineId);

        // Studio window closes → next cycle drains it without duplicating events.
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Drainer.RunCycleAsync(CancellationToken.None);
        Assert.False(h.Cloud.Has(studioScope, studioKey));
        Assert.Equal(9, h.Queries.Totals().Events);
        Assert.Equal(3, h.Queries.Overview("studio", 24).Confirmed);
    }

    [Fact]
    public async Task Lower_parts_are_closed_as_soon_as_a_higher_part_exists()
    {
        using var h = new Harness();
        var ws = h.NowS / 900 * 900;
        var scope = Harness.Scope("l-", ws);
        h.Cloud.Put(scope, $"{ws}_cccccccccccc_0", Harness.SdkValue(Harness.Batch("live", "cccccccccccc", ws, 900, 0, confirmed: 2)));
        h.Cloud.Put(scope, $"{ws}_cccccccccccc_1", Harness.SdkValue(Harness.Batch("live", "cccccccccccc", ws, 900, 1, confirmed: 1)));

        await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.False(h.Cloud.Has(scope, $"{ws}_cccccccccccc_0"));
        Assert.True(h.Cloud.Has(scope, $"{ws}_cccccccccccc_1"));
    }

    [Fact]
    public async Task Respects_a_lease_held_by_another_pc()
    {
        using var h = new Harness();
        var meta = MetaDocument.CreateDefault(h.NowS);
        meta.Lease = new MetaLease { MachineId = "other-pc", ExpiresUtc = h.NowS + 600 };
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, meta.ToJsonNode());
        var ws = (h.NowS - 7200) / 900 * 900;
        h.Cloud.Put(Harness.Scope("l-", ws), $"{ws}_dddddddddddd_0", Harness.SdkValue(Harness.Batch("live", "dddddddddddd", ws, 900, 0, 1)));

        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.LeaseHeldElsewhere, result.Outcome);
        Assert.Equal(DrainerStates.LeaseHeldElsewhere, h.Status.Snapshot().State);
        Assert.Equal(0, h.Queries.Totals().Events);

        // Once the other lease expires, this PC takes over.
        h.Clock.Advance(TimeSpan.FromMinutes(11));
        result = await h.Drainer.RunCycleAsync(CancellationToken.None);
        Assert.Equal(CycleOutcome.Completed, result.Outcome);
        Assert.Equal(1, h.Queries.Totals().Events);
    }

    [Fact]
    public async Task Malformed_batches_are_quarantined_and_newer_schemas_are_left_in_roblox()
    {
        using var h = new Harness();
        var ws = (h.NowS - 3600) / 900 * 900;
        var scope = Harness.Scope("l-", ws);
        h.Cloud.Put(scope, $"{ws}_eeeeeeeeeeee_0", JsonValue.Create("{not json")!);
        h.Cloud.Put(scope, $"{ws}_ffffffffffff_0", JsonValue.Create("""{"v":2,"src":"live"}""")!);

        await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.False(h.Cloud.Has(scope, $"{ws}_eeeeeeeeeeee_0"));
        Assert.True(h.Cloud.Has(scope, $"{ws}_ffffffffffff_0"));
        Assert.Equal("degraded", h.Meta()!.Mode);
        Assert.Contains("newer schema", h.Status.Snapshot().LastError);
        using var c = h.Db.Open();
        Assert.Equal(1L, Convert.ToInt64(CombatTelemetry.Storage.Database.Scalar(c, "SELECT COUNT(*) FROM quarantine")));
    }

    [Fact]
    public async Task Cursor_advances_over_closed_empty_hours_and_pages_are_followed()
    {
        using var h = new Harness();
        var ws = (h.NowS - (3 * 3600)) / 900 * 900;
        var scope = Harness.Scope("l-", ws);
        for (var i = 0; i < 300; i++)
        {
            var sid = $"{i:x12}";
            h.Cloud.Put(scope, $"{ws}_{sid}_0", Harness.SdkValue(Harness.Batch("live", sid, ws, 900, 0, 1)));
        }

        // Start the walk before the data (first run derives the cursor from lastDrainUtc).
        var meta = MetaDocument.CreateDefault(h.NowS - (5 * 3600));
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, meta.ToJsonNode());

        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.Equal(300, result.Drained);
        Assert.Empty(h.Cloud.Scopes[scope]);
        var cursor = h.Settings.GetCursor("l-");
        Assert.NotNull(cursor);
        Assert.True(cursor >= ScopeNames.HourStart(ws));
    }

    [Fact]
    public async Task Auth_errors_surface_as_OpenCloudException()
    {
        using var h = new Harness();
        h.Cloud.ExpectedKey = "another-key";
        var ex = await Assert.ThrowsAsync<OpenCloudException>(() => h.Drainer.RunCycleAsync(CancellationToken.None));
        Assert.True(ex.IsAuth);
    }

    [Fact]
    public async Task Rate_limits_surface_as_transient_with_retry_after()
    {
        using var h = new Harness();
        h.Cloud.FailNextWith = 429;
        var ex = await Assert.ThrowsAsync<OpenCloudException>(() => h.Drainer.RunCycleAsync(CancellationToken.None));
        Assert.True(ex.IsTransient);
        Assert.False(ex.IsAuth);
    }
}

public class DrainerReviewFixTests
{
    [Fact]
    public async Task First_cycle_after_a_long_absence_refreshes_lastDrainUtc_right_away()
    {
        using var h = new Harness();
        // Servers are degraded because nobody drained for 80 h; there is no lease yet.
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, MetaDocument.CreateDefault(h.NowS - (80 * 3600)).ToJsonNode());

        await h.Drainer.RunCycleAsync(CancellationToken.None);

        // Taking the lease must not postpone the heartbeat that lets servers leave degraded mode.
        Assert.True(h.NowS - h.Meta()!.LastDrainUtc < 60, $"lastDrainUtc is {h.NowS - h.Meta()!.LastDrainUtc} s old");
    }

    [Fact]
    public async Task Taking_over_resumes_from_the_shared_cursor_and_skips_no_hours()
    {
        using var h = new Harness();
        // The previous PC drained through 30 h ago but recently reported lastDrainUtc = now.
        var oldHour = ScopeNames.HourStart(h.NowS - (20 * 3600));
        var meta = MetaDocument.CreateDefault(h.NowS);
        meta.Lease = new MetaLease { MachineId = "old-pc", ExpiresUtc = h.NowS - 60 };
        meta.Cursors = new Dictionary<string, long> { ["l-"] = ScopeNames.HourStart(h.NowS - (30 * 3600)) };
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, meta.ToJsonNode());
        h.Cloud.Put(Harness.Scope("l-", oldHour), $"{oldHour}_abababababab_0", Harness.SdkValue(Harness.Batch("live", "abababababab", oldHour, 900, 0, 2)));

        await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.Equal(2, h.Queries.Totals().Events);
        Assert.Equal(h.Settings.GetCursor("l-"), h.Meta()!.Cursors!["l-"]);
    }

    [Fact]
    public async Task A_batch_is_only_deleted_once_its_own_window_has_closed()
    {
        using var h = new Harness();
        var ws = ScopeNames.HourStart(h.NowS);
        var scope = Harness.Scope("l-", ws);
        var key = $"{ws}_cdcdcdcdcdcd_0";
        // The batch says wl = 3600 while _meta says 900 (e.g. the window setting just changed).
        h.Cloud.Put(scope, key, Harness.SdkValue(Harness.Batch("live", "cdcdcdcdcdcd", ws, 3600, 0, 3)));
        h.Clock.Advance(TimeSpan.FromMinutes(20));

        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.True(h.Cloud.Has(scope, key));
        Assert.Equal(0, result.Drained);
        Assert.Equal(3, h.Queries.Totals().Events); // read (ingested idempotently), not deleted
    }

    [Fact]
    public async Task Cycles_are_time_boxed_so_the_lease_never_expires_mid_cycle()
    {
        using var h = new Harness();
        var ws = (h.NowS - (3 * 3600)) / 900 * 900;
        var scope = Harness.Scope("l-", ws);
        for (var i = 0; i < 200; i++)
        {
            var sid = $"{i:x12}";
            h.Cloud.Put(scope, $"{ws}_{sid}_0", Harness.SdkValue(Harness.Batch("live", sid, ws, 900, 0, 1)));
        }

        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, MetaDocument.CreateDefault(h.NowS - (5 * 3600)).ToJsonNode());
        h.Cloud.OnRequest = _ => h.Clock.Advance(TimeSpan.FromSeconds(2)); // ~60 ops/min

        var first = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.True(first.OutOfTime);
        Assert.InRange(first.Drained, 1, 199);
        Assert.True(h.Meta()!.Lease!.ExpiresUtc > h.NowS + 300, "lease must outlive the cycle with margin");

        var total = first.Drained;
        for (var i = 0; i < 10 && total < 200; i++)
        {
            total += (await h.Drainer.RunCycleAsync(CancellationToken.None)).Drained;
        }

        Assert.Equal(200, total);
        Assert.Equal(200, h.Queries.Totals().Events);
    }

    [Fact]
    public async Task The_heartbeat_never_overwrites_a_lease_another_pc_took_mid_cycle()
    {
        using var h = new Harness();
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, MetaDocument.CreateDefault(h.NowS - 3600).ToJsonNode());
        var lists = 0;
        h.Cloud.OnRequest = req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/entries", StringComparison.Ordinal) && ++lists == 3)
            {
                var stolen = MetaDocument.CreateDefault(h.NowS);
                stolen.Lease = new MetaLease { MachineId = "other-pc", ExpiresUtc = h.NowS + 900 };
                h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, stolen.ToJsonNode());
            }
        };

        var result = await h.Drainer.RunCycleAsync(CancellationToken.None);

        Assert.Equal(CycleOutcome.LeaseHeldElsewhere, result.Outcome);
        Assert.Equal("other-pc", h.Meta()!.Lease!.MachineId);
    }
}

public class DrainerErrorKindTests
{
    [Fact]
    public void Error_kind_is_kept_with_the_error_and_cleared_by_a_successful_cycle()
    {
        var status = new DrainerStatus();
        status.Set(DrainerStates.Error, "API key rejected (401).", DrainerErrorKinds.Auth);

        var failed = status.Snapshot();
        Assert.Equal(DrainerErrorKinds.Auth, failed.ErrorKind);
        Assert.Equal("API key rejected (401).", failed.LastError);

        status.CycleStarted(DateTimeOffset.UnixEpoch);
        Assert.Equal(DrainerErrorKinds.Auth, status.Snapshot().ErrorKind); // still failing until a cycle succeeds

        status.CycleSucceeded(DateTimeOffset.UnixEpoch, pending: 0, warning: null);
        Assert.Null(status.Snapshot().ErrorKind);
        Assert.Null(status.Snapshot().LastError);
    }

    [Fact]
    public async Task Service_reports_a_rejected_key_as_an_auth_error()
    {
        using var h = new Harness();
        h.Cloud.ExpectedKey = "another-key"; // Open Cloud answers 401 to the saved key
        var service = new DrainerService(h.Drainer, h.Status, h.Clock, NullLogger<DrainerService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (h.Status.Snapshot().State != DrainerStates.Error && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        var snapshot = h.Status.Snapshot();
        Assert.Equal(DrainerStates.Error, snapshot.State);
        Assert.Equal(DrainerErrorKinds.Auth, snapshot.ErrorKind);
        Assert.Contains("401", snapshot.LastError);
    }

    [Fact]
    public async Task Service_reports_throttling_as_a_transient_backoff()
    {
        using var h = new Harness();
        h.Cloud.FailNextWith = 429;
        var service = new DrainerService(h.Drainer, h.Status, h.Clock, NullLogger<DrainerService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (h.Status.Snapshot().State != DrainerStates.Backoff && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        var snapshot = h.Status.Snapshot();
        Assert.Equal(DrainerStates.Backoff, snapshot.State);
        Assert.Equal(DrainerErrorKinds.Transient, snapshot.ErrorKind);
    }
}
