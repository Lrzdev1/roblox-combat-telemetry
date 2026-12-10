--!nonstrict
-- Minimal mocks of the Roblox engine APIs used by sdk-luau/CombatTelemetry.lua, plus a fake clock and a
-- cooperative task scheduler. Scenarios drive everything through the global `H`.

H = {
	now = 1765209600 + 7 * 60, -- 2025-12-08 16:07 UTC-ish; scenarios may change it before loading the SDK
	isStudio = false,
	budget = 100,
	meta = nil, -- value returned by GetAsync("_meta") in scope "global"
	failWrites = false,
	noStandardWrite = false,
	writes = {}, -- { scope, key, value, t }
	store = {}, -- ["scope/key"] = value (latest)
	bridgeFires = {}, -- JSON strings fired through the Studio bridge
	warnings = {},
	prints = {},
	players = {},
	closeHandlers = {},
	threads = {},
	failures = {},
}

---------------------------------------------------------------------------------------------------- time
local realOs = os
os = setmetatable({
	time = function(t)
		if t ~= nil then
			return realOs.time(t)
		end
		return math.floor(H.now)
	end,
	clock = function()
		return H.now
	end,
	date = realOs.date,
	difftime = realOs.difftime,
}, { __index = realOs })

DateTime = {
	now = function()
		return { UnixTimestampMillis = math.floor(H.now * 1000), UnixTimestamp = math.floor(H.now) }
	end,
}

tick = function()
	return H.now
end

warn = function(...)
	local parts = {}
	for i = 1, select("#", ...) do
		table.insert(parts, tostring((select(i, ...))))
	end
	table.insert(H.warnings, table.concat(parts, " "))
end

local realPrint = print
print = function(...)
	local parts = {}
	for i = 1, select("#", ...) do
		table.insert(parts, tostring((select(i, ...))))
	end
	table.insert(H.prints, table.concat(parts, " "))
end
H.realPrint = realPrint

---------------------------------------------------------------------------------------------------- task
local function resume(co, ...)
	local ok, err = coroutine.resume(co, ...)
	if not ok then
		table.insert(H.failures, debug.traceback(co, tostring(err)))
	end
end

task = {}

function task.spawn(f, ...)
	local co = type(f) == "thread" and f or coroutine.create(f)
	resume(co, ...)
	return co
end

function task.defer(f, ...)
	local co = type(f) == "thread" and f or coroutine.create(f)
	table.insert(H.threads, { co = co, wake = H.now, args = table.pack(...) })
	return co
end

function task.delay(d, f, ...)
	local co = type(f) == "thread" and f or coroutine.create(f)
	table.insert(H.threads, { co = co, wake = H.now + (d or 0), args = table.pack(...) })
	return co
end

function task.wait(d)
	d = math.max(d or 0, 1 / 60)
	local co = coroutine.running()
	assert(coroutine.isyieldable(), "task.wait called from a non-yieldable context")
	local started = H.now
	table.insert(H.threads, { co = co, wake = H.now + d, args = nil, started = started })
	coroutine.yield()
	return H.now - started
end

function task.cancel(co)
	for i = #H.threads, 1, -1 do
		if H.threads[i].co == co then
			table.remove(H.threads, i)
		end
	end
end

-- Runs every due thread until `seconds` of fake time have passed.
function H.advance(seconds)
	local target = H.now + seconds
	while true do
		local bestIndex, best = nil, nil
		for i, t in ipairs(H.threads) do
			if t.wake <= target and (best == nil or t.wake < best.wake) then
				bestIndex, best = i, t
			end
		end
		if not best then
			break
		end
		table.remove(H.threads, bestIndex)
		H.now = math.max(H.now, best.wake)
		if coroutine.status(best.co) == "suspended" then
			if best.args then
				resume(best.co, table.unpack(best.args, 1, best.args.n))
			else
				resume(best.co, H.now - (best.started or H.now))
			end
		end
	end
	H.now = target
end

---------------------------------------------------------------------------------------------------- values
local V3 = {}
V3.__index = function(v, k)
	if k == "Magnitude" then
		return math.sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z)
	end
	return nil
end
V3.__sub = function(a, b)
	return Vector3.new(a.X - b.X, a.Y - b.Y, a.Z - b.Z)
end
Vector3 = {
	new = function(x, y, z)
		return setmetatable({ X = x or 0, Y = y or 0, Z = z or 0 }, V3)
	end,
}

local CF = {}
CF.__index = CF
CFrame = {
	new = function(x, y, z)
		local pos = if type(x) == "table" and getmetatable(x) == V3 then x else Vector3.new(x or 0, y or 0, z or 0)
		return setmetatable({ Position = pos }, CF)
	end,
}

Random = {
	new = function(seed)
		local state = seed or 1
		local function nextUnit()
			state = (state * 1103515245 + 12345) % 2147483648
			return state / 2147483648
		end
		return {
			NextNumber = function(_, a, b)
				a = a or 0
				b = b or 1
				return a + (b - a) * nextUnit()
			end,
			NextInteger = function(_, a, b)
				return a + math.floor((b - a + 1) * nextUnit())
			end,
		}
	end,
}

local function makeEnumItem(enumName, name)
	return { Name = name, EnumType = enumName, __isEnumItem = true }
end

local dataStoreRequestType = {
	GetAsync = makeEnumItem("DataStoreRequestType", "GetAsync"),
	SetIncrementAsync = makeEnumItem("DataStoreRequestType", "SetIncrementAsync"),
	UpdateAsync = makeEnumItem("DataStoreRequestType", "UpdateAsync"),
	StandardWrite = makeEnumItem("DataStoreRequestType", "StandardWrite"),
	StandardRead = makeEnumItem("DataStoreRequestType", "StandardRead"),
}
Enum = {
	DataStoreRequestType = setmetatable({}, {
		__index = function(_, k)
			if k == "StandardWrite" and H.noStandardWrite then
				error("StandardWrite is not a valid member of \"Enum.DataStoreRequestType\"", 2)
			end
			local item = dataStoreRequestType[k]
			if item == nil then
				error(tostring(k) .. " is not a valid member of \"Enum.DataStoreRequestType\"", 2)
			end
			return item
		end,
	}),
}

---------------------------------------------------------------------------------------------------- instances
local function Signal()
	local s = { handlers = {} }
	function s:Connect(fn)
		table.insert(self.handlers, fn)
		local connection = { Connected = true }
		function connection.Disconnect()
			connection.Connected = false
			for i, h in ipairs(s.handlers) do
				if h == fn then
					table.remove(s.handlers, i)
					break
				end
			end
		end
		return connection
	end
	s.Once = s.Connect
	function s:Fire(...)
		for _, h in ipairs(table.clone(self.handlers)) do
			task.spawn(h, ...)
		end
	end
	return s
end
H.Signal = Signal

local Methods = {}

function Methods:IsA(className)
	if className == "Instance" or self.ClassName == className then
		return true
	end
	if className == "BasePart" and (self.ClassName == "Part" or self.ClassName == "MeshPart") then
		return true
	end
	if className == "PVInstance" and (self.ClassName == "Model" or self.ClassName == "Part") then
		return true
	end
	return false
end

function Methods:FindFirstChild(name)
	return rawget(self, "__children")[name]
end

function Methods:FindFirstChildOfClass(className)
	for _, child in pairs(rawget(self, "__children")) do
		if child.ClassName == className then
			return child
		end
	end
	return nil
end

function Methods:FindFirstChildWhichIsA(className)
	for _, child in pairs(rawget(self, "__children")) do
		if child:IsA(className) then
			return child
		end
	end
	return nil
end

function Methods:GetAttribute(name)
	return rawget(self, "__attrs")[name]
end

function Methods:SetAttribute(name, value)
	rawget(self, "__attrs")[name] = value
end

function Methods:GetNetworkPing()
	return rawget(self, "__ping") or 0
end

function Methods:IsDescendantOf()
	return true
end

function Methods:GetFullName()
	return self.Name
end

local InstanceMT = {
	__index = function(self, k)
		local m = Methods[k]
		if m ~= nil then
			return m
		end
		return rawget(self, "__children")[k]
	end,
	__tostring = function(self)
		return self.Name
	end,
}

function H.instance(className, props)
	local inst = props or {}
	inst.ClassName = className
	inst.Name = inst.Name or className
	inst.__isInstance = true
	inst.__children = inst.__children or {}
	inst.__attrs = inst.__attrs or {}
	return setmetatable(inst, InstanceMT)
end

local realTypeof = typeof
typeof = function(v)
	if type(v) == "table" then
		if rawget(v, "__isInstance") then
			return "Instance"
		end
		if getmetatable(v) == V3 then
			return "Vector3"
		end
		if getmetatable(v) == CF then
			return "CFrame"
		end
		if rawget(v, "__isEnumItem") then
			return "EnumItem"
		end
	end
	return realTypeof(v)
end

function H.character(name, position)
	local root = H.instance("Part", { Name = "HumanoidRootPart", Position = position })
	local humanoid = H.instance("Humanoid", { Name = "Humanoid", Health = 100 })
	local model = H.instance("Model", { Name = name, PrimaryPart = root })
	model.__children.HumanoidRootPart = root
	model.__children.Humanoid = humanoid
	return model
end

function H.player(name, pingSeconds, position)
	local p = H.instance("Player", {
		Name = name,
		DisplayName = name,
		UserId = 1000 + #H.players + 1,
		Character = H.character(name, position or Vector3.new(0, 0, 0)),
		__ping = pingSeconds or 0.05,
	})
	table.insert(H.players, p)
	return p
end

function H.npc(name, position)
	return H.character(name, position or Vector3.new(0, 0, 0))
end

---------------------------------------------------------------------------------------------------- services
local function makeStore(name, scope)
	local store = { Name = name, Scope = scope or "global" }
	function store:SetAsync(key, value)
		if coroutine.isyieldable() then
			task.wait(0.05)
		end
		if H.failWrites then
			error("502: simulated DataStore failure")
		end
		H.store[self.Scope .. "/" .. key] = value
		table.insert(H.writes, { scope = self.Scope, key = key, value = value, t = H.now })
		return "version"
	end
	function store:GetAsync(key)
		if coroutine.isyieldable() then
			task.wait(0.05)
		end
		if self.Scope == "global" and key == "_meta" then
			if H.failMetaReads then
				error("503: simulated transient _meta read failure")
			end
			return H.meta
		end
		return H.store[self.Scope .. "/" .. key]
	end
	return store
end

local DataStoreService = H.instance("DataStoreService")
function DataStoreService:GetDataStore(name, scope)
	assert(type(name) == "string" and #name <= 50, "invalid data store name")
	assert(scope == nil or (type(scope) == "string" and #scope <= 50), "invalid scope")
	return makeStore(name, scope)
end
function DataStoreService:GetRequestBudgetForRequestType(enumItem)
	assert(type(enumItem) == "table" and enumItem.__isEnumItem, "expected an EnumItem")
	return H.budget
end

local HttpService = H.instance("HttpService", { HttpEnabled = false })
function HttpService:JSONEncode(v)
	return __json_encode(v)
end
function HttpService:JSONDecode(s)
	return __json_decode(s)
end
local guidCounter = 0
function HttpService:GenerateGUID(wrap)
	guidCounter += 1
	local hex = string.format("%08X%04X%04X%04X%012X", 0xDEADBEEF, guidCounter, 0x4ABC, 0x8DEF, 0x1234567 + guidCounter)
	local guid = string.format("%s-%s-%s-%s-%s", hex:sub(1, 8), hex:sub(9, 12), hex:sub(13, 16), hex:sub(17, 20), hex:sub(21, 32))
	if wrap == false then
		return guid
	end
	return "{" .. guid .. "}"
end

local RunService = H.instance("RunService", { Heartbeat = Signal(), Stepped = Signal() })
function RunService:IsStudio()
	return H.isStudio
end
function RunService:IsServer()
	return true
end
function RunService:IsClient()
	return false
end
function RunService:IsRunning()
	return true
end
function RunService:IsEdit()
	return false
end

local Players = H.instance("Players", { PlayerAdded = Signal(), PlayerRemoving = Signal() })
function Players:GetPlayers()
	return table.clone(H.players)
end

local ServerStorage = H.instance("ServerStorage")

function H.enableBridge()
	local bridge = H.instance("BindableEvent", { Name = "CombatTelemetryBridge", Event = Signal() })
	function bridge:Fire(payload)
		table.insert(H.bridgeFires, payload)
	end
	bridge.__attrs.AppUrl = "http://localhost:7878"
	ServerStorage.__children.CombatTelemetryBridge = bridge
	return bridge
end

local services = {
	DataStoreService = DataStoreService,
	HttpService = HttpService,
	RunService = RunService,
	Players = Players,
	ServerStorage = ServerStorage,
	ReplicatedStorage = H.instance("ReplicatedStorage"),
	ServerScriptService = H.instance("ServerScriptService"),
}

game = H.instance("DataModel", { PlaceId = 123456, PlaceVersion = 42, JobId = "" })
function game:GetService(name)
	local s = services[name]
	if s == nil then
		error("unknown service " .. tostring(name))
	end
	return s
end
function game:BindToClose(fn)
	table.insert(H.closeHandlers, fn)
end
workspace = H.instance("Workspace")

---------------------------------------------------------------------------------------------------- harness helpers
function H.loadSdk()
	local chunk = __load_sdk()
	local module
	local co = coroutine.create(function()
		module = chunk()
	end)
	resume(co)
	assert(module ~= nil, "SDK did not return a module (it may have yielded or errored at load time)")
	return module
end

-- Runs `fn` inside a coroutine (game scripts can yield), then lets the scheduler settle.
function H.run(fn)
	task.spawn(fn)
end

function H.shutdown(maxSeconds)
	for _, handler in ipairs(H.closeHandlers) do
		task.spawn(handler)
	end
	H.advance(maxSeconds or 30)
end

function H.decodeWrites(scopePrefix)
	local out = {}
	for _, w in ipairs(H.writes) do
		if scopePrefix == nil or string.sub(w.scope, 1, #scopePrefix) == scopePrefix then
			assert(type(w.value) == "string", "SDK must store the JSON string, got " .. type(w.value))
			table.insert(out, { scope = w.scope, key = w.key, t = w.t, raw = w.value, batch = __json_decode(w.value) })
		end
	end
	return out
end

-- Latest value per key (what Open Cloud would serve to the drainer).
function H.latestBatches(scopePrefix)
	local latest, order = {}, {}
	for _, w in ipairs(H.decodeWrites(scopePrefix)) do
		local id = w.scope .. "/" .. w.key
		if latest[id] == nil then
			table.insert(order, id)
		end
		latest[id] = w
	end
	local out = {}
	for _, id in ipairs(order) do
		table.insert(out, latest[id])
	end
	return out
end

function H.sumAgg(batches)
	local s = { swings = 0, confirmed = 0, rejected = 0, ps = 0, pf = 0, damage = 0, anomalies = 0, events = 0 }
	for _, b in ipairs(batches) do
		local batch = b.batch or b
		for _, row in ipairs(batch.agg) do
			s.swings += row[2]
			s.confirmed += row[3]
			s.rejected += row[4]
			s.ps += row[5]
			s.pf += row[6]
			s.damage += row[7]
			s.anomalies += row[12]
		end
		s.events += #batch.e
	end
	return s
end

function H.check(cond, msg)
	if not cond then
		error("CHECK FAILED: " .. msg, 2)
	end
end

function H.assertNoFailures()
	if #H.failures > 0 then
		error("Errors inside SDK threads:\n" .. table.concat(H.failures, "\n---\n"), 2)
	end
end

function H.report(extra)
	H.assertNoFailures()
	local r = {
		warnings = H.warnings,
		writes = #H.writes,
		bridgeFires = #H.bridgeFires,
		batches = {},
	}
	for _, w in ipairs(H.latestBatches(nil)) do
		-- Export the exact string the SDK stored (what Open Cloud would serve), not a re-encode.
		table.insert(r.batches, { scope = w.scope, key = w.key, value = w.raw })
	end
	for _, payload in ipairs(H.bridgeFires) do
		table.insert(r.batches, { scope = "bridge", key = "", value = payload })
	end
	if extra then
		for k, v in pairs(extra) do
			r[k] = v
		end
	end
	return r
end
