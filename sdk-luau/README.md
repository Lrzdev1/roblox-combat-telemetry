# Combat Telemetry — Luau SDK

Server-only Roblox Luau SDK for local-first combat telemetry. No external backend, no `HttpService` required in your game, and zero player PII.

## Quick Start

1. Install the SDK into `ServerScriptService`:
   - **Drag & drop:** download `CombatTelemetry.rbxmx` from GitHub Releases (or the local app's Setup page) and drop it into Roblox Studio, then place the `CombatTelemetry` `ModuleScript` in `ServerScriptService`.
   - **Manual:** copy [`CombatTelemetry.lua`](CombatTelemetry.lua) into `ServerScriptService` as a `ModuleScript` named `CombatTelemetry`.
   - **Rojo / Wally:** this folder contains [`default.project.json`](default.project.json) (`rojo build -o CombatTelemetry.rbxm`) and [`wally.toml`](wally.toml) (`lrzdev1/combat-telemetry`).
2. Call `Init` and log hits/parries from your server combat script (see [`examples/SwordExample.server.lua`](examples/SwordExample.server.lua)):

```lua
local CT = require(game.ServerScriptService.CombatTelemetry)
CT.Init({ DataStoreName = "CombatTelemetry_v1" })

CT.LogHit(attacker, defender, "Katana", 25, true)
CT.LogHit(attacker, defender, "Katana", 25, false, { reason = "range" }) -- or shorthand "range"
CT.LogParry(defender, attacker, "Katana", true, { timingOffsetMs = -12 }) -- negative = early, positive = late
```

`CT.Init()` is idempotent; calling any `Log*` function before `Init` auto-initializes the SDK with defaults.

## Public API

- `CT.Init(config?)` — Configure and start the background flush scheduler.
- `CT.LogHit(attacker, defender, weaponName, damage, confirmed, metadata?)` — Log a confirmed (`true`) or server-rejected (`false`) hit. `defender` can be a `Player` or an NPC `Model`. For rejected hits, pass `{ reason = "range" }` (or a plain reason string shorthand) so the Desync dashboard breaks down rejections by reason.
- `CT.LogParry(defender, attacker, weaponName, success, metadata?)` — Log a parry outcome (`weaponName` is the attacker's weapon). `attacker` can be a `Player` or an NPC `Model`. Pass `{ timingOffsetMs = 35 }` (or a plain number shorthand; negative = early, positive = late) to populate the Parry Timing histogram.
- `CT.LogAttempt(attacker, weaponName, metadata?)` — Optional: log a swing/shot that hit nobody (`HIT_ATTEMPT`).
- `CT.SetMatchId(matchId?)` — Tag subsequent events with a custom match/round ID (`nil` resets to `"srv-<sid>"`).
- `CT.Flush()` — Request an asynchronous flush on the next scheduler tick (never yields the caller).
- `CT.GetStats()` — Returns `{ eventsLogged, eventsKept, eventsDropped, flushes, flushErrors, lastError, transport, mode, bufferedEvents, sessionId }`.

All `Log*` functions are O(1), non-yielding, and wrapped in `pcall` so telemetry never breaks gameplay. Exact per-weapon counters (`agg`) count every event; raw events keep 100% of anomalies (`HIT_REJECTED`, distance > 15 studs, ping > 180 ms) and parries, and sample normal events at `NormalEventSampleRate`.

## Configuration

| Option | Type | Default | Description |
|---|---|---|---|
| `DataStoreName` | `string` | `"CombatTelemetry_v1"` | DataStore used as the telemetry mailbox (must match the local app). |
| `Transport` | `"auto" \| "datastore" \| "bridge" \| "off"` | `"auto"` | Transport selection mode. |
| `NormalEventSampleRate` | `number` | `0.25` live / `1.0` Studio | Probability (`0..1`) of keeping non-anomalous hit/attempt raw rows. Live rate can be overridden by `_meta.normalSampleRate`. |
| `LiveWindowSec` | `number` | `900` | Window length in seconds on live servers (15 min; overridden by `_meta.liveWindowSec`). |
| `StudioWindowSec` | `number` | `300` | Window length in seconds in Studio (5 min; overridden by `_meta.studioWindowSec` for DataStore transport). |
| `FlushIntervalLive` | `number` | `60` | Seconds between DataStore part rewrites on live servers. |
| `FlushIntervalStudio` | `number` | `10` | Seconds between DataStore part rewrites in Studio. |
| `BridgeFlushInterval` | `number` | `2` | Seconds between delta flushes over the Studio bridge. |
| `MaxBufferedEvents` | `number` | `20000` | Maximum raw events per part. When full, new raw events are dropped (counted in `dropped`); already-written rows never move, and per-weapon counters stay exact. |
| `MaxPartBytes` | `number` | `900000` | Target encoded size (~900 KB) before rolling over to `part + 1`. |
| `AnomalyPingMs` | `number` | `180` | Ping threshold (ms) above which raw events are always kept as anomalies (`20..2000`). |
| `AnomalyDistanceStuds` | `number` | `15` | Distance threshold (studs) above which raw events are always kept as anomalies (`1..500`). |
| `GetPosition` | `(actor: Player \| Model) -> (Vector3 \| CFrame)?` | `nil` | Optional position resolver for custom replication / lag-compensation frameworks (e.g. BetterReplication, Chrono, Chickynoid) where `HumanoidRootPart` is not moved on the server. Falls back to `HumanoidRootPart.Position` when returning `nil`. |
| `Debug` | `boolean` | `false` | Print `[CombatTelemetry]` diagnostic logs to Output. |

### Custom Replication & Lag-Compensation Distance

If your game tracks player positions in a custom server table instead of moving `HumanoidRootPart`, pass `GetPosition` in `CT.Init(...)` (returns a `Vector3` or `CFrame`), or pass `{ distanceStuds = ... }` per hit when logging a rewound distance:

```lua
CT.Init({
	GetPosition = function(actor)
		return BetterReplication.GetCFrame(actor) -- Vector3 or CFrame; nil falls back to HumanoidRootPart
	end,
})

-- Or override distance on a specific lag-compensated hit:
CT.LogHit(attacker, defender, "Katana", 25, true, { distanceStuds = rewoundDistance })
```

> Legacy `ApiKey` and `Endpoint` fields are ignored with a one-time warning; the game never makes outbound HTTP calls.

## Transports

- **`"auto"` (recommended):**
  - **Live servers:** Uses `DataStoreService`. Writes batches to hourly UTC scopes (`l-YYYYMMDDHH`) with key `<ws>_<sid>_<part>`. Before every write, checks `DataStoreService:GetRequestBudgetForRequestType` against a safety reserve (`max(10, players * 2 + 5)`) so telemetry never starves player saves.
  - **Studio:** Checks `ServerStorage.CombatTelemetryBridge` (`BindableEvent`). If present, streams delta batches to the local app via the bridge without touching DataStores. Otherwise falls back to DataStore scope `s-YYYYMMDDHH` (requires *Game Settings → Security → Allow Studio Access to API Services*).
- **`"datastore"`:** Always uses DataStore transport.
- **`"bridge"`:** Always uses the Studio bridge `BindableEvent` (never touches DataStores).
- **`"off"`:** Disables telemetry completely.

### `_meta` Control Key (DataStore Transport)

The SDK reads key `_meta` (global scope of `DataStoreName`) on startup and every 10 minutes:

- Missing or unreadable → DataStore writes stay off until the local app initializes `_meta`.
- `mode == "paused"` or undrained past `hardStopHours` (default 14 days) → writes stop.
- `mode == "degraded"` or undrained past `maxBacklogHours` (default 72 hours) → writes counters only (`e = []`).
- Otherwise → full batches.

## Studio Bridge Setup (Real-Time Playtests)

To stream Studio playtest events directly to the local app every ~2 seconds without enabling Studio DataStore access:

1. Copy [`../studio-plugin/CombatTelemetryBridge.plugin.lua`](../studio-plugin/CombatTelemetryBridge.plugin.lua) into your Roblox Studio local Plugins folder:
   - **Windows:** `%LOCALAPPDATA%\Roblox\Plugins`
   - **macOS:** `~/Documents/Roblox/Plugins`
2. Restart Roblox Studio.
3. Start the local Combat Telemetry app (`http://localhost:7878`).
4. In Studio's **Plugins** tab, click **Combat Telemetry → Check app** to verify connectivity.
5. Press **Play** — the plugin creates `ServerStorage.CombatTelemetryBridge` in the server DataModel and forwards batches automatically.

> To use a custom local port, set the plugin setting `"AppUrl"` (defaults to `http://localhost:7878`).

## Open Cloud API Key Permissions

To drain live (or Studio DataStore) batches from the local app, create a Roblox Open Cloud API key with **least-privilege** permissions:

- **Scope:** Restricted to **your single experience** (Universe ID).
- **API System:** Data Stores (v2), restricted to the single data store **`CombatTelemetry_v1`** (or your custom `DataStoreName`).
- **Operations:** `list`, `read`, `create`, `update`, `delete` (`create`/`update` are used only to manage `_meta` and the drain lease; `delete` removes drained telemetry batches).

Because the key is scoped exclusively to `CombatTelemetry_v1`, it cannot access player save data stores. Note that Roblox automatically expires Open Cloud API keys after 60 days of inactivity.

## Privacy

- The SDK **never** reads or transmits `Player.UserId`, `Player.Name`, or `Player.DisplayName`.
- Players are correlated within a server session using an ephemeral integer index (`1..N`, stored in a weak-keyed table); NPCs/Models are logged as `0`.
- `metadata` is deep-copied with depth capped at 4 and encoded size capped at ~1 KB; `Instance`, `function`, and `userdata` values are dropped, and keys `userId`, `userid`, `UserId`, `name`, `Name`, `displayName`, `DisplayName`, and `username` are stripped recursively.
- **Note:** The SDK cannot detect arbitrary free-text PII placed inside custom metadata string values — avoid logging player chat, usernames, or account identifiers in `metadata`.
