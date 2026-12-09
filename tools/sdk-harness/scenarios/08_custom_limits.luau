--!nonstrict
-- Configurable anomaly limits: each part classifies with the limits it was created with and reports them as "lim",
-- so the app can tell which raw rows were kept regardless of sampling.
H.meta = { v = 1, lastDrainUtc = H.now - 60, mode = "normal", liveWindowSec = 900, studioWindowSec = 300 }
local CT = H.loadSdk()

local alice = H.player("Alice", 0.05, Vector3.new(0, 0, 0))
local laggy = H.player("Laggy", 0.21, Vector3.new(0, 0, 8)) -- 210 ms: anomalous at 180, normal at 250
local far = H.player("Far", 0.05, Vector3.new(0, 0, 17.5)) -- 17.5 studs: anomalous at 15, normal at 20
local worse = H.player("Worse", 0.3, Vector3.new(0, 0, 4)) -- 300 ms: anomalous at both

H.run(function()
	-- Logged before Init: auto-init with the default 180 ms / 15 studs, which this part keeps.
	CT.LogHit(alice, laggy, "Katana", 10, true)
	CT.Init({ NormalEventSampleRate = 0, AnomalyPingMs = 250, AnomalyDistanceStuds = 20.04 })
	CT.LogHit(alice, far, "Katana", 10, true)
end)

H.advance(65)
local first = H.decodeWrites("l-")
H.check(#first >= 1, "expected a write after the flush interval")
local b1 = first[#first].batch
H.check(type(b1.lim) == "table" and b1.lim[1] == 180 and b1.lim[2] == 15, "first part must keep the default limits")
H.check(#b1.e == 2, "both hits are anomalous under 180/15 and must be kept, got " .. #b1.e)
H.check(H.sumAgg({ b1 }).anomalies == 2, "agg anomalies must match the part's limits")

-- Next window: the new limits apply.
H.advance(900)
H.run(function()
	CT.LogHit(alice, laggy, "Katana", 10, true) -- normal at 250 → sampled away (rate 0)
	CT.LogHit(alice, far, "Katana", 10, true) -- normal at 20 → sampled away
	CT.LogHit(alice, worse, "Katana", 10, true) -- anomalous → kept
	CT.LogHit(alice, laggy, "Katana", 0, false) -- rejected → kept
end)
H.advance(70)
H.shutdown(5)

local latest = H.latestBatches("l-")
local b2 = nil
for _, w in ipairs(latest) do
	if w.batch.ws > b1.ws then
		b2 = w.batch
	end
end
H.check(b2 ~= nil, "expected a batch for the second window")
H.check(b2.lim[1] == 250 and b2.lim[2] == 20, "second part must report 250 / 20 (distance rounded to 0.1)")
H.check(#b2.e == 2, "only the 300 ms hit and the rejected hit should be kept, got " .. #b2.e)
local s2 = H.sumAgg({ b2 })
H.check(s2.confirmed == 3 and s2.rejected == 1, "exact counters are never sampled")
H.check(s2.anomalies == 2, "agg anomalies under 250/20 should be 2, got " .. s2.anomalies)

return H.report({ scenario = "custom_limits", stats = CT.GetStats() })
