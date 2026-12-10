using System.Globalization;
using System.Text.Json;
using CombatTelemetry.Queries;

namespace CombatTelemetry.Storage;

public sealed record SnapshotSummaryDto(
    long Id,
    string Name,
    string? Note,
    string Source,
    int Hours,
    string CreatedUtc,
    long TotalHits,
    double? RejectionRate,
    double? AvgPingMs,
    double? ParryRate,
    int WeaponCount);

public sealed record SnapshotDataDto(
    OverviewDto Overview,
    DesyncProfileDto Profile,
    IReadOnlyList<WeaponDto> Weapons);

public sealed record SnapshotDetailDto(
    long Id,
    string Name,
    string? Note,
    string Source,
    int Hours,
    string CreatedUtc,
    SnapshotDataDto Data);

/// <summary>Portable JSON format for sharing playtest snapshots between teammates.</summary>
public sealed record SnapshotExportDto(
    int V,
    string Name,
    string? Note,
    string Source,
    int Hours,
    string CreatedUtc,
    SnapshotDataDto Data);

/// <summary>Stores compact combat telemetry snapshots in SQLite for before/after comparisons and team sharing.</summary>
public sealed class SnapshotStore(Database db, TimeProvider time)
{
    public const int SchemaVersion = 1;
    public const int MaxNameLength = 80;
    public const int MaxNoteLength = 300;
    public const long MaxImportBytes = 2_097_152;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public IReadOnlyList<SnapshotSummaryDto> List()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, note, source, hours, created_ms, payload FROM snapshots ORDER BY created_ms DESC, id DESC LIMIT 100";
        using var r = cmd.ExecuteReader();
        var items = new List<SnapshotSummaryDto>();
        while (r.Read())
        {
            var data = DeserializeData(r.GetString(6));
            if (data is null)
            {
                continue;
            }

            items.Add(new SnapshotSummaryDto(
                r.GetInt64(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3),
                r.GetInt32(4),
                IsoMs(r.GetInt64(5)),
                data.Overview.TotalHits,
                data.Overview.RejectionRate,
                data.Overview.AvgPingMs,
                data.Overview.ParryRate,
                data.Weapons.Count));
        }

        return items;
    }

    public SnapshotDetailDto? Get(long id)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, note, source, hours, created_ms, payload FROM snapshots WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }

        var data = DeserializeData(r.GetString(6));
        if (data is null)
        {
            return null;
        }

        return new SnapshotDetailDto(
            r.GetInt64(0),
            r.GetString(1),
            r.IsDBNull(2) ? null : r.GetString(2),
            r.GetString(3),
            r.GetInt32(4),
            IsoMs(r.GetInt64(5)),
            data);
    }

    public SnapshotExportDto? Export(long id)
    {
        var detail = Get(id);
        return detail is null
            ? null
            : new SnapshotExportDto(SchemaVersion, detail.Name, detail.Note, detail.Source, detail.Hours, detail.CreatedUtc, detail.Data);
    }

    public SnapshotDetailDto Create(string name, string? note, string source, int hours, TelemetryQueries queries)
    {
        var cleanName = CleanName(name);
        var cleanNote = CleanNote(note);
        var normSource = TelemetryQueries.NormalizeSource(source);
        var normHours = TelemetryQueries.NormalizeHours(hours);

        var overview = queries.Overview(normSource, normHours);
        // Strip raw scatter points so snapshots stay compact (~10 KB) and fast to share.
        var profile = queries.DesyncProfile(normSource, normHours, maxPoints: 1) with { Points = [] };
        var weapons = queries.Weapons(normSource, normHours);
        var data = new SnapshotDataDto(overview, profile, weapons);
        var createdMs = time.GetUtcNow().ToUnixTimeMilliseconds();

        return Insert(cleanName, cleanNote, normSource, normHours, createdMs, data);
    }

    public SnapshotDetailDto Import(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Snapshot file must be a JSON object.");
        }

        if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out var version) || version != SchemaVersion)
        {
            throw new ArgumentException($"Unsupported snapshot schema version (expected v = {SchemaVersion}).");
        }

        SnapshotExportDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SnapshotExportDto>(root.GetRawText(), Json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Invalid snapshot JSON: " + ex.Message);
        }

        if (parsed is null || parsed.Data is null || parsed.Data.Overview is null || parsed.Data.Profile is null || parsed.Data.Weapons is null)
        {
            throw new ArgumentException("Snapshot is missing required overview, profile, or weapons sections.");
        }

        var cleanName = CleanName(parsed.Name);
        var cleanNote = CleanNote(parsed.Note);
        var normSource = TelemetryQueries.NormalizeSource(parsed.Source);
        var normHours = TelemetryQueries.NormalizeHours(parsed.Hours);
        var createdMs = DateTimeOffset.TryParse(parsed.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
            ? dt.ToUnixTimeMilliseconds()
            : time.GetUtcNow().ToUnixTimeMilliseconds();

        // Keep imported snapshots compact as well.
        var cleanData = parsed.Data with { Profile = parsed.Data.Profile with { Points = [] } };
        return Insert(cleanName, cleanNote, normSource, normHours, createdMs, cleanData);
    }

    public bool Delete(long id)
    {
        db.WriteLock.Wait();
        try
        {
            using var c = db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM snapshots WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
        finally
        {
            db.WriteLock.Release();
        }
    }

    private SnapshotDetailDto Insert(string name, string? note, string source, int hours, long createdMs, SnapshotDataDto data)
    {
        var payload = JsonSerializer.Serialize(data, Json);
        db.WriteLock.Wait();
        try
        {
            using var c = db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO snapshots(name, note, source, hours, created_ms, payload)
                VALUES($name, $note, $source, $hours, $created, $payload);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$hours", hours);
            cmd.Parameters.AddWithValue("$created", createdMs);
            cmd.Parameters.AddWithValue("$payload", payload);
            var id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return new SnapshotDetailDto(id, name, note, source, hours, IsoMs(createdMs), data);
        }
        finally
        {
            db.WriteLock.Release();
        }
    }

    private static SnapshotDataDto? DeserializeData(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SnapshotDataDto>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string CleanName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Snapshot name is required.");
        }

        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength] : trimmed;
    }

    private static string? CleanNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return null;
        }

        var trimmed = note.Trim();
        return trimmed.Length > MaxNoteLength ? trimmed[..MaxNoteLength] : trimmed;
    }

    private static string IsoMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O", CultureInfo.InvariantCulture);
}
