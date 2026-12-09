--!nonstrict
-- Mode changes inside one window must never rewrite a stored key with fewer rows or reused
-- row indices (the app deduplicates by (batch key, row index)), and a transient _meta read
-- error must not switch telemetry off.
H.meta = { v = 1, lastDrainUtc = H.now - 60, mode = "normal", liveWindowSec = 3600, studioWindowSec = 300 }
local CT = H.loadSdk()
local a = H.player("A", 0.05, Vector3.new(0, 0, 0))
local b = H.player("B", 0.05, Vector3.new(3, 0, 4))

local function hits(n)
	H.run(function()
		for _ = 1, n do
			CT.LogHit(a, b, "Katana", 10, true)
		end
	end)
end

local function latestByPart()
	local out = {}
	for _, w in ipairs(H.latestBatches("l-")) do
		out[w.batch.part] = w.batch
	end
	return out
end

-- One-hour windows: start just after the hour so every transition below stays in one window.
H.advance(3600 - (H.now % 3600) + 5)
local t0 = H.now
H.run(function()
	CT.Init({ NormalEventSampleRate = 1 })
end)
H.advance(2)
hits(5)
H.advance(65)
H.check(#(latestByPart()[0] or { e = {} }).e == 5, "part 0 should hold 5 rows")

-- Transient _meta failure at the 10-minute refresh: keep writing in normal mode.
H.failMetaReads = true
H.advance(t0 + 610 - H.now)
hits(3)
H.advance(65)
local p = latestByPart()
H.check(#p[0].e == 8, "a transient _meta error must not stop writes: part 0 has " .. #p[0].e .. " rows")
H.check(CT.GetStats().mode == "normal", "mode after transient error = " .. tostring(CT.GetStats().mode))
H.failMetaReads = false
H.advance(40) -- retry after ~30 s succeeds

-- normal -> degraded inside the same window: part 0 keeps its rows, counters go to part 1.
H.meta.mode = "degraded"
H.advance(t0 + 1300 - H.now)
H.check(CT.GetStats().mode == "degraded", "expected degraded, got " .. tostring(CT.GetStats().mode))
hits(4)
H.advance(65)
p = latestByPart()
H.check(#p[0].e == 8, "degraded mode must not rewrite part 0 without its rows (has " .. #p[0].e .. ")")
H.check(p[1] ~= nil and #p[1].e == 0, "degraded part 1 should carry counters only")

-- degraded -> normal: raw rows continue in a new part, starting at row 0 of a new key.
H.meta.mode = "normal"
H.advance(t0 + 1950 - H.now)
hits(2)
H.advance(65)
p = latestByPart()
H.check(p[2] ~= nil and #p[2].e == 2, "normal again: part 2 should hold the 2 new rows")
H.check(#p[1].e == 0 and #p[0].e == 8, "earlier parts must be unchanged")

-- paused -> normal inside the window: the stored part 2 is not rewritten when writing resumes.
H.meta.mode = "paused"
H.advance(t0 + 2600 - H.now)
local writesWhilePaused = #H.writes
hits(2)
H.advance(65)
H.check(#H.writes == writesWhilePaused, "paused mode must not write")
H.meta.mode = "normal"
H.advance(t0 + 3250 - H.now)
hits(3)
H.advance(65)
p = latestByPart()
H.check(#p[2].e == 2, "part 2 must keep its 2 rows after the pause, has " .. #p[2].e)
H.check(p[3] ~= nil and #p[3].e == 3, "rows after the pause go to part 3")

local all = {}
for _, w in ipairs(H.latestBatches("l-")) do
	table.insert(all, w.batch)
	H.check(w.batch.ws == math.floor(t0 / 3600) * 3600 and w.batch.wl == 3600, "all parts share one 1-hour window")
end
local s = H.sumAgg(all)
H.check(s.confirmed == 5 + 3 + 4 + 2 + 2 + 3, "exact counters across parts, confirmed = " .. s.confirmed)

return H.report({ scenario = "mode_transitions", stats = CT.GetStats() })
