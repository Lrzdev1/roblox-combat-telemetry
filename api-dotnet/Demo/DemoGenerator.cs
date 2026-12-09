using CombatTelemetry.Ingestion;

namespace CombatTelemetry.Demo;

/// <summary>
/// Generates realistic fake combat so people can explore the dashboard before wiring a game.
/// Data goes through the same encoder/decoder/ingestion path as real batches and is tagged source = "demo".
/// The scenario is built to show the tool's value: one laggy server causing desync rejections, a long-reach weapon
/// with distance anomalies, and an overpowered weapon that stands out in the balance view. Partway through, the game
/// ships an update (place version 144 → 145): every server restarts on the new version, and the patch buffs the
/// Cursed Scythe, which is what makes it overpowered; the before/after view should find exactly that.
/// </summary>
public sealed class DemoGenerator(Ingestor ingestor, TimeProvider time)
{
    private sealed record WeaponProfile(string Name, double Weight, double Damage, double DamageSd, double Reach, double ReachSd, double MissRate, double ParriedRate, double BaseReject);

    private sealed record ServerProfile(string Name, int MinPing, int MaxPing, int Players);

    private static readonly WeaponProfile[] Weapons =
    [
        new("Katana", 0.24, 22, 4, 6, 2, 0.25, 0.10, 0.03),
        new("Greatsword", 0.14, 48, 8, 8, 2.5, 0.40, 0.22, 0.04),
        new("Dagger", 0.18, 12, 3, 4, 1.5, 0.20, 0.06, 0.02),
        new("Spear", 0.16, 28, 5, 11.5, 3.2, 0.30, 0.12, 0.08),
        new("Fists", 0.12, 8, 2, 3.5, 1, 0.15, 0.05, 0.02),
        new("Cursed Scythe", 0.16, 40, 6, 9, 2, 0.12, 0.03, 0.03),
    ];

    private static readonly ServerProfile[] Servers =
    [
        new("na-east", 35, 95, 12),
        new("eu-west", 55, 140, 10),
        new("sa-laggy", 120, 330, 12),
    ];

    private static readonly string[] Hitboxes = ["Head", "Torso", "LeftArm", "RightArm", "Legs"];

    private const long VersionBefore = 144;
    private const long VersionAfter = 145;

    /// <summary>The weapon as it played before the update: the Cursed Scythe was an ordinary heavy weapon.</summary>
    private static WeaponProfile BeforeUpdate(WeaponProfile w) =>
        w.Name == "Cursed Scythe" ? w with { Damage = 33, MissRate = 0.24, ParriedRate = 0.09 } : w;

    public async Task<(int Batches, int Events)> GenerateAsync(int hours, CancellationToken ct)
    {
        hours = Math.Clamp(hours, 1, 72);
        var rng = new Random(20261208);
        var now = time.GetUtcNow();
        var nowS = now.ToUnixTimeSeconds();
        const int window = 900;
        var firstWindow = ((nowS - (hours * 3600L)) / window) * window;
        var batches = 0;
        var events = 0;

        // The update lands a little past the middle of the window, on a window boundary.
        var updateAt = firstWindow + (((nowS - firstWindow) * 11 / 20) / window * window);

        foreach (var server in Servers)
        {
            // A Roblox server keeps the version it started with, so the update means new servers (new sid and job).
            var sidBefore = $"demo{rng.Next(0, 0xFFFFFF):x6}{server.Name[..2]}";
            var sidAfter = $"demo{rng.Next(0, 0xFFFFFF):x6}{server.Name[..2]}";
            var jobBefore = Guid(rng);
            var jobAfter = Guid(rng);
            var pings = Enumerable.Range(0, server.Players).Select(_ => rng.Next(server.MinPing, server.MaxPing)).ToArray();
            var match = 0;
            for (var ws = firstWindow; ws <= nowS; ws += window)
            {
                if (ws % 1800 == 0)
                {
                    match++;
                }

                var updated = ws >= updateAt;
                var builder = new BatchBuilder(
                    "demo",
                    updated ? sidAfter : sidBefore,
                    ws,
                    window,
                    0,
                    ws * 1000,
                    sample: 0.25,
                    placeVersion: updated ? VersionAfter : VersionBefore,
                    jobId: updated ? jobAfter : jobBefore);
                var hourOfDay = DateTimeOffset.FromUnixTimeSeconds(ws).UtcDateTime.Hour;
                var activity = 0.45 + (0.55 * Math.Max(0, Math.Sin((hourOfDay - 6) / 24.0 * Math.PI * 2)));
                var count = (int)(rng.Next(90, 200) * activity);
                var windowEndMs = Math.Min((ws + window) * 1000, now.ToUnixTimeMilliseconds());
                for (var i = 0; i < count; i++)
                {
                    var t = (ws * 1000) + (long)(rng.NextDouble() * Math.Max(1, windowEndMs - (ws * 1000)));
                    var weapon = Pick(rng);
                    AddEvent(builder, rng, updated ? weapon : BeforeUpdate(weapon), server, pings, $"{server.Name}-match-{match}", t);
                }

                if (builder.EventCount == 0 && count == 0)
                {
                    continue;
                }

                var decoded = BatchDecoder.Decode(builder.ToJsonString());
                if (decoded.Status != DecodeStatus.Ok)
                {
                    throw new InvalidOperationException("Demo batch failed to decode: " + decoded.Error);
                }

                var result = await ingestor.IngestAsync(decoded.Batch!, "demo", ct);
                batches++;
                events += result.NewEvents;
            }
        }

        return (batches, events);
    }

    private static WeaponProfile Pick(Random rng)
    {
        var roll = rng.NextDouble() * Weapons.Sum(w => w.Weight);
        foreach (var w in Weapons)
        {
            roll -= w.Weight;
            if (roll <= 0)
            {
                return w;
            }
        }

        return Weapons[^1];
    }

    private static void AddEvent(BatchBuilder b, Random rng, WeaponProfile w, ServerProfile server, int[] pings, string match, long t)
    {
        var a = rng.Next(1, server.Players + 1);
        var d = rng.Next(1, server.Players + 1);
        if (d == a)
        {
            d = (d % server.Players) + 1;
        }

        var npc = rng.NextDouble() < 0.08;
        var aPing = Jitter(rng, pings[a - 1]);
        var dPing = npc ? -1 : Jitter(rng, pings[d - 1]);
        var dist = Math.Max(0.5, Normal(rng, w.Reach, w.ReachSd));
        var roll = rng.NextDouble();
        int type;
        if (roll < w.MissRate)
        {
            type = EventTypes.HitAttempt;
            dist = -1;
        }
        else if (!npc && roll < w.MissRate + w.ParriedRate)
        {
            type = rng.NextDouble() < 0.72 ? EventTypes.ParrySuccess : EventTypes.ParryFail;
        }
        else
        {
            var worstPing = Math.Max(aPing, dPing);
            var reject = w.BaseReject + Math.Max(0, (worstPing - 150) / 450.0) + Math.Max(0, (dist - 12) / 18.0);
            type = rng.NextDouble() < reject ? EventTypes.HitRejected : EventTypes.HitConfirmed;
            if (type == EventTypes.HitRejected && rng.NextDouble() < 0.35)
            {
                dist += rng.NextDouble() * 6;
            }
        }

        var damage = type == EventTypes.HitConfirmed ? Math.Max(1, Normal(rng, w.Damage, w.DamageSd)) : 0;
        var anomalous = EventTypes.IsAnomalous(type, dist < 0 ? null : dist, aPing, dPing < 0 ? null : dPing);
        var keepRaw = anomalous || type >= EventTypes.ParrySuccess || rng.NextDouble() < 0.25;
        string meta;
        if (type == EventTypes.HitRejected)
        {
            var reason = PickRejectReason(rng, Math.Max(aPing, dPing), dist);
            meta = $$"""{"reason":"{{reason}}","hitbox":"{{Hitboxes[rng.Next(Hitboxes.Length)]}}","combo":{{rng.Next(1, 5)}}}""";
        }
        else if (type == EventTypes.HitConfirmed)
        {
            meta = $$"""{"hitbox":"{{Hitboxes[rng.Next(Hitboxes.Length)]}}","combo":{{rng.Next(1, 5)}}}""";
        }
        else if (type == EventTypes.ParrySuccess)
        {
            var offset = Math.Round(Math.Clamp(Normal(rng, 4, 24), -65, 65), 1);
            meta = $$"""{"timingOffsetMs":{{offset.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";
        }
        else if (type == EventTypes.ParryFail)
        {
            var defPing = dPing >= 0 ? dPing : aPing;
            var pingBias = Math.Max(0, (defPing - 100) * 0.22);
            var late = rng.NextDouble() < 0.72;
            var offset = late
                ? Math.Round(Math.Clamp(Normal(rng, 58 + pingBias, 26), 22, 185), 1)
                : Math.Round(Math.Clamp(Normal(rng, -62, 26), -185, -22), 1);
            meta = $$"""{"timingOffsetMs":{{offset.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";
        }
        else
        {
            meta = string.Empty;
        }

        b.Add(type, w.Name, damage, aPing, dPing, dist, a, npc ? 0 : d, match, t, keepRaw, meta);

        // Emit a brief preceding/follow-up exchange on rejected hits so the fight timeline drawer shows realistic combat sequences.
        if (type == EventTypes.HitRejected && !npc && rng.NextDouble() < 0.45)
        {
            var preFailOffset = Math.Round(Math.Clamp(Normal(rng, 48, 22), 20, 150), 1);
            b.Add(
                EventTypes.ParryFail,
                w.Name,
                0,
                aPing,
                dPing,
                Math.Max(1.0, Math.Round(dist - 1.5, 1)),
                a,
                d,
                match,
                Math.Max(b.WindowStartMs, t - rng.Next(220, 680)),
                keepRaw: true,
                $$"""{"timingOffsetMs":{{preFailOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
            b.Add(
                EventTypes.HitConfirmed,
                w.Name,
                Math.Max(1, Normal(rng, w.Damage, w.DamageSd)),
                aPing,
                dPing,
                Math.Max(1.0, Math.Round(Math.Min(dist, w.Reach), 1)),
                d,
                a,
                match,
                t + rng.Next(320, 950),
                keepRaw: true,
                $$"""{"hitbox":"{{Hitboxes[rng.Next(Hitboxes.Length)]}}","combo":1}""");
        }
    }

    private static string PickRejectReason(Random rng, int worstPing, double dist)
    {
        var r = rng.NextDouble();
        if (dist > 15 && r < 0.68)
        {
            return "out_of_range";
        }

        if (worstPing > 180 && r < 0.62)
        {
            return "ping_window";
        }

        return r switch
        {
            < 0.34 => "out_of_range",
            < 0.62 => "ping_window",
            < 0.78 => "los",
            < 0.90 => "iframes",
            _ => "cooldown",
        };
    }

    private static string Guid(Random rng)
    {
        var bytes = new byte[16];
        rng.NextBytes(bytes);
        return new System.Guid(bytes).ToString();
    }

    private static int Jitter(Random rng, int ping) => Math.Max(5, ping + rng.Next(-15, 25));

    private static double Normal(Random rng, double mean, double sd)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return mean + (sd * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2));
    }
}
