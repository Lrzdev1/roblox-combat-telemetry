using System.Text.Json;

namespace CombatTelemetry.Storage;

public sealed record ProfileInfo(string Id, string Name, DateTimeOffset CreatedUtc);

public sealed class ProfileException(string message) : Exception(message);

/// <summary>
/// Registry of profiles (one per game or environment, e.g. staging and production). Each profile owns a folder
/// with its own SQLite database and API key. The default profile lives in the data dir itself, so installs from
/// before profiles existed keep working untouched; the others live in &lt;dataDir&gt;/profiles/&lt;id&gt;.
/// </summary>
public sealed class ProfileStore
{
    public const string DefaultId = "default";
    public const int MaxNameLength = 40;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _gate = new();
    private readonly string _dataDir;
    private readonly string _file;
    private readonly TimeProvider _time;
    private Registry _registry;

    public ProfileStore(string dataDir, TimeProvider time)
    {
        _dataDir = dataDir;
        _file = Path.Combine(dataDir, "profiles.json");
        _time = time;
        _registry = Load();
    }

    public string ActiveId
    {
        get
        {
            lock (_gate)
            {
                return _registry.Active;
            }
        }
    }

    public IReadOnlyList<ProfileInfo> List()
    {
        lock (_gate)
        {
            return [.. _registry.Profiles];
        }
    }

    public ProfileInfo? Find(string idOrName)
    {
        lock (_gate)
        {
            return _registry.Profiles.FirstOrDefault(p => p.Id == idOrName)
                ?? _registry.Profiles.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public string DirectoryOf(string id) =>
        id == DefaultId ? _dataDir : Path.Combine(_dataDir, "profiles", id);

    public string DatabasePathOf(string id) => Path.Combine(DirectoryOf(id), "telemetry.db");

    public ProfileInfo Create(string name)
    {
        lock (_gate)
        {
            var clean = ValidateName(name, exceptId: null);
            string id;
            do
            {
                id = Guid.NewGuid().ToString("N")[..8];
            }
            while (_registry.Profiles.Any(p => p.Id == id) || Directory.Exists(DirectoryOf(id)));

            var profile = new ProfileInfo(id, clean, _time.GetUtcNow());
            Directory.CreateDirectory(DirectoryOf(id));
            _registry = _registry with { Profiles = [.. _registry.Profiles, profile] };
            Save();
            return profile;
        }
    }

    public ProfileInfo Rename(string id, string name)
    {
        lock (_gate)
        {
            var current = _registry.Profiles.FirstOrDefault(p => p.Id == id) ?? throw new ProfileException("Profile not found.");
            var renamed = current with { Name = ValidateName(name, exceptId: id) };
            _registry = _registry with { Profiles = [.. _registry.Profiles.Select(p => p.Id == id ? renamed : p)] };
            Save();
            return renamed;
        }
    }

    /// <param name="persist">False for a one-off choice (the --profile option) that must not change what the next launch opens.</param>
    public void SetActive(string id, bool persist = true)
    {
        lock (_gate)
        {
            if (_registry.Profiles.All(p => p.Id != id))
            {
                throw new ProfileException("Profile not found.");
            }

            _registry = _registry with { Active = id };
            if (persist)
            {
                Save();
            }
        }
    }

    /// <summary>Removes the profile from the registry and deletes its folder with all its data.</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            if (id == DefaultId)
            {
                throw new ProfileException("The default profile cannot be deleted. Rename it instead.");
            }

            if (id == _registry.Active)
            {
                throw new ProfileException("Switch to another profile before deleting this one.");
            }

            if (_registry.Profiles.All(p => p.Id != id))
            {
                throw new ProfileException("Profile not found.");
            }

            _registry = _registry with { Profiles = [.. _registry.Profiles.Where(p => p.Id != id)] };
            Save();
            var dir = DirectoryOf(id);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private string ValidateName(string? name, string? exceptId)
    {
        var clean = (name ?? string.Empty).Trim();
        if (clean.Length is 0 or > MaxNameLength || clean.Any(char.IsControl))
        {
            throw new ProfileException($"Profile name must have 1 to {MaxNameLength} characters.");
        }

        if (_registry.Profiles.Any(p => p.Id != exceptId && string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ProfileException("Another profile already uses this name.");
        }

        return clean;
    }

    private Registry Load()
    {
        Registry? loaded = null;
        try
        {
            if (File.Exists(_file))
            {
                loaded = JsonSerializer.Deserialize<Registry>(File.ReadAllText(_file), Json);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            loaded = null;
        }

        var profiles = (loaded?.Profiles ?? []).Where(p => !string.IsNullOrWhiteSpace(p.Id)).ToList();
        if (profiles.All(p => p.Id != DefaultId))
        {
            profiles.Insert(0, new ProfileInfo(DefaultId, "Default", _time.GetUtcNow()));
        }

        var active = loaded?.Active is { } a && profiles.Any(p => p.Id == a) ? a : DefaultId;
        var registry = new Registry(active, profiles);
        if (loaded is null || loaded.Profiles.Count != profiles.Count || loaded.Active != active)
        {
            _registry = registry;
            Save();
        }

        return registry;
    }

    private void Save()
    {
        Directory.CreateDirectory(_dataDir);
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_registry, Json));
        File.Move(temp, _file, overwrite: true);
    }

    private sealed record Registry(string Active, List<ProfileInfo> Profiles);
}
