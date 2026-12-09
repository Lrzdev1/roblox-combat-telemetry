--!nonstrict
-- Raw-event buffer overflow: rows already written must keep their index across rewrites
-- of the same key (the app deduplicates by (batch key, row index)). Counters stay exact.
H.meta = { v = 1, lastDrainUtc = H.now - 60, mode = "normal", liveWindowSec = 900, studioWindowSec = 300 }
local CT = H.loadSdk()

local alice = H.player("Alice", 0.05, Vector3.new(0, 0, 0))
local bob = H.player("Bob", 0.05, Vector3.new(3, 0, 4))

-- Stay inside one 15-minute window for the whole scenario.
H.advance(900 - (H.now % 900) + 5)

H.run(function()
	CT.Init({ NormalEventSampleRate = 1, MaxBufferedEvents = 10 })
	for i = 1, 6 do
		CT.LogHit(alice, bob, "Katana", i, true) -- damage = 1..6 marks each row
	end
end)
H.advance(65)

local firstWrites = H.decodeWrites("l-")
H.check(#firstWrites >= 1, "expected a first rewrite")
local first = firstWrites[#firstWrites]
H.check(#first.batch.e == 6, "first rewrite should hold 6 rows, got " .. #first.batch.e)

-- 9 more events: only 4 fit (cap 10), the 5 newest are dropped as raw rows.
H.run(function()
	for i = 7, 15 do
		CT.LogHit(alice, bob, "Katana", i, true)
	end
end)
H.advance(65)

local writes = H.decodeWrites("l-")
local last = writes[#writes]
H.check(last.key == first.key, "overflow must rewrite the same key, got " .. last.key .. " vs " .. first.key)
local e = last.batch.e
H.check(#e == 10, "buffer cap is 10 rows, got " .. #e)
for i = 1, 10 do
	H.check(e[i][4] == i, string.format("row %d must still carry damage %d, got %s", i, i, tostring(e[i][4])))
end
for i = 1, 6 do
	H.check(
		__json_encode(e[i]) == __json_encode(first.batch.e[i]),
		"row " .. i .. " changed between rewrites (index shift breaks idempotent ingestion)"
	)
end
H.check(last.batch.dropped == 5, "dropped should be 5, got " .. tostring(last.batch.dropped))

local s = H.sumAgg({ last.batch })
H.check(s.confirmed == 15, "counters must stay exact under overflow, confirmed = " .. s.confirmed)

local stats = CT.GetStats()
H.check(stats.eventsDropped == 5 and stats.eventsKept == 10, "stats kept/dropped = " .. stats.eventsKept .. "/" .. stats.eventsDropped)

H.shutdown(5)
return H.report({ scenario = "buffer_overflow", stats = stats })
