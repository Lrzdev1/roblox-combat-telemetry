--!nonstrict
--[[
	SwordExample.server.lua
	Example server Script showing how to integrate CombatTelemetry with a
	server-authoritative melee weapon (hit validation, parries, and missed swings).

	Setup:
	  1. Place CombatTelemetry.lua (ModuleScript) in ServerScriptService.
	  2. Place this Script in ServerScriptService.
	  3. Client fires ReplicatedStorage.SwordHit:FireServer(targetModelOrNil) on swing,
	     and ReplicatedStorage.SwordParry:FireServer() when starting a parry stance.
]]

local Players = game:GetService("Players")
local ReplicatedStorage = game:GetService("ReplicatedStorage")
local ServerScriptService = game:GetService("ServerScriptService")

local CT = require(ServerScriptService:WaitForChild("CombatTelemetry"))

CT.Init({
	DataStoreName = "CombatTelemetry_v1",
	NormalEventSampleRate = 0.25,
	Debug = true,
})

local WEAPON_NAME = "Katana"
local BASE_DAMAGE = 25
local MAX_RANGE_STUDS = 12
local SWING_COOLDOWN_SEC = 0.35
local PARRY_WINDOW_SEC = 0.25
local PARRY_LATE_GRACE_SEC = 0.20
local PARRY_COOLDOWN_SEC = 0.80

local function getOrCreateRemoteEvent(name: string): RemoteEvent
	local existing = ReplicatedStorage:FindFirstChild(name)
	if existing and existing:IsA("RemoteEvent") then
		return existing
	end
	local remote = Instance.new("RemoteEvent")
	remote.Name = name
	remote.Parent = ReplicatedStorage
	return remote
end

local swordHitRemote = getOrCreateRemoteEvent("SwordHit")
local swordParryRemote = getOrCreateRemoteEvent("SwordParry")

local lastSwingAt: { [Player]: number } = {}
local lastParryAt: { [Player]: number } = {}
local parryUntil: { [Player]: number } = {}

local function getRootPart(character: Model?): BasePart?
	if not character then
		return nil
	end
	local hrp = character:FindFirstChild("HumanoidRootPart")
	if hrp and hrp:IsA("BasePart") then
		return hrp
	end
	return nil
end

-- Client signals a parry attempt
swordParryRemote.OnServerEvent:Connect(function(player: Player)
	local now = os.clock()
	if lastParryAt[player] and (now - lastParryAt[player]) < PARRY_COOLDOWN_SEC then
		return
	end
	lastParryAt[player] = now
	parryUntil[player] = now + PARRY_WINDOW_SEC
end)

-- Client signals a sword swing (targetModel is nil when the swing hit nobody)
swordHitRemote.OnServerEvent:Connect(function(attacker: Player, targetModel: any)
	local now = os.clock()

	-- Simple server-side swing cooldown
	if lastSwingAt[attacker] and (now - lastSwingAt[attacker]) < SWING_COOLDOWN_SEC then
		return
	end
	lastSwingAt[attacker] = now

	local attackerChar = attacker.Character
	local attackerRoot = getRootPart(attackerChar)
	local attackerHum = attackerChar and attackerChar:FindFirstChildOfClass("Humanoid")
	if not attackerRoot or not attackerHum or attackerHum.Health <= 0 then
		return
	end

	-- 1. Swing that hit nobody -> HIT_ATTEMPT
	if targetModel == nil then
		CT.LogAttempt(attacker, WEAPON_NAME, { move = "light_slash" })
		return
	end

	-- Validate claimed target is a live character/NPC Model
	if typeof(targetModel) ~= "Instance" or not targetModel:IsA("Model") or targetModel == attackerChar then
		return
	end

	local targetRoot = getRootPart(targetModel)
	local targetHum = targetModel:FindFirstChildOfClass("Humanoid")
	if not targetRoot or not targetHum or targetHum.Health <= 0 then
		return
	end

	local defenderPlayer = Players:GetPlayerFromCharacter(targetModel)
	local defender: Player | Model = defenderPlayer or targetModel

	-- 2. Server-side range check (12 studs max) -> confirmed true/false
	local distance = (attackerRoot.Position - targetRoot.Position).Magnitude
	if distance > MAX_RANGE_STUDS then
		CT.LogHit(attacker, defender, WEAPON_NAME, BASE_DAMAGE, false, {
			reason = "out_of_range",
			maxRange = MAX_RANGE_STUDS,
		})
		return
	end

	-- 3. Parry check (defender Player only) -> PARRY_SUCCESS / PARRY_FAIL
	if defenderPlayer then
		local windowEnd = parryUntil[defenderPlayer]
		if windowEnd then
			local windowMid = windowEnd - (PARRY_WINDOW_SEC * 0.5)
			local offsetMs = math.floor((now - windowMid) * 1000)
			if now <= windowEnd then
				parryUntil[defenderPlayer] = nil
				CT.LogParry(defenderPlayer, attacker, WEAPON_NAME, true, {
					timingOffsetMs = offsetMs,
					remainingMs = math.floor((windowEnd - now) * 1000),
				})
				return
			elseif (now - windowEnd) <= PARRY_LATE_GRACE_SEC then
				parryUntil[defenderPlayer] = nil
				CT.LogParry(defenderPlayer, attacker, WEAPON_NAME, false, {
					timingOffsetMs = math.floor((now - windowEnd) * 1000),
				})
			end
		end
	end

	-- 4. Confirmed hit -> apply damage and log HIT_CONFIRMED
	targetHum:TakeDamage(BASE_DAMAGE)
	CT.LogHit(attacker, defender, WEAPON_NAME, BASE_DAMAGE, true, {
		move = "light_slash",
	})
end)

Players.PlayerRemoving:Connect(function(player: Player)
	lastSwingAt[player] = nil
	lastParryAt[player] = nil
	parryUntil[player] = nil
end)
