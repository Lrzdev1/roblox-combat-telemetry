using CombatTelemetry.Ingestion;
using CombatTelemetry.OpenCloud;
using CombatTelemetry.Storage;
using Microsoft.Data.Sqlite;

namespace CombatTelemetry.Draining;

public sealed record ProfileSummary(
    string Id,
    string Name,
    bool IsDefault,
    bool Active,
    long? UniverseId,
    bool Configured,
    string? DrainerState,
    string? ErrorKind,
    string? LastError,
    DateTime? LastSuccessUtc);

/// <summary>
/// Profiles: one per game or environment. The dashboard shows one (the active one, served by the app's own
/// database and drainer); every other configured profile keeps draining in the background, so its game servers
/// never fall back to counters-only mode just because nobody is looking at it.
/// </summary>
public sealed class ProfileService(
    ProfileStore store,
    DrainGate gate,
    Database mainDb,
    SettingsStore mainSettings,
    KeyVault mainVault,
    DrainerStatus mainStatus,
    Ingestor mainIngestor,
    OpenCloudClient client,
    TimeProvider time,
    ILoggerFactory loggers)
{
    private static readonly TimeSpan BackgroundDrainEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BackgroundRetryAfterFailure = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackgroundRetentionEvery = TimeSpan.FromHours(1);

    private readonly object _sync = new();
    private readonly Dictionary<string, Background> _background = [];

    public ProfileInfo Active => store.Find(store.ActiveId)!;

    public IReadOnlyList<ProfileSummary> List()
    {
        var activeId = store.ActiveId;
        var result = new List<ProfileSummary>();
        foreach (var profile in store.List())
        {
            if (profile.Id == activeId)
            {
                var snap = mainStatus.Snapshot();
                result.Add(Summarize(profile, true, mainSettings.UniverseId, mainVault.HasKey, snap));
                continue;
            }

            var bg = GetBackground(profile.Id);
            result.Add(bg is null
                ? new ProfileSummary(profile.Id, profile.Name, profile.Id == ProfileStore.DefaultId, false, null, false, null, null, null, null)
                : Summarize(profile, false, bg.Settings.UniverseId, bg.Vault.HasKey, bg.Status.Snapshot()));
        }

        return result;
    }

    public ProfileInfo Create(string name) => store.Create(name);

    public ProfileInfo Rename(string id, string name) => store.Rename(id, name);

    public async Task ActivateAsync(string idOrName, CancellationToken ct)
    {
        var profile = store.Find(idOrName) ?? throw new ProfileException("Profile not found.");
        if (profile.Id == store.ActiveId)
        {
            return;
        }

        using var turn = await gate.BeginExclusiveAsync(ct);
        var previous = store.ActiveId;
        store.SetActive(profile.Id);
        DropBackground(profile.Id);
        try
        {
            mainDb.SwitchTo(store.DatabasePathOf(profile.Id));
            mainDb.Migrate();
        }
        catch
        {
            store.SetActive(previous);
            mainDb.SwitchTo(store.DatabasePathOf(previous));
            throw;
        }

        mainStatus.Reset();
        mainIngestor.ResetBridgeStats();
    }

    /// <summary>Deletes a profile and all its data. The active profile and the default one cannot be deleted.</summary>
    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        using var turn = await gate.BeginExclusiveAsync(ct);
        DropBackground(id);
        store.Delete(id);
    }

    /// <summary>One drain cycle for each configured profile that is not on screen. Runs inside a cycle turn.</summary>
    public async Task RunBackgroundAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var profile in store.List())
        {
            ct.ThrowIfCancellationRequested();
            if (profile.Id == store.ActiveId || GetBackground(profile.Id) is not { } bg)
            {
                continue;
            }

            if (now >= bg.NextDrain)
            {
                bg.NextDrain = now + await DrainOneAsync(bg, ct);
            }

            if (now >= bg.NextRetention)
            {
                bg.NextRetention = now + BackgroundRetentionEvery;
                try
                {
                    await bg.Retention.RunOnceAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    bg.Log.LogWarning(ex, "Retention cleanup failed for profile {Profile}.", profile.Name);
                }
            }
        }
    }

    private async Task<TimeSpan> DrainOneAsync(Background bg, CancellationToken ct)
    {
        try
        {
            var result = await bg.Drainer.RunCycleAsync(ct);
            return result.OutOfTime ? TimeSpan.FromSeconds(10) : BackgroundDrainEvery;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OpenCloudException ex) when (ex.IsAuth)
        {
            bg.Status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Auth);
        }
        catch (OpenCloudException ex)
        {
            bg.Status.Set(DrainerStates.Backoff, ex.Message, DrainerErrorKinds.Transient);
            return ex.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : BackgroundRetryAfterFailure;
        }
        catch (Exception ex)
        {
            bg.Status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Unexpected);
            bg.Log.LogError(ex, "Background drain failed.");
        }

        return BackgroundRetryAfterFailure;
    }

    private static ProfileSummary Summarize(ProfileInfo profile, bool active, long? universeId, bool hasKey, DrainerSnapshot snap) =>
        new(
            profile.Id,
            profile.Name,
            profile.Id == ProfileStore.DefaultId,
            active,
            universeId,
            universeId is not null && hasKey,
            snap.State,
            snap.ErrorKind,
            snap.LastError,
            snap.LastSuccessUtc?.UtcDateTime);

    /// <summary>The services of a profile that is not the active one; null while it has no database yet.</summary>
    private Background? GetBackground(string id)
    {
        lock (_sync)
        {
            if (_background.TryGetValue(id, out var existing))
            {
                return existing;
            }

            if (!File.Exists(store.DatabasePathOf(id)))
            {
                return null;
            }

            var db = new Database(store.DatabasePathOf(id));
            db.Migrate();
            var settings = new SettingsStore(db);
            var vault = new KeyVault(settings, () => store.DirectoryOf(id));
            var status = new DrainerStatus();
            var ingestor = new Ingestor(db, time);
            var created = new Background(
                settings,
                vault,
                status,
                new Drainer(client, ingestor, settings, vault, status, time, loggers.CreateLogger<Drainer>()),
                new RetentionService(db, settings, time, loggers.CreateLogger<RetentionService>()),
                loggers.CreateLogger("Profile"));
            _background[id] = created;
            return created;
        }
    }

    private void DropBackground(string id)
    {
        lock (_sync)
        {
            _background.Remove(id);
        }

        SqliteConnection.ClearAllPools();
    }

    private sealed class Background(
        SettingsStore settings,
        KeyVault vault,
        DrainerStatus status,
        Drainer drainer,
        RetentionService retention,
        ILogger log)
    {
        public SettingsStore Settings { get; } = settings;
        public KeyVault Vault { get; } = vault;
        public DrainerStatus Status { get; } = status;
        public Drainer Drainer { get; } = drainer;
        public RetentionService Retention { get; } = retention;
        public ILogger Log { get; } = log;
        public DateTimeOffset NextDrain { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset NextRetention { get; set; } = DateTimeOffset.MinValue;
    }
}
