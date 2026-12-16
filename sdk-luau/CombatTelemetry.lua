--!nonstrict
--[[
	CombatTelemetry.lua
	Server-only Luau SDK for open-source Roblox combat telemetry (local-first).
	Place this ModuleScript in ServerScriptService.

	Transports:
	  - Live servers: DataStore mailbox (CombatTelemetry_v1, hourly UTC scopes)
	  - Studio: Local bridge BindableEvent (when CombatTelemetryBridge plugin is active)
	            or DataStore fallback (requires Enable Studio Access to API Services)

	Privacy:
	  Never stores UserId, Name, or DisplayName. Uses ephemeral per-server player
	  indices (1..N) and recursively strips identity keys and Instance values from metadata.
]]

local DataStoreService = game:GetService("DataStoreService")
local HttpService = game:GetService("HttpService")
local Players = game:GetService("Players")
local RunService = game:GetService("RunService")
local ServerStorage = game:GetService("ServerStorage")

export type TransportMode = "auto" | "datastore" | "bridge" | "off"

export type Config = {
	DataStoreName: string?,
	Transport: TransportMode?,
	NormalEventSampleRate: number?,
	LiveWindowSec: number?,
	StudioWindowSec: number?,
	FlushIntervalLive: number?,
	FlushIntervalStudio: number?,
	BridgeFlushInterval: number?,
	MaxBufferedEvents: number?,
	MaxPartBytes: number?,
	AnomalyPingMs: number?,
	AnomalyDistanceStuds: number?,
	GetPosition: ((actor: any) -> (Vector3 | CFrame)?)?,
	Debug: boolean?,
	-- Deprecated / ignored legacy fields (no HTTP requests are made from the game)
	ApiKey: string?,
	Endpoint: string?,
}

export type Stats = {
	eventsLogged: number,
	eventsKept: number,
	eventsDropped: number,
	flushes: number,
	flushErrors: number,
	lastError: string?,
	transport: string,
	mode: string,
	bufferedEvents: number,
	sessionId: string,
}

-- Protocol constants (docs/CONTRACTS.md v1)
local SCHEMA_VERSION = 1
local SDK_VERSION = "0.2.2"

local EVENT_HIT_ATTEMPT = 0
local EVENT_HIT_CONFIRMED = 1
local EVENT_HIT_REJECTED = 2
local EVENT_PARRY_SUCCESS = 3
local EVENT_PARRY_FAIL = 4

local ANOMALY_DISTANCE_STUDS = 15
local ANOMALY_PING_MS = 180

local META_KEY = "_meta"
local META_REFRESH_SEC = 600
local META_RETRY_SEC = 30 -- retry a failed _meta read sooner than the normal refresh
local MIN_DATASTORE_FLUSH_SEC = 6 -- keep rewrites of the same key at least 6 s apart
local DEFAULT_MAX_BACKLOG_HOURS = 72
local DEFAULT_HARD_STOP_HOURS = 336

local SCHEDULER_TICK_SEC = 1
local BIND_TO_CLOSE_TIMEOUT_SEC = 2.5
local MAX_PENDING_CLOSED_PARTS = 4
local HARD_MAX_VALUE_BYTES = 3800000 -- safety margin below Roblox's 4 MB DataStore value limit

local MAX_META_DEPTH = 4
local MAX_META_BYTES = 1024
local MAX_META_KEYS_PER_TABLE = 32
local MAX_META_STRING_LEN = 256
local MAX_WEAPON_NAME_LEN = 64
local MAX_MATCH_ID_LEN = 64

local BRIDGE_NAME = "CombatTelemetryBridge"
local LOG_PREFIX = "[CombatTelemetry] "

-- Blocked metadata keys (checked both exact and lowercased)
local BLOCKED_META_KEYS_LOWER: { [string]: boolean } = {
	userid = true,
	name = true,
	displayname = true,
	username = true,
}

local IS_SERVER = RunService:IsServer()
local IS_STUDIO = RunService:IsStudio()
local SRC: string = if IS_STUDIO then "studio" else "live"

local function generateSessionId(): string
	local ok, guid = pcall(function()
		return HttpService:GenerateGUID(false)
	end)
	if ok and type(guid) == "string" then
		local hex = string.lower(string.gsub(guid, "[^%x]", ""))
		if #hex >= 12 then
			return string.sub(hex, 1, 12)
		end
	end
	-- Fallback if GenerateGUID ever fails
	return string.format("%06x%06x", math.random(0, 0xFFFFFF), math.random(0, 0xFFFFFF))
end

local function nowUnixMillis(): number
	local ok, ms = pcall(function()
		return DateTime.now().UnixTimestampMillis
	end)
	if ok and type(ms) == "number" then
		return math.floor(ms)
	end
	return os.time() * 1000
end

local SID = generateSessionId()
local DEFAULT_MATCH_ID = "srv-" .. SID

-- Configuration state (resolved defaults)
local config = {
	DataStoreName = "CombatTelemetry_v1",
	Transport = "auto" :: TransportMode,
	NormalEventSampleRate = if IS_STUDIO then 1.0 else 0.25,
	LiveWindowSec = 900,
	StudioWindowSec = 300,
	FlushIntervalLive = 60,
	FlushIntervalStudio = 10,
	BridgeFlushInterval = 2,
	MaxBufferedEvents = 20000,
	MaxPartBytes = 900000,
	AnomalyPingMs = ANOMALY_PING_MS,
	AnomalyDistanceStuds = ANOMALY_DISTANCE_STUDS,
	GetPosition = nil :: ((actor: any) -> (Vector3 | CFrame)?)?,
	Debug = false,
}

-- Runtime state
local initialized = false
local explicitlyInitialized = false
local shuttingDown = false
local flushRequested = false

local warnedClient = false
local warnedLegacyFields = false
local warnedStudioApiError = false
local lastWarnTimes: { [string]: number } = {}

local currentMatchId = DEFAULT_MATCH_ID

-- Ephemeral per-server player index (weak keys so leaving players are GC'd)
local playerIndices: { [Player]: number } = setmetatable({}, { __mode = "k" }) :: any
local nextPlayerIdx = 0

-- _meta state (DataStore transport only)
type MetaState = {
	loaded: boolean,
	available: boolean,
	mode: string, -- "normal" | "degraded" | "paused" | "off" | "pending"
	liveWindowSec: number?,
	studioWindowSec: number?,
	normalSampleRate: number?,
	lastFetchClock: number,
}

local metaState: MetaState = {
	loaded = false,
	available = false,
	mode = "pending",
	liveWindowSec = nil,
	studioWindowSec = nil,
	normalSampleRate = nil,
	lastFetchClock = -1e9,
}

-- DataStore cache keyed by "name\0scope"
local dataStoreCache: { [string]: GlobalDataStore } = {}
local writeBudgetEnum: Enum.DataStoreRequestType? = nil
local writeBudgetEnumResolved = false

-- Active transport & mode tracking (for GetStats)
local activeTransport = "off"
local activeMode = "uninitialized"

-- Bridge sequence counter (monotonically increasing per session)
local bridgePartSeq = 0

-- Stats
local stats = {
	eventsLogged = 0,
	eventsKept = 0,
	eventsDropped = 0,
	flushes = 0,
	flushErrors = 0,
	lastError = nil :: string?,
}

-- Part buffer state
type PartState = {
	ws: number,
	wl: number,
	partNum: number,
	t0: number,
	t0Clock: number,
	sample: number,
	dropped: number,
	weapons: { string },
	weaponMap: { [string]: number },
	matches: { string },
	matchMap: { [string]: number },
	events: { [number]: { any } },
	eventsHead: number,
	eventsTail: number,
	eventsCount: number,
	aggList: { { number } },
	aggByWeaponIdx: { [number]: { number } },
	estimatedBytes: number,
	version: number,
	lastWrittenVersion: number,
	-- Fixed when the part is created: a part written with raw events is never rewritten
	-- without them (mode changes roll over to part+1 instead).
	includeEvents: boolean,
	-- Raw rows already stored in the DataStore. Rows below this index are never dropped or
	-- reused, because the app deduplicates by (batch key, row index).
	writtenEvents: number,
	lastWriteClock: number,
	-- Anomaly limits the part classifies with, fixed when it is created and sent as "lim" so the
	-- app knows which rows were kept regardless of sampling. A config change applies from the next part.
	limPingMs: number,
	limDistanceStuds: number,
}

local currentPart: PartState? = nil
local pendingClosedParts: { PartState } = {}
-- A closed part whose rollover SetAsync is in flight (not in pendingClosedParts yet).
local inFlightClosingPart: PartState? = nil
local lastFlushClock = 0
local nextWriteRetryClock = 0

-- Logging helpers
local function debugLog(msg: string)
	if config.Debug then
		print(LOG_PREFIX .. msg)
	end
end

local function warnRateLimited(key: string, msg: string, intervalSec: number?)
	local interval = intervalSec or 30
	local now = os.clock()
	local prev = lastWarnTimes[key]
	if prev == nil or (now - prev) >= interval then
		lastWarnTimes[key] = now
		warn(LOG_PREFIX .. msg)
	end
end

local function round1(n: number): number
	return math.floor(n * 10 + 0.5) / 10
end

local function isFiniteNumber(n: any): boolean
	return type(n) == "number" and n == n and math.abs(n) ~= math.huge
end

-- Bridge & transport helpers
local function findBridge(): BindableEvent?
	local inst = ServerStorage:FindFirstChild(BRIDGE_NAME)
	if inst and inst:IsA("BindableEvent") then
		return inst
	end
	return nil
end

local function resolveTransport(): (string, BindableEvent?)
	if not IS_SERVER or config.Transport == "off" then
		return "off", nil
	end
	if config.Transport == "bridge" then
		return "bridge", findBridge()
	end
	if config.Transport == "datastore" then
		return "datastore", nil
	end
	-- "auto"
	if IS_STUDIO then
		local bridge = findBridge()
		if bridge then
			return "bridge", bridge
		end
		return "datastore", nil
	end
	return "datastore", nil
end

local function getEffectiveWindowSec(transport: string): number
	if transport == "bridge" then
		return config.StudioWindowSec
	end
	if IS_STUDIO then
		if metaState.studioWindowSec then
			return metaState.studioWindowSec
		end
		return config.StudioWindowSec
	end
	if metaState.liveWindowSec then
		return metaState.liveWindowSec
	end
	return config.LiveWindowSec
end

local function getEffectiveSampleRate(): number
	if not IS_STUDIO and metaState.normalSampleRate ~= nil then
		return metaState.normalSampleRate
	end
	return config.NormalEventSampleRate
end

local function computeWindowStart(unixSec: number, wl: number): number
	return math.floor(unixSec / wl) * wl
end

local function getScopeForWindow(ws: number): string
	local utc = os.date("!*t", ws)
	local prefix = if IS_STUDIO then "s-" else "l-"
	return string.format("%s%04d%02d%02d%02d", prefix, utc.year, utc.month, utc.day, utc.hour)
end

-- Part buffer management
local function createPart(ws: number, wl: number, partNum: number): PartState
	return {
		ws = ws,
		wl = wl,
		partNum = partNum,
		t0 = nowUnixMillis(),
		t0Clock = os.clock(),
		sample = getEffectiveSampleRate(),
		dropped = 0,
		limPingMs = config.AnomalyPingMs,
		limDistanceStuds = config.AnomalyDistanceStuds,
		weapons = {},
		weaponMap = {},
		matches = {},
		matchMap = {},
		events = {},
		eventsHead = 1,
		eventsTail = 0,
		eventsCount = 0,
		aggList = {},
		aggByWeaponIdx = {},
		estimatedBytes = 256,
		version = 0,
		lastWrittenVersion = 0,
		includeEvents = not (metaState.loaded and metaState.mode == "degraded"),
		writtenEvents = 0,
		lastWriteClock = -math.huge,
	}
end

local function ensureCurrentPart(): PartState
	if currentPart == nil then
		local transport = resolveTransport()
		local wl = getEffectiveWindowSec(transport)
		local ws = computeWindowStart(os.time(), wl)
		currentPart = createPart(ws, wl, 0)
	end
	return currentPart :: PartState
end

local function internWeapon(part: PartState, weaponName: string): number
	local idx = part.weaponMap[weaponName]
	if idx ~= nil then
		return idx
	end
	table.insert(part.weapons, weaponName)
	idx = #part.weapons - 1 -- 0-based index per CONTRACTS.md
	part.weaponMap[weaponName] = idx
	part.estimatedBytes += #weaponName + 4
	return idx
end

local function internMatch(part: PartState, matchId: string): number
	local idx = part.matchMap[matchId]
	if idx ~= nil then
		return idx
	end
	table.insert(part.matches, matchId)
	idx = #part.matches - 1 -- 0-based index per CONTRACTS.md
	part.matchMap[matchId] = idx
	part.estimatedBytes += #matchId + 4
	return idx
end

local function getOrCreateAggRow(part: PartState, weaponIdx: number): { number }
	local row = part.aggByWeaponIdx[weaponIdx]
	if row then
		return row
	end
	-- [weaponIdx, swings, confirmed, rejected, parrySuccess, parryFail, damageSum, pingSum, pingCount, distSum, distCount, anomalies]
	row = { weaponIdx, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
	part.aggByWeaponIdx[weaponIdx] = row
	table.insert(part.aggList, row)
	part.estimatedBytes += 56
	return row
end

local function compactEvents(part: PartState): { { any } }
	if part.eventsCount <= 0 then
		return {}
	end
	if part.eventsHead == 1 then
		-- Already a dense 1-based array
		return part.events :: any
	end
	local compacted = table.create(part.eventsCount)
	local outIdx = 1
	for i = part.eventsHead, part.eventsTail do
		local row = part.events[i]
		if row ~= nil then
			compacted[outIdx] = row
			outIdx += 1
		end
	end
	return compacted
end

local function buildBatchObject(part: PartState, includeEvents: boolean, partNumOverride: number?): { [string]: any }
	local eventsArray: { any } = if includeEvents then compactEvents(part) else {}
	local matchesArray: { string } = if includeEvents then part.matches else {}
	return {
		v = SCHEMA_VERSION,
		sdk = SDK_VERSION,
		src = SRC,
		sid = SID,
		job = game.JobId or "",
		pid = game.PlaceId or 0,
		pv = game.PlaceVersion or 0,
		ws = part.ws,
		wl = part.wl,
		part = if partNumOverride ~= nil then partNumOverride else part.partNum,
		t0 = part.t0,
		sample = part.sample,
		dropped = part.dropped,
		lim = { part.limPingMs, part.limDistanceStuds },
		weapons = part.weapons,
		matches = matchesArray,
		e = eventsArray,
		agg = part.aggList,
	}
end

local function encodePartForWrite(part: PartState, includeEvents: boolean, partNumOverride: number?): (boolean, string)
	local batch = buildBatchObject(part, includeEvents, partNumOverride)
	local ok, encoded = pcall(HttpService.JSONEncode, HttpService, batch)
	if not ok or type(encoded) ~= "string" then
		return false, tostring(encoded)
	end

	-- Safety guard: if an extreme burst pushed a single part near Roblox's 4 MB hard limit,
	-- shed the NEWEST raw events so the write can still succeed. Earlier rewrites of this
	-- key were already ingested by (batch key, row index), so the head must never shift.
	-- The trim is applied to the part itself, so a retry re-encodes the same rows and
	-- never counts the same drop twice. Exact counters (agg) are unaffected.
	-- Rows already stored (part.writtenEvents) are never cut: they fit in an earlier write.
	if includeEvents and #encoded > HARD_MAX_VALUE_BYTES and part.eventsCount > part.writtenEvents then
		while #encoded > HARD_MAX_VALUE_BYTES and part.eventsCount > part.writtenEvents do
			local spare = part.eventsCount - part.writtenEvents
			local dropCount = math.min(spare, math.max(1, math.floor(part.eventsCount * 0.25)))
			for _ = 1, dropCount do
				part.events[part.eventsTail] = nil
				part.eventsTail -= 1
			end
			part.eventsCount -= dropCount
			part.dropped += dropCount
			stats.eventsDropped += dropCount
			stats.eventsKept = math.max(0, stats.eventsKept - dropCount)
			batch = buildBatchObject(part, includeEvents, partNumOverride)
			ok, encoded = pcall(HttpService.JSONEncode, HttpService, batch)
			if not ok or type(encoded) ~= "string" then
				return false, tostring(encoded)
			end
		end
		-- A trimmed part is full by definition: make the caller roll over to part+1.
		part.estimatedBytes = math.max(part.estimatedBytes, HARD_MAX_VALUE_BYTES)
	end

	return true, encoded
end

-- Actor inspection helpers (O(1), never yield)
local function isActor(value: any): boolean
	return typeof(value) == "Instance" and (value:IsA("Player") or value:IsA("Model"))
end

local function getActorIdx(actor: Instance?): number
	if actor == nil then
		return 0
	end
	if actor:IsA("Player") then
		local player = actor :: Player
		local idx = playerIndices[player]
		if idx == nil then
			nextPlayerIdx += 1
			idx = nextPlayerIdx
			playerIndices[player] = idx
		end
		return idx
	end
	return 0
end

local function getActorPingMs(actor: Instance?): number
	if actor == nil or not actor:IsA("Player") then
		return -1
	end
	local ok, pingSec = pcall(function()
		return (actor :: Player):GetNetworkPing()
	end)
	if not ok or not isFiniteNumber(pingSec) or pingSec < 0 then
		return -1
	end
	return math.floor(pingSec * 1000)
end

local function extractVector3(value: any): Vector3?
	local kind = typeof(value)
	if kind == "Vector3" then
		return value :: Vector3
	elseif kind == "CFrame" then
		return (value :: CFrame).Position
	end
	return nil
end

local function getRootPosition(actor: Instance?): Vector3?
	if actor == nil then
		return nil
	end
	if config.GetPosition ~= nil then
		local ok, customPos = pcall(config.GetPosition, actor)
		if ok then
			local vec = extractVector3(customPos)
			if vec ~= nil then
				return vec
			end
		else
			warnRateLimited("get_position_error", "GetPosition callback failed: " .. tostring(customPos))
		end
	end
	local model: Model? = nil
	if actor:IsA("Player") then
		model = (actor :: Player).Character
	elseif actor:IsA("Model") then
		model = actor :: Model
	end
	if model == nil then
		return nil
	end
	local hrp = model:FindFirstChild("HumanoidRootPart")
	if hrp and hrp:IsA("BasePart") then
		return hrp.Position
	end
	return nil
end

local function computeDistanceStuds(actorA: Instance?, actorB: Instance?): number
	local posA = getRootPosition(actorA)
	local posB = getRootPosition(actorB)
	if posA == nil or posB == nil then
		return -1
	end
	local dist = (posA - posB).Magnitude
	if not isFiniteNumber(dist) or dist < 0 then
		return -1
	end
	return round1(dist)
end

local function resolveDistanceStuds(attacker: Instance?, defender: Instance?, metadata: any): number
	if type(metadata) == "table" and isFiniteNumber(metadata.distanceStuds) and metadata.distanceStuds >= 0 then
		return round1(metadata.distanceStuds)
	end
	if defender ~= nil then
		return computeDistanceStuds(attacker, defender)
	end
	return -1
end

-- Metadata sanitization (recursive strip, depth <= 4, <= 1 KB JSON object)
local function sanitizeValue(value: any, depth: number, visited: { [any]: boolean }): any
	local t = type(value)
	if t == "string" then
		if #value > MAX_META_STRING_LEN then
			return string.sub(value, 1, MAX_META_STRING_LEN)
		end
		return value
	elseif t == "boolean" then
		return value
	elseif t == "number" then
		if isFiniteNumber(value) then
			return value
		end
		return nil
	elseif t == "table" then
		if depth >= MAX_META_DEPTH or visited[value] then
			return nil
		end
		visited[value] = true

		-- Determine whether this nested table is a pure array (1..n) or a string-keyed map
		local isArray = true
		local arrayCount = 0
		local hasAnyKey = false
		for k in pairs(value) do
			hasAnyKey = true
			if type(k) == "number" and k >= 1 and math.floor(k) == k then
				arrayCount += 1
			else
				isArray = false
				break
			end
		end

		if not hasAnyKey then
			visited[value] = nil
			return nil
		end

		if isArray and depth > 0 then
			-- Verify contiguous 1..arrayCount
			local outArr = {}
			local limit = math.min(arrayCount, MAX_META_KEYS_PER_TABLE)
			for i = 1, limit do
				local rawElem = value[i]
				if rawElem == nil then
					isArray = false
					break
				end
				local cleanElem = sanitizeValue(rawElem, depth + 1, visited)
				if cleanElem ~= nil then
					table.insert(outArr, cleanElem)
				end
			end
			if isArray then
				visited[value] = nil
				if #outArr == 0 then
					return nil
				end
				return outArr
			end
		end

		-- Object map: string keys only, strip blocked identity keys
		local outMap: { [string]: any } = {}
		local keyCount = 0
		for k, v in pairs(value) do
			if type(k) == "string" and #k > 0 then
				if not BLOCKED_META_KEYS_LOWER[string.lower(k)] then
					local cleanVal = sanitizeValue(v, depth + 1, visited)
					if cleanVal ~= nil then
						local keyName = if #k > 64 then string.sub(k, 1, 64) else k
						outMap[keyName] = cleanVal
						keyCount += 1
						if keyCount >= MAX_META_KEYS_PER_TABLE then
							break
						end
					end
				end
			end
		end

		visited[value] = nil
		if keyCount == 0 then
			return nil
		end
		return outMap
	end

	-- Drop Instance, function, userdata, thread, buffer, etc.
	return nil
end

local function encodeMetadata(metadata: any): string
	if metadata == nil then
		return ""
	end
	if type(metadata) ~= "table" then
		warnRateLimited("bad_metadata", "metadata must be a table; ignoring invalid metadata.")
		return ""
	end

	local visited: { [any]: boolean } = {}
	local clean = sanitizeValue(metadata, 0, visited)
	if type(clean) ~= "table" then
		return ""
	end

	-- Collect keys so we can trim cleanly if encoded size exceeds MAX_META_BYTES
	local keys: { string } = {}
	for k in pairs(clean) do
		if type(k) == "string" then
			table.insert(keys, k)
		else
			clean[k] = nil
		end
	end
	if #keys == 0 then
		return ""
	end

	local ok, encoded = pcall(HttpService.JSONEncode, HttpService, clean)
	if not ok or type(encoded) ~= "string" then
		return ""
	end

	if #encoded <= MAX_META_BYTES then
		if encoded == "[]" or encoded == "{}" then
			return ""
		end
		return encoded
	end

	-- Trim keys from the end until valid JSON fits within MAX_META_BYTES
	for i = #keys, 1, -1 do
		clean[keys[i]] = nil
		if i == 1 then
			return ""
		end
		ok, encoded = pcall(HttpService.JSONEncode, HttpService, clean)
		if ok and type(encoded) == "string" and #encoded <= MAX_META_BYTES then
			if encoded == "[]" or encoded == "{}" then
				return ""
			end
			return encoded
		end
	end

	return ""
end

-- DataStore helpers
local function getDataStoreHandle(scope: string?): (boolean, GlobalDataStore | string)
	local cacheKey = config.DataStoreName .. "\0" .. (scope or "global")
	local cached = dataStoreCache[cacheKey]
	if cached then
		return true, cached
	end

	local ok, storeOrErr = pcall(function()
		if scope then
			return DataStoreService:GetDataStore(config.DataStoreName, scope)
		end
		return DataStoreService:GetDataStore(config.DataStoreName)
	end)
	if ok and storeOrErr then
		dataStoreCache[cacheKey] = storeOrErr
		return true, storeOrErr
	end
	return false, tostring(storeOrErr)
end

local function handleDataStoreError(context: string, err: any)
	local errStr = tostring(err)
	stats.flushErrors += 1
	stats.lastError = context .. ": " .. errStr
	if IS_STUDIO and not warnedStudioApiError then
		warnedStudioApiError = true
		warn(
			LOG_PREFIX
				.. "DataStore request failed in Studio ("
				.. errStr
				.. "). Enable 'Allow Studio Access to API Services' in Game Settings or install the Studio bridge plugin."
		)
	else
		debugLog(context .. " failed: " .. errStr)
	end
end

local function resolveWriteBudgetEnum(): Enum.DataStoreRequestType?
	if writeBudgetEnumResolved then
		return writeBudgetEnum
	end
	writeBudgetEnumResolved = true

	local ok, enumItem = pcall(function()
		return Enum.DataStoreRequestType.StandardWrite
	end)
	if ok and enumItem then
		writeBudgetEnum = enumItem
		return writeBudgetEnum
	end

	local ok2, fallback = pcall(function()
		return Enum.DataStoreRequestType.SetIncrementAsync
	end)
	if ok2 and fallback then
		writeBudgetEnum = fallback
		return writeBudgetEnum
	end

	return nil
end

local function hasWriteBudget(): boolean
	local enumItem = resolveWriteBudgetEnum()
	if not enumItem then
		return false
	end
	local ok, budget = pcall(function()
		return DataStoreService:GetRequestBudgetForRequestType(enumItem)
	end)
	if not ok or type(budget) ~= "number" then
		return false
	end
	local reserve = math.max(10, #Players:GetPlayers() * 2 + 5)
	return budget > reserve
end

local function clearRawEventsInPart(part: PartState)
	if part.eventsCount > 0 then
		part.events = {}
		part.eventsHead = 1
		part.eventsTail = 0
		part.eventsCount = 0
		part.matches = {}
		part.matchMap = {}
		part.estimatedBytes = 256 + (#part.weapons * 20) + (#part.aggList * 56)
	end
end

-- A failed read is usually transient (throttling, 5xx). Keep the last known state, so one
-- error never switches telemetry off or discards queued parts, and retry soon.
local function metaReadFailed(context: string, err: any)
	handleDataStoreError(context, err)
	metaState.lastFetchClock = os.clock() - META_REFRESH_SEC + META_RETRY_SEC
	if not metaState.available then
		metaState.loaded = true
		metaState.mode = "off"
	end
end

local function refreshMeta()
	metaState.lastFetchClock = os.clock()

	local okStore, storeOrErr = getDataStoreHandle(nil)
	if not okStore then
		metaReadFailed("Read _meta (GetDataStore)", storeOrErr)
		return
	end

	local store = storeOrErr :: GlobalDataStore
	local okGet, rawVal = pcall(function()
		return store:GetAsync(META_KEY)
	end)
	if not okGet then
		metaReadFailed("Read _meta", rawVal)
		return
	end

	if rawVal == nil then
		metaState.loaded = true
		metaState.available = false
		metaState.mode = "off"
		debugLog("_meta not found; DataStore transport is inactive until the local app initializes _meta.")
		return
	end

	local parsed: any = rawVal
	if type(rawVal) == "string" then
		local okDec, decoded = pcall(HttpService.JSONDecode, HttpService, rawVal)
		if not okDec then
			metaState.loaded = true
			metaState.available = false
			metaState.mode = "off"
			stats.lastError = "Invalid _meta JSON"
			debugLog("_meta contained invalid JSON; DataStore transport disabled.")
			return
		end
		parsed = decoded
	end

	if type(parsed) ~= "table" then
		metaState.loaded = true
		metaState.available = false
		metaState.mode = "off"
		stats.lastError = "Unexpected _meta value type"
		return
	end

	metaState.loaded = true
	metaState.available = true

	-- Apply optional config overrides from _meta
	if isFiniteNumber(parsed.liveWindowSec) and parsed.liveWindowSec >= 60 then
		metaState.liveWindowSec = math.floor(parsed.liveWindowSec)
	else
		metaState.liveWindowSec = nil
	end
	if isFiniteNumber(parsed.studioWindowSec) and parsed.studioWindowSec >= 30 then
		metaState.studioWindowSec = math.floor(parsed.studioWindowSec)
	else
		metaState.studioWindowSec = nil
	end
	if isFiniteNumber(parsed.normalSampleRate) then
		metaState.normalSampleRate = math.clamp(parsed.normalSampleRate, 0, 1)
	else
		metaState.normalSampleRate = nil
	end

	-- Evaluate state table (docs/CONTRACTS.md section 3)
	local nowSec = os.time()
	local maxBacklogHours = if isFiniteNumber(parsed.maxBacklogHours) and parsed.maxBacklogHours > 0
		then parsed.maxBacklogHours
		else DEFAULT_MAX_BACKLOG_HOURS
	local hardStopHours = if isFiniteNumber(parsed.hardStopHours) and parsed.hardStopHours > 0
		then parsed.hardStopHours
		else DEFAULT_HARD_STOP_HOURS
	local lastDrainUtc = parsed.lastDrainUtc
	local ageSec = if isFiniteNumber(lastDrainUtc) and lastDrainUtc > 0 then (nowSec - lastDrainUtc) else 0

	local remoteMode = parsed.mode
	if remoteMode == "paused" or ageSec > (hardStopHours * 3600) then
		metaState.mode = "paused"
	elseif remoteMode == "degraded" or ageSec > (maxBacklogHours * 3600) then
		-- flushDataStore rolls the current part over to part+1; rows already written stay intact.
		metaState.mode = "degraded"
	else
		metaState.mode = "normal"
	end

	debugLog(string.format("_meta loaded: mode=%s ageSec=%d", metaState.mode, math.floor(ageSec)))
end

local function enqueueClosedPart(part: PartState, toFront: boolean?)
	if toFront then
		table.insert(pendingClosedParts, 1, part)
	else
		table.insert(pendingClosedParts, part)
	end
	while #pendingClosedParts > MAX_PENDING_CLOSED_PARTS do
		local droppedPart = table.remove(pendingClosedParts, 1)
		if droppedPart then
			stats.eventsDropped += droppedPart.eventsCount
		end
	end
end

local function writePartToDataStore(part: PartState): (boolean, boolean)
	-- Returns (attemptedWrite, succeeded)
	if not hasWriteBudget() then
		debugLog("Skipping DataStore flush: write budget below reserve.")
		return false, false
	end

	local includeEvents = part.includeEvents
	local okEnc, jsonOrErr = encodePartForWrite(part, includeEvents, nil)
	local snapEvents = part.eventsCount
	if not okEnc then
		stats.flushErrors += 1
		stats.lastError = "JSONEncode failed: " .. jsonOrErr
		return true, false
	end

	local scope = getScopeForWindow(part.ws)
	local okStore, storeOrErr = getDataStoreHandle(scope)
	if not okStore then
		handleDataStoreError("GetDataStore(" .. scope .. ")", storeOrErr)
		return true, false
	end

	local key = string.format("%d_%s_%d", part.ws, SID, part.partNum)
	local store = storeOrErr :: GlobalDataStore

	local okSet, errSet = pcall(function()
		store:SetAsync(key, jsonOrErr)
	end)
	if not okSet then
		handleDataStoreError("SetAsync(" .. scope .. "/" .. key .. ")", errSet)
		return true, false
	end

	if includeEvents and snapEvents > part.writtenEvents then
		part.writtenEvents = snapEvents
	end
	part.lastWriteClock = os.clock()
	stats.flushes += 1
	debugLog(
		string.format(
			"Wrote DataStore %s/%s (%d bytes, %d raw events, %d weapons)",
			scope,
			key,
			#jsonOrErr,
			if includeEvents then part.eventsCount else 0,
			#part.aggList
		)
	)
	return true, true
end

-- Flushing logic (runs exclusively on the background scheduler thread)
local function flushBridge(bridge: BindableEvent?, force: boolean)
	activeTransport = "bridge"
	activeMode = if bridge then "bridge" else "waiting_for_bridge"

	if not bridge then
		return
	end

	local part = currentPart
	if part == nil or part.version == 0 then
		return
	end

	-- Send early when the delta grows large, so one POST stays well below the app's body limit.
	local now = os.clock()
	local due = (now - lastFlushClock) >= config.BridgeFlushInterval or part.estimatedBytes >= config.MaxPartBytes
	if not force and not due then
		return
	end

	local wl = config.StudioWindowSec
	local ws = computeWindowStart(os.time(), wl)
	part.ws = ws
	part.wl = wl

	local seq = bridgePartSeq
	local okEnc, jsonOrErr = encodePartForWrite(part, true, seq)
	if not okEnc then
		stats.flushErrors += 1
		stats.lastError = "Bridge JSONEncode failed: " .. jsonOrErr
		return
	end

	-- Reset delta buffer before firing so any synchronous listener work starts clean
	bridgePartSeq += 1
	currentPart = createPart(ws, wl, bridgePartSeq)
	lastFlushClock = now

	local okFire, errFire = pcall(function()
		bridge:Fire(jsonOrErr)
	end)
	if not okFire then
		stats.flushErrors += 1
		stats.lastError = "Bridge Fire failed: " .. tostring(errFire)
		debugLog("Bridge Fire failed: " .. tostring(errFire))
		return
	end

	stats.flushes += 1
	debugLog(string.format("Bridge sent delta part=%d (%d bytes, %d events)", seq, #jsonOrErr, part.eventsCount))
end

local function flushDataStore(force: boolean)
	activeTransport = "datastore"

	local nowClock = os.clock()
	if (not metaState.loaded) or ((nowClock - metaState.lastFetchClock) >= META_REFRESH_SEC) then
		refreshMeta()
	end

	activeMode = metaState.mode

	if metaState.mode ~= "normal" and metaState.mode ~= "degraded" then
		-- DataStore transport off/paused: do not write and do not keep stale closed parts
		if #pendingClosedParts > 0 then
			table.clear(pendingClosedParts)
		end
		local part = currentPart
		if part then
			local wl = getEffectiveWindowSec("datastore")
			local ws = computeWindowStart(os.time(), wl)
			if part.ws ~= ws then
				currentPart = createPart(ws, wl, 0)
			elseif part.lastWrittenVersion > 0 then
				-- This key is already stored: if writing resumes, continue in part+1 instead of
				-- rewriting it with reused row indices.
				currentPart = createPart(ws, wl, part.partNum + 1)
			else
				clearRawEventsInPart(part)
			end
		end
		return
	end

	local includeEvents = (metaState.mode == "normal")
	local wl = getEffectiveWindowSec("datastore")
	local nowWs = computeWindowStart(os.time(), wl)

	-- 0. normal <-> degraded: a part keeps the events policy it was created with. Close it
	-- and continue in part+1, so a key that holds raw rows is never rewritten with e = [].
	local part = currentPart
	if part ~= nil and part.includeEvents ~= includeEvents then
		if part.version > 0 then
			if part.version > part.lastWrittenVersion then
				enqueueClosedPart(part, false)
			end
			currentPart = createPart(part.ws, part.wl, part.partNum + 1)
		else
			part.includeEvents = includeEvents
		end
		part = currentPart
	end

	-- 1. Check for window boundary rollover
	if part ~= nil and part.ws ~= nowWs then
		if part.version > part.lastWrittenVersion then
			enqueueClosedPart(part, false)
		end
		currentPart = createPart(nowWs, wl, 0)
		part = currentPart
	elseif part ~= nil and part.wl ~= wl and part.version == 0 then
		part.wl = wl
		part.ws = nowWs
	end

	local flushInterval =
		math.max(MIN_DATASTORE_FLUSH_SEC, if IS_STUDIO then config.FlushIntervalStudio else config.FlushIntervalLive)

	-- Respect backoff after a failed write (retry at next flush interval, not in a tight loop)
	if os.clock() < nextWriteRetryClock then
		return
	end

	-- 2. Drain any pending closed parts (window rollover / size rollover)
	while #pendingClosedParts > 0 and not shuttingDown do
		local closedPart = pendingClosedParts[1]
		if (os.clock() - closedPart.lastWriteClock) < MIN_DATASTORE_FLUSH_SEC then
			-- Same key was written moments ago (e.g. right before the window ended): wait a tick.
			return
		end
		local attempted, succeeded = writePartToDataStore(closedPart)
		if not attempted then
			-- Low budget: retry on next tick
			return
		end
		if not succeeded then
			-- Failed write: back off until next flush interval
			local failNow = os.clock()
			lastFlushClock = failNow
			nextWriteRetryClock = failNow + flushInterval
			return
		end
		table.remove(pendingClosedParts, 1)
		lastFlushClock = os.clock()
	end

	-- 3. Check if current part needs a write (size rollover, interval elapsed, or manual Flush)
	part = currentPart
	if part == nil or part.version <= part.lastWrittenVersion then
		return
	end

	local sizeExceeded = includeEvents and (part.estimatedBytes >= config.MaxPartBytes)
	local intervalElapsed = (os.clock() - lastFlushClock) >= flushInterval

	if not (force or sizeExceeded or intervalElapsed) then
		return
	end
	if (os.clock() - part.lastWriteClock) < MIN_DATASTORE_FLUSH_SEC then
		return
	end

	-- Check budget before deciding to detach on size rollover
	if not hasWriteBudget() then
		debugLog("Deferring flush: write budget below reserve.")
		return
	end

	-- Encode once to get exact byte size
	local okEnc, jsonOrErr = encodePartForWrite(part, includeEvents, nil)
	if not okEnc then
		stats.flushErrors += 1
		stats.lastError = "JSONEncode failed: " .. jsonOrErr
		lastFlushClock = os.clock()
		return
	end

	local snapEvents = part.eventsCount
	-- estimatedBytes is forced to the hard limit when the encoder had to trim raw rows.
	local mustRollover = includeEvents
		and (#jsonOrErr >= config.MaxPartBytes or sizeExceeded or part.estimatedBytes >= HARD_MAX_VALUE_BYTES)
	if mustRollover then
		-- Detach closing part and immediately open part+1 in the same window
		-- so any Log* arriving during SetAsync goes into the new part.
		local closingPart = part
		currentPart = createPart(closingPart.ws, closingPart.wl, closingPart.partNum + 1)

		local scope = getScopeForWindow(closingPart.ws)
		local okStore, storeOrErr = getDataStoreHandle(scope)
		if not okStore then
			handleDataStoreError("GetDataStore(" .. scope .. ")", storeOrErr)
			enqueueClosedPart(closingPart, true)
			local failNow = os.clock()
			lastFlushClock = failNow
			nextWriteRetryClock = failNow + flushInterval
			return
		end

		local key = string.format("%d_%s_%d", closingPart.ws, SID, closingPart.partNum)
		inFlightClosingPart = closingPart
		local okSet, errSet = pcall(function()
			(storeOrErr :: GlobalDataStore):SetAsync(key, jsonOrErr)
		end)
		inFlightClosingPart = nil
		local doneNow = os.clock()
		lastFlushClock = doneNow
		closingPart.lastWriteClock = doneNow
		if not okSet then
			handleDataStoreError("SetAsync(" .. scope .. "/" .. key .. ")", errSet)
			enqueueClosedPart(closingPart, true)
			nextWriteRetryClock = doneNow + flushInterval
			return
		end

		stats.flushes += 1
		debugLog(
			string.format(
				"Rolled over & wrote %s/%s (%d bytes); started part %d",
				scope,
				key,
				#jsonOrErr,
				closingPart.partNum + 1
			)
		)
		return
	end

	-- Normal rewrite of the same part key
	local snapPart = part
	local snapVersion = part.version
	local scope = getScopeForWindow(snapPart.ws)
	local okStore, storeOrErr = getDataStoreHandle(scope)
	if not okStore then
		handleDataStoreError("GetDataStore(" .. scope .. ")", storeOrErr)
		local failNow = os.clock()
		lastFlushClock = failNow
		nextWriteRetryClock = failNow + flushInterval
		return
	end

	local key = string.format("%d_%s_%d", snapPart.ws, SID, snapPart.partNum)
	local okSet, errSet = pcall(function()
		(storeOrErr :: GlobalDataStore):SetAsync(key, jsonOrErr)
	end)
	local doneNow = os.clock()
	lastFlushClock = doneNow
	if not okSet then
		handleDataStoreError("SetAsync(" .. scope .. "/" .. key .. ")", errSet)
		nextWriteRetryClock = doneNow + flushInterval
		return
	end

	if snapVersion > snapPart.lastWrittenVersion then
		snapPart.lastWrittenVersion = snapVersion
	end
	if includeEvents and snapEvents > snapPart.writtenEvents then
		snapPart.writtenEvents = snapEvents
	end
	snapPart.lastWriteClock = doneNow
	stats.flushes += 1
	debugLog(
		string.format(
			"Wrote DataStore %s/%s (%d bytes, %d events)",
			scope,
			key,
			#jsonOrErr,
			if includeEvents then snapPart.eventsCount else 0
		)
	)
end

local function schedulerStep()
	local transport, bridge = resolveTransport()
	local force = flushRequested
	flushRequested = false

	if transport == "off" then
		activeTransport = "off"
		activeMode = "off"
		return
	end

	if transport == "bridge" then
		flushBridge(bridge, force)
	else
		flushDataStore(force)
	end
end

local function startScheduler()
	task.spawn(function()
		-- In Studio "auto" mode, give the Studio bridge plugin a brief moment to create
		-- ServerStorage.CombatTelemetryBridge before falling back to DataStore _meta read.
		if IS_STUDIO and config.Transport == "auto" then
			task.wait(0.5)
		end

		while not shuttingDown do
			local ok, err = pcall(schedulerStep)
			if not ok then
				stats.flushErrors += 1
				stats.lastError = "Scheduler error: " .. tostring(err)
				debugLog("Scheduler error: " .. tostring(err))
			end
			if shuttingDown then
				break
			end
			task.wait(SCHEDULER_TICK_SEC)
		end
	end)
end

local function handleBindToClose()
	shuttingDown = true

	local transport, bridge = resolveTransport()
	if transport == "off" then
		return
	end

	if transport == "bridge" then
		if bridge then
			pcall(flushBridge, bridge, true)
		end
		return
	end

	-- DataStore final best-effort flush, single attempt, bounded to ~2.5s
	if metaState.mode ~= "normal" and metaState.mode ~= "degraded" then
		return
	end

	local toWrite: { PartState } = {}
	if inFlightClosingPart ~= nil then
		-- Its rollover write may still fail; one more attempt costs little at shutdown.
		table.insert(toWrite, inFlightClosingPart)
	end
	for _, p in ipairs(pendingClosedParts) do
		table.insert(toWrite, p)
	end
	table.clear(pendingClosedParts)

	local part = currentPart
	if part ~= nil and part.version > part.lastWrittenVersion then
		table.insert(toWrite, part)
	end

	if #toWrite == 0 then
		return
	end

	local startClock = os.clock()
	local done = false

	task.spawn(function()
		for _, p in ipairs(toWrite) do
			if (os.clock() - startClock) >= (BIND_TO_CLOSE_TIMEOUT_SEC - 0.25) then
				break
			end
			local attempted = writePartToDataStore(p)
			if not attempted then
				-- Budget below reserve; stop immediately
				break
			end
		end
		done = true
	end)

	while (not done) and ((os.clock() - startClock) < BIND_TO_CLOSE_TIMEOUT_SEC) do
		task.wait(0.05)
	end
end

-- Core event recording (O(1), non-yielding)
local function recordEvent(
	eventType: number,
	attacker: Instance?,
	defender: Instance?,
	weaponName: string,
	damage: number,
	metadata: any
)
	if not IS_SERVER then
		if not warnedClient then
			warnedClient = true
			warn(LOG_PREFIX .. "CombatTelemetry is server-only; ignoring client calls.")
		end
		return
	end

	if not initialized then
		-- Auto-initialize with defaults on first Log* call
		initialized = true
		lastFlushClock = os.clock()
		local initTransport = resolveTransport()
		activeTransport = initTransport
		activeMode = if initTransport == "off" then "off" elseif initTransport == "bridge" then "bridge" else "pending"
		startScheduler()
		pcall(function()
			game:BindToClose(handleBindToClose)
		end)
	end

	if config.Transport == "off" then
		return
	end

	if #weaponName > MAX_WEAPON_NAME_LEN then
		weaponName = string.sub(weaponName, 1, MAX_WEAPON_NAME_LEN)
	end

	local attackerPingMs = getActorPingMs(attacker)
	local defenderPingMs = if defender ~= nil then getActorPingMs(defender) else -1
	local distanceStuds = resolveDistanceStuds(attacker, defender, metadata)
	local attackerIdx = getActorIdx(attacker)
	local defenderIdx = if defender ~= nil then getActorIdx(defender) else 0

	local part = ensureCurrentPart()
	-- Compared on the values that are serialized (integer ms, distance rounded to 0.1), with the
	-- part's own limits, so the app reproduces this decision exactly from the row and "lim".
	local isAnomalous = (eventType == EVENT_HIT_REJECTED)
		or (distanceStuds > part.limDistanceStuds)
		or (attackerPingMs > part.limPingMs)
		or (defenderPingMs > part.limPingMs)
	if part.version == 0 then
		part.t0 = nowUnixMillis()
		part.t0Clock = os.clock()
	end
	local weaponIdx = internWeapon(part, weaponName)
	local agg = getOrCreateAggRow(part, weaponIdx)

	-- Update exact counters (never sampled)
	-- [weaponIdx, swings, confirmed, rejected, parrySuccess, parryFail, damageSum, pingSum, pingCount, distSum, distCount, anomalies]
	if eventType == EVENT_HIT_ATTEMPT then
		agg[2] += 1
	elseif eventType == EVENT_HIT_CONFIRMED then
		agg[3] += 1
		agg[7] = round1(agg[7] + damage)
	elseif eventType == EVENT_HIT_REJECTED then
		agg[4] += 1
	elseif eventType == EVENT_PARRY_SUCCESS then
		agg[5] += 1
	elseif eventType == EVENT_PARRY_FAIL then
		agg[6] += 1
	end

	-- pingSum / pingCount over attacker and defender pings >= 0 of HIT_* events
	if eventType == EVENT_HIT_ATTEMPT or eventType == EVENT_HIT_CONFIRMED or eventType == EVENT_HIT_REJECTED then
		if attackerPingMs >= 0 then
			agg[8] += attackerPingMs
			agg[9] += 1
		end
		if defenderPingMs >= 0 then
			agg[8] += defenderPingMs
			agg[9] += 1
		end
	end

	-- distSum / distCount over HIT_CONFIRMED / HIT_REJECTED with distance >= 0
	if (eventType == EVENT_HIT_CONFIRMED or eventType == EVENT_HIT_REJECTED) and distanceStuds >= 0 then
		agg[10] = round1(agg[10] + distanceStuds)
		agg[11] += 1
	end

	if isAnomalous then
		agg[12] += 1
	end

	stats.eventsLogged += 1
	part.version += 1

	-- Determine whether to keep the raw event row
	local transport = resolveTransport()
	if not part.includeEvents or (transport == "datastore" and metaState.loaded and metaState.mode ~= "normal") then
		-- In degraded / paused / off DataStore modes, do not buffer raw events
		return
	end

	local sampleRate = getEffectiveSampleRate()
	part.sample = sampleRate

	local isParry = (eventType == EVENT_PARRY_SUCCESS) or (eventType == EVENT_PARRY_FAIL)
	local keepRaw = isAnomalous or isParry or (sampleRate >= 1) or (sampleRate > 0 and math.random() < sampleRate)

	if not keepRaw then
		return
	end

	local dtMs = math.max(0, math.floor((os.clock() - part.t0Clock) * 1000))
	local matchIdx = internMatch(part, currentMatchId)
	local metaJson = encodeMetadata(metadata)

	local eventRow = {
		dtMs,
		eventType,
		weaponIdx,
		damage,
		attackerPingMs,
		defenderPingMs,
		distanceStuds,
		attackerIdx,
		defenderIdx,
		matchIdx,
		metaJson,
	}

	-- Bounded buffer: when full, drop the NEW event (never the oldest). Each part
	-- is rewritten in place on every flush and the app deduplicates raw events
	-- by (batch key, row index), so rows already written must keep their index.
	-- Exact counters were already updated above, so only raw detail is lost.
	if part.eventsCount >= config.MaxBufferedEvents then
		part.dropped += 1
		stats.eventsDropped += 1
		return
	end

	part.eventsTail += 1
	part.events[part.eventsTail] = eventRow
	part.eventsCount += 1
	part.estimatedBytes += 52 + #metaJson
	stats.eventsKept += 1
end

-- Public API
local CombatTelemetry = {}

local function applyConfig(userConfig: Config)
	if (userConfig.ApiKey ~= nil or userConfig.Endpoint ~= nil) and not warnedLegacyFields then
		warnedLegacyFields = true
		warn(
			LOG_PREFIX
				.. "Config fields ApiKey and Endpoint are ignored (no HTTP requests are made from the game; telemetry uses DataStore / Studio bridge)."
		)
	end

	if type(userConfig.DataStoreName) == "string" and #userConfig.DataStoreName > 0 then
		if userConfig.DataStoreName ~= config.DataStoreName then
			config.DataStoreName = userConfig.DataStoreName
			table.clear(dataStoreCache)
			metaState.loaded = false
			metaState.lastFetchClock = -1e9
		end
	end

	if userConfig.Transport ~= nil then
		if
			userConfig.Transport == "auto"
			or userConfig.Transport == "datastore"
			or userConfig.Transport == "bridge"
			or userConfig.Transport == "off"
		then
			config.Transport = userConfig.Transport
		else
			warnRateLimited(
				"bad_transport",
				"Invalid Transport '" .. tostring(userConfig.Transport) .. "'; keeping '" .. config.Transport .. "'."
			)
		end
	end

	if isFiniteNumber(userConfig.NormalEventSampleRate) then
		config.NormalEventSampleRate = math.clamp(userConfig.NormalEventSampleRate :: number, 0, 1)
	end

	if isFiniteNumber(userConfig.LiveWindowSec) and (userConfig.LiveWindowSec :: number) >= 60 then
		config.LiveWindowSec = math.floor(userConfig.LiveWindowSec :: number)
	end

	if isFiniteNumber(userConfig.StudioWindowSec) and (userConfig.StudioWindowSec :: number) >= 30 then
		config.StudioWindowSec = math.floor(userConfig.StudioWindowSec :: number)
	end

	if
		isFiniteNumber(userConfig.FlushIntervalLive)
		and (userConfig.FlushIntervalLive :: number) >= MIN_DATASTORE_FLUSH_SEC
	then
		config.FlushIntervalLive = userConfig.FlushIntervalLive :: number
	end

	if
		isFiniteNumber(userConfig.FlushIntervalStudio)
		and (userConfig.FlushIntervalStudio :: number) >= MIN_DATASTORE_FLUSH_SEC
	then
		config.FlushIntervalStudio = userConfig.FlushIntervalStudio :: number
	end

	if isFiniteNumber(userConfig.BridgeFlushInterval) and (userConfig.BridgeFlushInterval :: number) >= 0.5 then
		config.BridgeFlushInterval = userConfig.BridgeFlushInterval :: number
	end

	if isFiniteNumber(userConfig.MaxBufferedEvents) and (userConfig.MaxBufferedEvents :: number) >= 1 then
		config.MaxBufferedEvents = math.floor(userConfig.MaxBufferedEvents :: number)
	end

	if isFiniteNumber(userConfig.MaxPartBytes) and (userConfig.MaxPartBytes :: number) >= 4096 then
		config.MaxPartBytes = math.min(math.floor(userConfig.MaxPartBytes :: number), HARD_MAX_VALUE_BYTES)
	end

	if isFiniteNumber(userConfig.AnomalyPingMs) and (userConfig.AnomalyPingMs :: number) >= 20 then
		config.AnomalyPingMs = math.min(math.floor(userConfig.AnomalyPingMs :: number), 2000)
	end

	if isFiniteNumber(userConfig.AnomalyDistanceStuds) and (userConfig.AnomalyDistanceStuds :: number) >= 1 then
		config.AnomalyDistanceStuds = round1(math.min(userConfig.AnomalyDistanceStuds :: number, 500))
	end

	if type(userConfig.GetPosition) == "function" then
		config.GetPosition = userConfig.GetPosition
	end

	if type(userConfig.Debug) == "boolean" then
		config.Debug = userConfig.Debug
	end
end

function CombatTelemetry.Init(userConfig: Config?)
	pcall(function()
		if not IS_SERVER then
			if not warnedClient then
				warnedClient = true
				warn(LOG_PREFIX .. "CombatTelemetry is server-only; Init ignored on client.")
			end
			return
		end

		if userConfig ~= nil then
			if type(userConfig) == "table" then
				if not explicitlyInitialized then
					applyConfig(userConfig)
				elseif (userConfig.ApiKey ~= nil or userConfig.Endpoint ~= nil) and not warnedLegacyFields then
					warnedLegacyFields = true
					warn(
						LOG_PREFIX
							.. "Config fields ApiKey and Endpoint are ignored (no HTTP requests are made from the game; telemetry uses DataStore / Studio bridge)."
					)
				end
			else
				warnRateLimited("bad_init_config", "Init(config) expected a table or nil.")
			end
		end

		explicitlyInitialized = true

		if initialized then
			debugLog("Init called again (already initialized; idempotent no-op).")
			return
		end

		initialized = true
		lastFlushClock = os.clock()
		local transport = resolveTransport()
		activeTransport = transport
		activeMode = if transport == "off" then "off" elseif transport == "bridge" then "bridge" else "pending"

		startScheduler()
		pcall(function()
			game:BindToClose(handleBindToClose)
		end)

		debugLog(
			string.format(
				"Initialized (sid=%s, src=%s, transport=%s, ds=%s)",
				SID,
				SRC,
				config.Transport,
				config.DataStoreName
			)
		)
	end)
end

function CombatTelemetry.LogHit(
	attacker: Player,
	defender: Player | Model,
	weaponName: string,
	damage: number,
	confirmed: boolean,
	metadata: ({ [string]: any } | string)?
)
	pcall(function()
		if not isActor(attacker) then
			warnRateLimited("bad_hit_attacker", "LogHit: attacker must be a Player or Model.")
			return
		end
		if not isActor(defender) then
			warnRateLimited("bad_hit_defender", "LogHit: defender must be a Player or Model.")
			return
		end
		if type(weaponName) ~= "string" or #weaponName == 0 then
			warnRateLimited("bad_hit_weapon", "LogHit: weaponName must be a non-empty string.")
			return
		end
		if not isFiniteNumber(damage) then
			warnRateLimited("bad_hit_damage", "LogHit: damage must be a finite number.")
			return
		end
		if type(confirmed) ~= "boolean" then
			warnRateLimited("bad_hit_confirmed", "LogHit: confirmed must be a boolean.")
			return
		end

		local resolvedMeta: any = metadata
		if not confirmed and type(metadata) == "string" and #metadata > 0 then
			resolvedMeta = { reason = metadata }
		end

		local eventType = if confirmed then EVENT_HIT_CONFIRMED else EVENT_HIT_REJECTED
		recordEvent(eventType, attacker, defender, weaponName, damage, resolvedMeta)
	end)
end

function CombatTelemetry.LogParry(
	defender: Player,
	attacker: Player | Model,
	weaponName: string,
	success: boolean,
	metadata: ({ [string]: any } | number)?
)
	pcall(function()
		if not isActor(defender) then
			warnRateLimited("bad_parry_defender", "LogParry: defender must be a Player or Model.")
			return
		end
		if not isActor(attacker) then
			warnRateLimited("bad_parry_attacker", "LogParry: attacker must be a Player or Model.")
			return
		end
		if type(weaponName) ~= "string" or #weaponName == 0 then
			warnRateLimited("bad_parry_weapon", "LogParry: weaponName must be a non-empty string.")
			return
		end
		if type(success) ~= "boolean" then
			warnRateLimited("bad_parry_success", "LogParry: success must be a boolean.")
			return
		end

		local resolvedMeta: any = metadata
		if isFiniteNumber(metadata) then
			resolvedMeta = { timingOffsetMs = metadata }
		end

		local eventType = if success then EVENT_PARRY_SUCCESS else EVENT_PARRY_FAIL
		recordEvent(eventType, attacker, defender, weaponName, 0, resolvedMeta)
	end)
end

function CombatTelemetry.LogAttempt(attacker: Player, weaponName: string, metadata: { [string]: any }?)
	pcall(function()
		if not isActor(attacker) then
			warnRateLimited("bad_attempt_attacker", "LogAttempt: attacker must be a Player or Model.")
			return
		end
		if type(weaponName) ~= "string" or #weaponName == 0 then
			warnRateLimited("bad_attempt_weapon", "LogAttempt: weaponName must be a non-empty string.")
			return
		end

		recordEvent(EVENT_HIT_ATTEMPT, attacker, nil, weaponName, 0, metadata)
	end)
end

function CombatTelemetry.SetMatchId(matchId: string?)
	pcall(function()
		if matchId == nil then
			currentMatchId = DEFAULT_MATCH_ID
			return
		end
		if type(matchId) ~= "string" or #matchId == 0 then
			warnRateLimited("bad_match_id", "SetMatchId: expected a non-empty string or nil.")
			return
		end
		if #matchId > MAX_MATCH_ID_LEN then
			currentMatchId = string.sub(matchId, 1, MAX_MATCH_ID_LEN)
		else
			currentMatchId = matchId
		end
	end)
end

function CombatTelemetry.Flush()
	pcall(function()
		if not IS_SERVER or config.Transport == "off" then
			return
		end
		if not initialized then
			CombatTelemetry.Init(nil)
		end
		flushRequested = true
	end)
end

function CombatTelemetry.GetStats(): Stats
	local ok, result = pcall(function(): Stats
		local transport = if initialized then activeTransport else (resolveTransport())
		return {
			eventsLogged = stats.eventsLogged,
			eventsKept = stats.eventsKept,
			eventsDropped = stats.eventsDropped,
			flushes = stats.flushes,
			flushErrors = stats.flushErrors,
			lastError = stats.lastError,
			transport = transport,
			mode = activeMode,
			bufferedEvents = if currentPart then currentPart.eventsCount else 0,
			sessionId = SID,
		}
	end)
	if ok and result then
		return result
	end
	return {
		eventsLogged = 0,
		eventsKept = 0,
		eventsDropped = 0,
		flushes = 0,
		flushErrors = 0,
		lastError = "GetStats failed",
		transport = "off",
		mode = "error",
		bufferedEvents = 0,
		sessionId = SID,
	}
end

return CombatTelemetry
