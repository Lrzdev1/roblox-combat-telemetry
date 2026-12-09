--!nonstrict
-- Live server with a fresh _meta: rolling rewrites, exact counters, metadata scrubbing, window rollover, BindToClose.
H.meta = { v = 1, lastDrainUtc = H.now - 60, mode = "normal", liveWindowSec = 900, studioWindowSec = 300 }
local CT = H.loadSdk()

local alice = H.player("Alice", 0.05, Vector3.new(0, 0, 0))
local bob = H.player("Bob", 0.25, Vector3.new(6, 0, 8)) -- 10 studs away, 250 ms ping → anomalous
local dummy = H.npc("Dummy", Vector3.new(30, 0, 0)) -- 30 studs away → anomalous

H.run(function()
	CT.Init({ NormalEventSampleRate = 1 })
	CT.LogHit(alice, bob, "Katana", 25, true, { hitbox = "Head", userId = 99, nested = { DisplayName = "x", ok = 1 } })
	CT.LogHit(alice, dummy, "Katana", 30, false)
	CT.LogParry(bob, alice, "Katana", true)
	CT.LogAttempt(alice, "Spear")
	CT.LogHit(bob, alice, "Spear", 12, true)
	-- Bad input must never throw to the caller.
	CT.LogHit(nil, bob, "Katana", 1, true)
	CT.LogHit(alice, bob, "", 1, true)
	CT.LogHit(alice, bob, "Katana", 0 / 0, true)
end)

H.advance(65)
local writes = H.decodeWrites("l-")
H.check(#writes >= 1, "expected a DataStore write after the 60 s flush interval, got " .. #writes)
local first = writes[#writes]
local batch = first.batch
H.check(batch.v == 1 and batch.src == "live" and batch.wl == 900, "bad batch header")
H.check(batch.ws % 900 == 0, "window start must be aligned to the window length")
H.check(string.match(first.key, "^%d+_%x+_0$") ~= nil, "bad key " .. first.key)
H.check(first.scope == "l-" .. os.date("!%Y%m%d%H", batch.ws), "bad scope " .. first.scope)
H.check(#batch.e == 5, "expected 5 raw events with sample = 1, got " .. #batch.e)

local s = H.sumAgg({ batch })
H.check(s.confirmed == 2 and s.rejected == 1 and s.ps == 1 and s.swings == 1, "bad counters")
H.check(s.anomalies >= 3, "expected the 250 ms / 30 stud / rejected events to be anomalous")

local meta = batch.e[1][11]
H.check(type(meta) == "string" and string.find(meta, "Head") ~= nil, "metadata missing: " .. tostring(meta))
H.check(string.find(meta, "userId") == nil and string.find(meta, "DisplayName") == nil, "identity keys leaked: " .. meta)
H.check(batch.e[2][6] == -1, "NPC defender ping must be -1")
H.check(batch.e[2][9] == 0, "NPC defender index must be 0")
H.check(math.abs(batch.e[2][7] - 30) < 0.01, "distance to NPC should be 30 studs, got " .. tostring(batch.e[2][7]))
for _, row in ipairs(batch.e) do
	H.check(row[1] >= 0 and row[1] == math.floor(row[1]), "dtMs must be a non-negative integer")
end

-- More events, then cross the 15-minute window boundary.
H.run(function()
	for i = 1, 50 do
		CT.LogHit(alice, bob, "Katana", 20, i % 10 ~= 0)
	end
end)
H.advance(900)
H.run(function()
	CT.LogHit(alice, bob, "Bow", 10, true)
end)
H.advance(70)
H.shutdown(5)

local latest = H.latestBatches("l-")
local total = H.sumAgg(latest)
H.check(#latest >= 2, "expected batches for two windows, got " .. #latest)
H.check(total.confirmed == 2 + 45 + 1, "confirmed across windows = " .. total.confirmed)
H.check(total.rejected == 1 + 5, "rejected across windows = " .. total.rejected)
H.check(#H.warnings >= 1, "bad input should produce a (rate-limited) warning")

return H.report({ scenario = "live_basic", stats = CT.GetStats() })
