--!nonstrict
-- Busy server: sampling keeps anomalies + parries, counters stay exact, parts roll over on size.
H.meta = { v = 1, lastDrainUtc = H.now, mode = "normal" }
local CT = H.loadSdk()
local players = {}
for i = 1, 12 do
	local ping = if i <= 2 then 0.22 else 0.06
	table.insert(players, H.player("P" .. i, ping, Vector3.new(i * 2, 0, 0)))
end

local expected = { confirmed = 0, rejected = 0, ps = 0, pf = 0, swings = 0 }
local rng = Random.new(7)
H.run(function()
	CT.Init({ NormalEventSampleRate = 0.25, MaxPartBytes = 30000 })
end)

-- 6 minutes of combat, ~10 events per second.
for second = 1, 360 do
	H.run(function()
		for _ = 1, 10 do
			local a = players[rng:NextInteger(1, 12)]
			local d = players[rng:NextInteger(1, 12)]
			local roll = rng:NextNumber()
			if roll < 0.2 then
				CT.LogAttempt(a, "Spear")
				expected.swings += 1
			elseif roll < 0.3 then
				local ok = rng:NextNumber() < 0.7
				CT.LogParry(d, a, "Katana", ok)
				if ok then
					expected.ps += 1
				else
					expected.pf += 1
				end
			elseif roll < 0.38 then
				CT.LogHit(a, d, "Katana", 22, false)
				expected.rejected += 1
			else
				CT.LogHit(a, d, if roll < 0.7 then "Katana" else "Dagger", 15, true)
				expected.confirmed += 1
			end
		end
	end)
	H.advance(1)
end
H.advance(70)
H.shutdown(5)

local latest = H.latestBatches("l-")
local s = H.sumAgg(latest)
H.check(s.confirmed == expected.confirmed, string.format("confirmed %d vs %d", s.confirmed, expected.confirmed))
H.check(s.rejected == expected.rejected, string.format("rejected %d vs %d", s.rejected, expected.rejected))
H.check(s.ps == expected.ps and s.pf == expected.pf, "parry counters must be exact")
H.check(s.swings == expected.swings, "swing counter must be exact")

local partsPerWindow = {}
local maxLen = 0
for _, w in ipairs(latest) do
	partsPerWindow[w.batch.ws] = (partsPerWindow[w.batch.ws] or 0) + 1
	maxLen = math.max(maxLen, #__json_encode(w.batch))
end
local rolled = false
for _, n in pairs(partsPerWindow) do
	if n > 1 then
		rolled = true
	end
end
H.check(rolled, "MaxPartBytes = 30000 should force part rollover")
H.check(maxLen < 30000 * 1.5, "parts should stay near MaxPartBytes, max was " .. maxLen)

local total = expected.confirmed + expected.rejected + expected.ps + expected.pf + expected.swings
H.check(s.events < total, "sampling must drop some normal events")
H.check(s.events >= expected.rejected + expected.ps + expected.pf, "anomalies and parries are always kept")

return H.report({ scenario = "volume_rollover", stats = CT.GetStats(), expected = expected, rawEvents = s.events, totalEvents = total })
