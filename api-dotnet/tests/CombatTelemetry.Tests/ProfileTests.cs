using CombatTelemetry.Draining;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Tests;

public class ProfileStoreTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "ct-profiles-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_fresh_install_has_only_the_default_profile_in_the_data_dir_itself()
    {
        var dir = TempDir();
        var store = new ProfileStore(dir, TimeProvider.System);

        var only = Assert.Single(store.List());
        Assert.Equal(ProfileStore.DefaultId, only.Id);
        Assert.Equal(ProfileStore.DefaultId, store.ActiveId);
        Assert.Equal(Path.Combine(dir, "telemetry.db"), store.DatabasePathOf(ProfileStore.DefaultId));
    }

    [Fact]
    public void Profiles_survive_a_restart_and_keep_the_active_one()
    {
        var dir = TempDir();
        var store = new ProfileStore(dir, TimeProvider.System);
        var staging = store.Create("Staging");
        store.SetActive(staging.Id);

        var reopened = new ProfileStore(dir, TimeProvider.System);

        Assert.Equal(staging.Id, reopened.ActiveId);
        Assert.Equal(["Default", "Staging"], reopened.List().Select(p => p.Name));
        Assert.Equal(Path.Combine(dir, "profiles", staging.Id, "telemetry.db"), reopened.DatabasePathOf(staging.Id));
    }

    [Fact]
    public void A_one_off_choice_is_not_remembered()
    {
        var dir = TempDir();
        var store = new ProfileStore(dir, TimeProvider.System);
        var staging = store.Create("Staging");

        store.SetActive(staging.Id, persist: false);

        Assert.Equal(staging.Id, store.ActiveId);
        Assert.Equal(ProfileStore.DefaultId, new ProfileStore(dir, TimeProvider.System).ActiveId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\tb")]
    public void Names_must_be_non_empty_and_printable(string name)
    {
        var store = new ProfileStore(TempDir(), TimeProvider.System);
        Assert.Throws<ProfileException>(() => store.Create(name));
    }

    [Fact]
    public void Names_are_unique_ignoring_case_and_can_be_looked_up_by_name_or_id()
    {
        var store = new ProfileStore(TempDir(), TimeProvider.System);
        var prod = store.Create("Production");

        Assert.Throws<ProfileException>(() => store.Create("production"));
        Assert.Throws<ProfileException>(() => store.Create(new string('x', ProfileStore.MaxNameLength + 1)));
        Assert.Equal(prod.Id, store.Find("PRODUCTION")!.Id);
        Assert.Equal(prod.Id, store.Find(prod.Id)!.Id);

        var renamed = store.Rename(prod.Id, "Prod");
        Assert.Equal("Prod", renamed.Name);
        Assert.Throws<ProfileException>(() => store.Rename(prod.Id, "Default"));
    }

    [Fact]
    public void Deleting_removes_the_folder_but_never_the_default_or_the_active_profile()
    {
        var dir = TempDir();
        var store = new ProfileStore(dir, TimeProvider.System);
        var staging = store.Create("Staging");
        File.WriteAllText(Path.Combine(store.DirectoryOf(staging.Id), "telemetry.db"), "x");

        Assert.Throws<ProfileException>(() => store.Delete(ProfileStore.DefaultId));
        store.SetActive(staging.Id);
        Assert.Throws<ProfileException>(() => store.Delete(staging.Id));

        store.SetActive(ProfileStore.DefaultId);
        store.Delete(staging.Id);

        Assert.False(Directory.Exists(store.DirectoryOf(staging.Id)));
        Assert.Single(store.List());
    }

    [Fact]
    public void A_corrupt_registry_falls_back_to_the_default_profile()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profiles.json"), "{not json");

        var store = new ProfileStore(dir, TimeProvider.System);

        Assert.Equal(ProfileStore.DefaultId, store.ActiveId);
        Assert.Single(store.List());
    }
}

public class ProfileServiceTests
{
    [Fact]
    public async Task Each_profile_has_its_own_data_and_switching_keeps_both()
    {
        using var h = new Harness();
        var ws = (h.NowS - 3600) / 900 * 900;
        await h.Ingestor.IngestAsync(BatchDecoder.Decode(Harness.Batch("live", "aaaaaaaaaaaa", ws, 900, 0, 4).ToJsonString()).Batch!, "test");
        Assert.Equal(4, h.Queries.Totals().Events);

        var staging = h.ProfileService.Create("Staging");
        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);

        Assert.Equal(0, h.Queries.Totals().Events);
        Assert.Null(h.Settings.UniverseId);
        Assert.False(h.Vault.HasKey);

        await h.ProfileService.ActivateAsync(ProfileStore.DefaultId, CancellationToken.None);

        Assert.Equal(4, h.Queries.Totals().Events);
        Assert.Equal(42, h.Settings.UniverseId);
        Assert.True(h.Vault.HasKey);
    }

    [Fact]
    public async Task Each_profile_keeps_its_own_api_key_file()
    {
        using var h = new Harness();
        var staging = h.ProfileService.Create("Staging");
        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        h.Settings.UniverseId = 99;
        h.Vault.Set("staging-key");

        await h.ProfileService.ActivateAsync(ProfileStore.DefaultId, CancellationToken.None);
        Assert.Equal("test-key", h.Vault.Get());

        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        Assert.Equal("staging-key", h.Vault.Get());
        Assert.Equal(99, h.Settings.UniverseId);
    }

    [Fact]
    public async Task Switching_resets_what_belongs_to_the_profile_on_screen()
    {
        using var h = new Harness();
        h.Status.Set(DrainerStates.Error, "API key rejected (401).", DrainerErrorKinds.Auth);
        var staging = h.ProfileService.Create("Staging");

        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);

        Assert.Equal(DrainerStates.NotConfigured, h.Status.Snapshot().State);
        Assert.Null(h.Status.Snapshot().LastError);
        Assert.Equal(staging.Id, h.ProfileService.Active.Id);
    }

    [Fact]
    public async Task A_profile_that_is_not_on_screen_keeps_draining_into_its_own_database()
    {
        using var h = new Harness();
        var staging = h.ProfileService.Create("Staging");
        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        h.Settings.UniverseId = 43;
        h.Vault.Set("test-key");
        await h.ProfileService.ActivateAsync(ProfileStore.DefaultId, CancellationToken.None);

        var ws = (h.NowS - 7200) / 900 * 900;
        h.Cloud.Put(Harness.Scope("l-", ws), $"{ws}_bbbbbbbbbbbb_0", Harness.SdkValue(Harness.Batch("live", "bbbbbbbbbbbb", ws, 900, 0, 3)));
        h.Cloud.Put(MetaDocument.Scope, MetaDocument.Key, MetaDocument.CreateDefault(h.NowS).ToJsonNode());

        using (var turn = await h.Gate.BeginCycleAsync(CancellationToken.None))
        {
            await h.ProfileService.RunBackgroundAsync(turn.Token);
        }

        Assert.Equal(0, h.Queries.Totals().Events); // the default profile on screen saw none of it
        var summary = Assert.Single(h.ProfileService.List(), p => p.Id == staging.Id);
        Assert.True(summary.Configured);
        Assert.NotNull(summary.LastSuccessUtc);

        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        Assert.Equal(3, h.Queries.Totals().Events);
    }

    [Fact]
    public async Task A_rejected_key_in_a_background_profile_shows_up_in_the_list()
    {
        using var h = new Harness();
        var staging = h.ProfileService.Create("Staging");
        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        h.Settings.UniverseId = 43;
        h.Vault.Set("not-the-key-the-fake-accepts");
        await h.ProfileService.ActivateAsync(ProfileStore.DefaultId, CancellationToken.None);

        using (var turn = await h.Gate.BeginCycleAsync(CancellationToken.None))
        {
            await h.ProfileService.RunBackgroundAsync(turn.Token);
        }

        var summary = Assert.Single(h.ProfileService.List(), p => p.Id == staging.Id);
        Assert.Equal(DrainerErrorKinds.Auth, summary.ErrorKind);
        Assert.Contains("401", summary.LastError);
    }

    [Fact]
    public async Task Deleting_a_profile_drops_its_data_and_refuses_the_active_one()
    {
        using var h = new Harness();
        var staging = h.ProfileService.Create("Staging");
        await h.ProfileService.ActivateAsync(staging.Id, CancellationToken.None);
        await Assert.ThrowsAsync<ProfileException>(() => h.ProfileService.DeleteAsync(staging.Id, CancellationToken.None));
        await h.ProfileService.ActivateAsync(ProfileStore.DefaultId, CancellationToken.None);

        await h.ProfileService.DeleteAsync(staging.Id, CancellationToken.None);

        Assert.False(Directory.Exists(h.Profiles.DirectoryOf(staging.Id)));
        Assert.DoesNotContain(h.ProfileService.List(), p => p.Id == staging.Id);
    }
}

public class DrainGateTests
{
    [Fact]
    public async Task An_exclusive_operation_cancels_the_running_cycle_and_waits_for_it()
    {
        var gate = new DrainGate();
        var cycle = await gate.BeginCycleAsync(CancellationToken.None);

        var exclusive = gate.BeginExclusiveAsync(CancellationToken.None);

        Assert.True(cycle.Token.IsCancellationRequested);
        Assert.False(exclusive.IsCompleted); // the cycle still holds its turn until it lets go
        cycle.Dispose();
        using var held = await exclusive.WaitAsync(TimeSpan.FromSeconds(5));

        var next = gate.BeginCycleAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(next.IsCompleted); // no cycle starts while the profile is being changed
        held.Dispose();
        using var second = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.Token.IsCancellationRequested);
    }
}
