# Combat Telemetry

**Free, local-first combat telemetry for Roblox.** Log hits, rejections and parries from your server scripts, then diagnose desync, parry timing and weapon balance in a fast desktop dashboard running on **your own PC**.

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20macOS%20%7C%20Linux-zinc)
![Runtime](https://img.shields.io/badge/.NET-10%20Single--File-512BD4)
![SDK](https://img.shields.io/badge/Roblox-Luau%20SDK-00A2FF)

<p align="center">
  <img src="assets/screenshots/overview.png" alt="Combat Telemetry Overview dashboard" width="100%" />
</p>

---

## Why Combat Telemetry?

- **No backend, no hosting bill.** Live game servers write compact batches into their own Roblox DataStore; the local app drains them with your Open Cloud API key into a local SQLite database.
- **No `HttpService`, no secrets in the game.** The Luau SDK only calls `DataStoreService` and checks DataStore request budgets before every write so it never starves player saves.
- **Zero player PII.** Never reads or transmits `UserId`, `Name` or `DisplayName`. Players are correlated within a server session using an ephemeral integer index (`P1..Pn`, `NPC` for models).
- **Real-time Studio playtests.** A lightweight Studio plugin streams playtest events to `localhost` every ~2 seconds with zero cloud configuration.
- **Playtest snapshots & data export:** Save before/after combat baselines (including Studio playtests), compare rejection rates, parry timing and weapon stats side-by-side, share `.ct-snapshot.json` files with teammates, or export filtered events and weapon tables as CSV/JSON.
- **Several games or environments in one app.** Create a profile per game or environment (staging and production, for example) in **Setup → Profiles**. Each profile has its own database and API key, and the profiles you are not viewing keep draining in the background.
- **Built for AI-assisted debugging.** One-click **Copy for AI** diagnostic reports and a built-in read-only **MCP server** (HTTP and stdio).

---

## Dashboard Tour

### Desync audit, parry timing curves & rejection reasons

Pinpoint whether hit rejections come from latency, reach/hitbox size, or specific server checks (`out_of_range`, `ping_window`, `los`, `iframes`, `cooldown`). Track early vs. late parry failures across 20 ms offset curves with a `0 ms` window reference.

<p align="center">
  <img src="assets/screenshots/desync.png" alt="Desync audit heatmap, parry timing curves and rejection reasons" width="100%" />
</p>

### ±5 s fight timeline & event inspector

Click any row to inspect the chronological sequence of swings, parries, confirmed hits and rejections between the same players on that server — complete with ping, distance, rejection reason and metadata.

<p align="center">
  <img src="assets/screenshots/timeline.png" alt="Fight timeline drawer around a rejected hit" width="100%" />
</p>

### Weapon balance & before/after patch comparison

Spot weapons that land far off the median hit rate or parry-suffered curve, and compare stats across Roblox published place versions (`v144` → `v145`) with 99% statistical significance filtering so noise never looks like a balance regression.

<p align="center">
  <img src="assets/screenshots/weapons.png" alt="Weapon balance scatter plot and before/after place version comparison" width="100%" />
</p>

---

## Architecture

```text
Live game servers (SDK) ──SetAsync──▶ DataStore "CombatTelemetry_v1" ◀──Open Cloud v2── Local App ──▶ SQLite
Studio playtest   (SDK) ──Bindable──▶ Studio Plugin ──POST http://127.0.0.1:7878──────▶ Local App ──▶ SQLite
AI assistant (MCP)      ◀─────────────── http://127.0.0.1:7878/mcp  or  --mcp stdio ──▶ Local App
```

- **Exact counters + unbiased sampling:** Per-weapon counters (`agg`) count every single event. Raw rows keep 100% of anomalies and parries while sampling normal hits (`NormalEventSampleRate`, default `0.25` live / `1.0` Studio). Each batch reports its own anomaly limits (`lim`) so weighted estimates stay unbiased even when you customize `AnomalyPingMs` / `AnomalyDistanceStuds`.
- **Self-regulating backlog:** If you don't open the app for more than 72 hours, the SDK switches to degraded mode (exact counters only); after 14 days without draining, it pauses writes automatically until the app drains again.

---

## Quick Start

### 1. Download & launch

Download the latest single-file executable from **GitHub Releases** (no runtime installation required):

| Platform | Download | Run |
|---|---|---|
| **Windows (x64)** | `CombatTelemetry-win-x64.exe` (or `.zip`) | Double-click `CombatTelemetry.exe` |
| **macOS (Apple Silicon / Intel)** | `CombatTelemetry-macos-arm64.tar.gz` / `x64` | `tar -xzf ... && ./CombatTelemetry` |
| **Linux (x64)** | `CombatTelemetry-linux-x64.tar.gz` | `tar -xzf ... && ./CombatTelemetry` |

The dashboard opens automatically at `http://127.0.0.1:7878` and adds a **system tray / menu bar icon** (Windows, macOS and Linux) with quick actions to open the dashboard, open the data folder, or quit cleanly. You can also stop the app directly from the web UI (power icon in the sidebar or **Stop app** in Setup).

> **Note on unsigned binaries:** Windows SmartScreen (*More info → Run anyway*) or macOS Gatekeeper (*System Settings → Privacy & Security → Open Anyway*) may prompt on first launch because release binaries are not code-signed yet.

Click **Load demo data** on the **Setup** page to explore every chart immediately without connecting a game.

### 2. Instrument your Roblox game

Install the Luau SDK into `ServerScriptService` using whichever workflow you prefer:

- **Drag & drop (easiest):** download **`CombatTelemetry.rbxmx`** from the **Setup** page or **GitHub Releases** and drag it directly into Roblox Studio (move the `CombatTelemetry` `ModuleScript` into `ServerScriptService`).
- **Manual:** copy [`sdk-luau/CombatTelemetry.lua`](sdk-luau/CombatTelemetry.lua) into `ServerScriptService` as a `ModuleScript` named `CombatTelemetry`.
- **Rojo / Wally:** [`sdk-luau/`](sdk-luau/) includes [`default.project.json`](sdk-luau/default.project.json) and [`wally.toml`](sdk-luau/wally.toml) (`lrzdev1/combat-telemetry`, server realm).

Then log hits and parries from your server combat script:

```lua
local CT = require(game.ServerScriptService.CombatTelemetry)

CT.Init({
	NormalEventSampleRate = 0.25,
	AnomalyPingMs = 180,        -- optional: tune to your game's lag-comp budget (20..2000)
	AnomalyDistanceStuds = 15,  -- optional: tune to your weapon reach (1..500)
	-- Optional: custom position resolver for BetterReplication / Chrono / Chickynoid / server rewind
	-- GetPosition = function(actor) return BetterReplication.GetCFrame(actor) end,
})

-- Server hit validation
CT.LogHit(attacker, defender, "Katana", 25, true)
CT.LogHit(attacker, defender, "Katana", 0, false, { reason = "out_of_range" })

-- Parry validation (negative = early, positive = late relative to window center)
CT.LogParry(defender, attacker, "Katana", true, { timingOffsetMs = -8 })
CT.LogParry(defender, attacker, "Katana", false, { timingOffsetMs = 45 })
```

See [`sdk-luau/README.md`](sdk-luau/README.md) for the complete SDK reference (`CT.LogAttempt`, `CT.SetMatchId`, `CT.Flush`, `CT.GetStats`, and budget guards).

### 3. Connect Studio or a live experience

- **Studio playtests (real-time, no API key):**
  Open **Setup → Studio playtest**, click **Install Studio plugin** (Windows/macOS) or download [`studio-plugin/CombatTelemetryBridge.plugin.lua`](studio-plugin/CombatTelemetryBridge.plugin.lua) into your Studio Plugins folder, restart Studio, keep the app running, and press **Play**. Allow localhost access once when Studio prompts.
- **Published game (Open Cloud):**
  1. Create an Open Cloud API key in the Roblox Creator Dashboard scoped **only** to your experience and DataStore `CombatTelemetry_v1` with `universe-datastores.objects: list, read, create, update, delete`.
  2. Paste your **Universe ID** and **API key** in **Setup → Live game**. The app validates the key and creates `_meta` so live servers begin writing.
  3. Open the app at least once every couple of days while collecting live data (or turn on **Live tail** in Setup to inspect open 15-minute windows every ~2 minutes). Note that Roblox expires Open Cloud API keys after 60 days of inactivity.

---

## Local MCP Server (AI Assistants)

Combat Telemetry embeds a read-only local MCP server exposing 10 tools: `get_status`, `get_overview`, `get_desync_profile`, `get_events`, `get_event_timeline`, `get_weapons`, `get_weapon_versions`, `get_servers`, `list_snapshots`, and `get_snapshot`.

- **Streamable HTTP** (while the app is running): `http://127.0.0.1:7878/mcp`
- **Stdio mode** (reads the local SQLite database directly, no HTTP port required):

```json
{
  "mcpServers": {
    "Combat_Telemetry": {
      "command": "/path/to/CombatTelemetry",
      "args": ["--mcp"]
    }
  }
}
```

---

## CLI Options & Headless / 24/7 Usage

```text
CombatTelemetry [--port 7878] [--data-dir <path>] [--profile <name>] [--no-browser] [--no-tray] [--mcp]
```

Environment variables: `CT_PORT`, `CT_DATA_DIR`, `CT_PROFILE`, `CT_NO_TRAY=1`.

`--profile` opens a profile by name or id for this run only (it does not change the profile the next launch opens). It also selects which profile the `--mcp` stdio server reads.

Default data folders:
- **Windows:** `%LOCALAPPDATA%\CombatTelemetry`
- **macOS:** `~/Library/Application Support/CombatTelemetry`
- **Linux:** `~/.local/share/combat-telemetry`

### Profiles

The default profile lives in the data folder itself, so existing installs keep their data. Every other profile has its own folder under `profiles/<id>/` with its own `telemetry.db` and API key. Only the profile on screen serves the dashboard, but every configured profile is drained every few minutes, so the game servers of a profile you are not looking at never fall back to counters-only mode. Studio playtests are always recorded in the profile on screen.

For continuous 24/7 draining on a small VPS or home server without exposing an unauthenticated web server to the internet, run headless and reach the local-only dashboard over an SSH tunnel (or Tailscale):

```bash
./CombatTelemetry --no-browser --no-tray
# From your workstation:
ssh -L 7878:127.0.0.1:7878 user@your-server
```

---

## Build from Source & Develop

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download) and Node.js 22+ (plus Rust if running the Luau VM harness).

```bash
# 1. Build the embedded dashboard SPA
cd web && npm ci && npm run build

# 2. Run the app
cd ../api-dotnet && dotnet run
```

| Task | Command |
|---|---|
| Frontend dev server (hot reload, proxies `/api` to `:7878`) | `cd web && npm run dev` |
| Run Luau SDK on the real Luau VM with mocked Roblox APIs | `./tools/sdk-harness/run.sh` |
| Run all .NET tests + SDK contract checks | `CT_SDK_HARNESS_OUT=$PWD/tools/sdk-harness/out dotnet test CombatTelemetry.slnx` |
| Lint & format check Luau | `stylua --check sdk-luau studio-plugin && selene sdk-luau studio-plugin` |
| Publish single-file binary (build `web/` first) | `dotnet publish api-dotnet/CombatTelemetry.App.csproj -c Release -r win-x64` |

---

## License

[MIT](LICENSE)
