--!nonstrict
-- Player saves come first: low budget defers writes; failed writes retry later; old engines lack StandardWrite.
H.meta = { v = 1, lastDrainUtc = H.now, mode = "normal" }
H.noStandardWrite = true -- exercise the SetIncrementAsync fallback
H.budget = 5 -- below the reserve (≥ 10)
local CT = H.loadSdk()
local a = H.player("A", 0.05, Vector3.new(0, 0, 0))
local b = H.player("B", 0.05, Vector3.new(3, 0, 4))

H.run(function()
	CT.Init({ NormalEventSampleRate = 1 })
	for _ = 1, 20 do
		CT.LogHit(a, b, "Katana", 10, true)
	end
end)
H.advance(180)
H.check(#H.writes == 0, "low budget: telemetry must not write (wrote " .. #H.writes .. ")")

H.budget = 100
H.advance(65)
H.check(#H.writes >= 1, "budget restored: the pending part must be written")

-- Failing DataStore: no tight retry loop, data kept until it works again.
H.failWrites = true
H.run(function()
	for _ = 1, 10 do
		CT.LogHit(a, b, "Katana", 10, false)
	end
end)
local beforeFail = #H.writes
H.advance(130)
H.check(#H.writes == beforeFail, "failed writes must not be recorded")
H.failWrites = false
H.advance(130)
local latest = H.latestBatches("l-")
local s = H.sumAgg(latest)
H.check(s.confirmed == 20 and s.rejected == 10, string.format("counters after recovery: %d/%d", s.confirmed, s.rejected))

return H.report({ scenario = "budget_and_failures", stats = CT.GetStats() })
