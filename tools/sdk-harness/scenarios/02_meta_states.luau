--!nonstrict
-- _meta drives the SDK: missing → nothing written; stale → counters only; paused → nothing.
H.meta = nil
local CT = H.loadSdk()
local a = H.player("A", 0.05, Vector3.new(0, 0, 0))
local b = H.player("B", 0.05, Vector3.new(3, 0, 4))

local function burst(n)
	H.run(function()
		for i = 1, n do
			CT.LogHit(a, b, "Katana", 10, i % 4 ~= 0)
		end
	end)
end

H.run(function()
	CT.Init({ NormalEventSampleRate = 1 })
end)
burst(10)
H.advance(120)
H.check(#H.writes == 0, "no _meta: the SDK must not write anything (got " .. #H.writes .. ")")

-- The local app creates _meta; servers notice on the next refresh (≤ 10 min).
H.meta = { v = 1, lastDrainUtc = H.now, mode = "normal" }
H.advance(600)
burst(10)
H.advance(65)
local normal = H.decodeWrites("l-")
H.check(#normal >= 1, "after _meta appears the SDK must start writing")
H.check(#normal[#normal].batch.e > 0, "normal mode keeps raw events")

-- The app has not drained for 80 h → degraded: counters only.
H.meta = { v = 1, lastDrainUtc = H.now - 80 * 3600, mode = "normal" }
H.advance(600)
local before = #H.writes
burst(8)
H.advance(65)
H.check(#H.writes > before, "degraded mode still writes counters")
local degraded = H.decodeWrites("l-")
local last = degraded[#degraded].batch
H.check(#last.e == 0, "degraded mode must not write raw events (got " .. #last.e .. ")")
H.check(#last.agg > 0, "degraded mode must write counters")

-- Paused by the app.
H.meta = { v = 1, lastDrainUtc = H.now, mode = "paused" }
H.advance(600)
local pausedBefore = #H.writes
burst(8)
H.advance(130)
H.check(#H.writes == pausedBefore, "paused mode must not write (wrote " .. (#H.writes - pausedBefore) .. ")")

-- Hard stop after 14 days without a drain.
H.meta = { v = 1, lastDrainUtc = H.now - 15 * 24 * 3600, mode = "normal" }
H.advance(600)
local hardBefore = #H.writes
burst(8)
H.advance(130)
H.check(#H.writes == hardBefore, "hard stop must not write")

-- _meta stored as a JSON string (as some tools may write it) must work too.
H.meta = __json_encode({ v = 1, lastDrainUtc = H.now, mode = "normal" })
H.advance(600)
local stringBefore = #H.writes
burst(5)
H.advance(65)
H.check(#H.writes > stringBefore, "_meta as JSON string must be accepted")

return H.report({ scenario = "meta_states", stats = CT.GetStats() })
