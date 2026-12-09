--!nonstrict
--[[
	CombatTelemetryBridge.plugin.lua
	Local Roblox Studio plugin that bridges CombatTelemetry playtest batches
	from ServerStorage.CombatTelemetryBridge directly to the local app over HTTP
	(no DataStore writes or Studio API Services required during playtests).

	Install:
	  Drop this file into your Roblox Studio local Plugins folder
	  (Windows: %LOCALAPPDATA%\Roblox\Plugins, macOS: ~/Documents/Roblox/Plugins)
	  and restart Studio.
]]

local HttpService = game:GetService("HttpService")
local RunService = game:GetService("RunService")
local ServerStorage = game:GetService("ServerStorage")

local DEFAULT_APP_URL = "http://localhost:7878"
local BRIDGE_NAME = "CombatTelemetryBridge"
local MAX_QUEUE_SIZE = 200
local MAX_BACKOFF_SEC = 30
local WARN_INTERVAL_SEC = 60
local LOG_PREFIX = "[CombatTelemetryBridge] "

local function getAppUrl(): string
	local ok, saved = pcall(function()
		return plugin:GetSetting("AppUrl")
	end)
	if ok and type(saved) == "string" and #saved > 0 then
		return string.gsub(saved, "/+$", "")
	end
	return DEFAULT_APP_URL
end

-- Server DataModel during Play Solo / Test Server: bridge BindableEvent -> local app
local function runServerBridge()
	local appUrl = getAppUrl()
	local running = true

	-- Remove any stale bridge instance before creating a fresh one
	pcall(function()
		local existing = ServerStorage:FindFirstChild(BRIDGE_NAME)
		if existing and existing:IsA("BindableEvent") then
			existing:Destroy()
		end
	end)

	local okCreate, bridge = pcall(function()
		local ev = Instance.new("BindableEvent")
		ev.Name = BRIDGE_NAME
		ev:SetAttribute("AppUrl", appUrl)
		ev.Parent = ServerStorage
		return ev
	end)
	if not okCreate or not bridge then
		warn(LOG_PREFIX .. "Failed to create ServerStorage." .. BRIDGE_NAME .. ": " .. tostring(bridge))
		return
	end

	-- O(1) bounded FIFO queue (max 200 payloads; drops oldest when full)
	local queue: { [number]: string } = {}
	local qHead = 1
	local qTail = 0
	local qCount = 0

	local eventConn: RBXScriptConnection? = nil
	pcall(function()
		eventConn = (bridge :: BindableEvent).Event:Connect(function(payload: any)
			if not running then
				return
			end
			if type(payload) ~= "string" or #payload == 0 then
				return
			end
			if qCount >= MAX_QUEUE_SIZE then
				queue[qHead] = nil
				qHead += 1
				qCount -= 1
			end
			qTail += 1
			queue[qTail] = payload
			qCount += 1
		end)
	end)

	local lastWarnClock = -1e9
	local backoffSec = 1

	local function warnOncePerMinute(detail: string)
		local now = os.clock()
		if (now - lastWarnClock) >= WARN_INTERVAL_SEC then
			lastWarnClock = now
			warn(
				LOG_PREFIX
					.. "Combat Telemetry local app is not reachable at "
					.. appUrl
					.. " ("
					.. detail
					.. "). Start the Combat Telemetry app to view live Studio playtest telemetry."
			)
		end
	end

	local function sleepInterruptible(seconds: number)
		local deadline = os.clock() + seconds
		while running and os.clock() < deadline do
			task.wait(math.min(0.25, math.max(0.05, deadline - os.clock())))
		end
	end

	local ingestUrl = appUrl .. "/api/v1/ingest"
	local function sendNext(isDraining: boolean): boolean
		if qCount <= 0 then
			return false
		end

		local payload = queue[qHead]
		if payload == nil then
			qHead += 1
			qCount = math.max(0, qCount - 1)
			return true
		end
		-- RequestAsync yields: if the queue overflows meanwhile, the event handler evicts the
		-- head (this payload). Only pop afterwards if the head is still the payload we sent.
		local sentHead = qHead
		local function popSent()
			if qHead == sentHead and queue[qHead] == payload then
				queue[qHead] = nil
				qHead += 1
				qCount -= 1
			end
			if qCount == 0 then
				qHead = 1
				qTail = 0
			end
		end

		local okReq, response = pcall(function()
			return HttpService:RequestAsync({
				Url = ingestUrl,
				Method = "POST",
				Headers = {
					["Content-Type"] = "application/json",
					["X-CT-Client"] = "studio-plugin",
				},
				Body = payload,
			})
		end)

		if okReq and type(response) == "table" and response.Success then
			-- Accepted: pop from queue and reset backoff
			popSent()
			backoffSec = 1
			return true
		elseif
			okReq
			and type(response) == "table"
			and type(response.StatusCode) == "number"
			and response.StatusCode >= 400
			and response.StatusCode < 500
		then
			-- Non-retryable 4xx error: drop this payload so the queue does not stall
			popSent()
			warnOncePerMinute("HTTP " .. tostring(response.StatusCode) .. " " .. tostring(response.StatusMessage or ""))
			return true
		else
			local detail = if okReq and type(response) == "table"
				then ("HTTP " .. tostring(response.StatusCode) .. " " .. tostring(response.StatusMessage or ""))
				else tostring(response)
			warnOncePerMinute(detail)
			if not isDraining then
				sleepInterruptible(backoffSec)
				backoffSec = math.min(backoffSec * 2, MAX_BACKOFF_SEC)
			end
			return false
		end
	end

	-- Background sender thread
	task.spawn(function()
		while running do
			if qCount <= 0 then
				task.wait(0.2)
				continue
			end
			sendNext(false)
		end
	end)

	pcall(function()
		plugin.Unloading:Connect(function()
			-- Give BindToClose a brief window to enqueue the final delta batch, then drain synchronously.
			local deadline = os.clock() + 1.5
			if qCount == 0 then
				task.wait(0.15)
			end
			running = false
			while qCount > 0 and os.clock() < deadline do
				if not sendNext(true) then
					break
				end
			end
			if eventConn then
				pcall(function()
					eventConn:Disconnect()
				end)
				eventConn = nil
			end
			pcall(function()
				if bridge and (bridge :: BindableEvent).Parent then
					(bridge :: BindableEvent):Destroy()
				end
			end)
		end)
	end)
end

-- Edit DataModel: single toolbar button to verify local app connectivity
local function runEditUi()
	local toolbar = plugin:CreateToolbar("Combat Telemetry")
	local button = toolbar:CreateButton(
		"CombatTelemetryCheckApp",
		"Check whether the local Combat Telemetry app is reachable",
		"",
		"Check app"
	)
	pcall(function()
		button.ClickableWhenViewportHidden = true
	end)

	local checking = false
	local clickConn = button.Click:Connect(function()
		if checking then
			return
		end
		checking = true

		task.spawn(function()
			pcall(function()
				local appUrl = getAppUrl()
				local statusUrl = appUrl .. "/api/status"

				local okReq, response = pcall(function()
					return HttpService:RequestAsync({
						Url = statusUrl,
						Method = "GET",
						Headers = {
							["X-CT"] = "1",
						},
					})
				end)

				if okReq and type(response) == "table" and response.Success then
					local versionSuffix = ""
					local okDec, decoded = pcall(HttpService.JSONDecode, HttpService, response.Body)
					if okDec and type(decoded) == "table" and decoded.version ~= nil then
						versionSuffix = " (version " .. tostring(decoded.version) .. ")"
					end
					print(LOG_PREFIX .. "Combat Telemetry app is reachable at " .. appUrl .. versionSuffix .. ".")
				else
					local detail = if okReq and type(response) == "table"
						then ("HTTP " .. tostring(response.StatusCode) .. " " .. tostring(response.StatusMessage or ""))
						else tostring(response)
					warn(
						LOG_PREFIX
							.. "Combat Telemetry app is NOT reachable at "
							.. appUrl
							.. " ("
							.. detail
							.. "). Launch the local Combat Telemetry app and try again."
					)
				end
			end)

			checking = false
		end)
	end)

	pcall(function()
		plugin.Unloading:Connect(function()
			if clickConn then
				pcall(function()
					clickConn:Disconnect()
				end)
			end
		end)
	end)
end

pcall(function()
	if RunService:IsRunning() and RunService:IsServer() then
		runServerBridge()
	elseif RunService:IsEdit() then
		runEditUi()
	end
end)
