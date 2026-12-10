--!nonstrict
-- Custom position hooks for frameworks where HumanoidRootPart is not moved on the server
-- (BetterReplication, Chrono, Chickynoid, custom lag-compensation rewind).
H.meta = { v = 1, lastDrainUtc = H.now - 60, mode = "normal", liveWindowSec = 900, studioWindowSec = 300 }
local CT = H.loadSdk()

-- Both players' Roblox HumanoidRootParts sit at the origin (0 studs apart).
local alice = H.player("Alice", 0.05, Vector3.new(0, 0, 0))
local bob = H.player("Bob", 0.06, Vector3.new(0, 0, 0))
local npc = H.character("Dummy", Vector3.new(0, 0, 7.5))

local customPositions: { [any]: any } = {
	[alice] = Vector3.new(0, 0, 0),
	[bob] = CFrame.new(0, 0, 18.44), -- CFrame return value: 18.4 studs (anomalous at default 15)
}
local shouldThrow = false

H.run(function()
	CT.Init({
		NormalEventSampleRate = 1.0,
		GetPosition = function(actor)
			if shouldThrow then
				error("simulated replication table miss")
			end
			return customPositions[actor]
		end,
	})

	-- 1. Custom Vector3 + CFrame → 18.4 studs (anomalous)
	CT.LogHit(alice, bob, "Katana", 25, true)

	-- 2. NPC not in customPositions (returns nil) → falls back to HumanoidRootPart (7.5 studs, normal)
	CT.LogHit(alice, npc, "Katana", 25, true)

	-- 3. Explicit metadata.distanceStuds takes precedence over GetPosition (22.3 studs, anomalous)
	CT.LogHit(alice, npc, "Spear", 30, true, { distanceStuds = 22.26 })

	-- 4. Throwing GetPosition warns once and falls back to HumanoidRootPart (0 studs, normal)
	shouldThrow = true
	CT.LogHit(alice, bob, "Dagger", 10, true)
end)

H.advance(65)
H.shutdown(5)

local latest = H.latestBatches("l-")
H.check(#latest == 1, "expected 1 batch, got " .. #latest)
local b = latest[1].batch
H.check(#b.e == 4, "expected 4 raw events, got " .. #b.e)

-- Row format: [dtMs, type, weaponIdx, damage, aPing, dPing, distanceStuds, ...]
H.check(b.e[1][7] == 18.4, "expected CFrame GetPosition distance 18.4, got " .. tostring(b.e[1][7]))
H.check(b.e[2][7] == 7.5, "expected nil fallback to HumanoidRootPart 7.5, got " .. tostring(b.e[2][7]))
H.check(b.e[3][7] == 22.3, "expected metadata.distanceStuds override 22.3, got " .. tostring(b.e[3][7]))
H.check(b.e[4][7] == 0, "expected error fallback to HumanoidRootPart 0, got " .. tostring(b.e[4][7]))

local s = H.sumAgg({ b })
H.check(s.anomalies == 2, "expected 2 anomalies (18.4 and 22.3 studs), got " .. s.anomalies)
H.check(#H.warnings >= 1, "expected a warning when GetPosition threw an error")

return H.report({ scenario = "custom_position", stats = CT.GetStats() })
