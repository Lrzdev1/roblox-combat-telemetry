--!nonstrict
-- Studio playtest with the bridge plugin: delta batches through the BindableEvent, never DataStores.
H.isStudio = true
H.meta = nil
H.enableBridge()
local CT = H.loadSdk()
local a = H.player("A", 0.02, Vector3.new(0, 0, 0))
local b = H.player("B", 0.02, Vector3.new(0, 0, 20)) -- 20 studs → anomalous

H.run(function()
	CT.Init()
	for i = 1, 6 do
		CT.LogHit(a, b, "Katana", 15, i ~= 3)
	end
end)
H.advance(3)
H.check(#H.bridgeFires >= 1, "bridge should have fired within ~2 s")
H.check(#H.writes == 0, "bridge mode must not touch DataStores")

H.run(function()
	CT.LogParry(b, a, "Katana", false)
	CT.LogAttempt(a, "Katana")
end)
H.advance(3)
H.shutdown(3)

local total = { confirmed = 0, rejected = 0, pf = 0, swings = 0, events = 0 }
local parts = {}
for _, payload in ipairs(H.bridgeFires) do
	H.check(type(payload) == "string", "bridge payload must be a JSON string")
	local batch = __json_decode(payload)
	H.check(batch.src == "studio", "bridge batches must be tagged studio")
	H.check(parts[batch.part] == nil, "bridge parts must be unique (deltas), repeated part " .. batch.part)
	parts[batch.part] = true
	local s = H.sumAgg({ batch })
	total.confirmed += s.confirmed
	total.rejected += s.rejected
	total.pf += s.pf
	total.swings += s.swings
	total.events += s.events
end
H.check(total.confirmed == 5 and total.rejected == 1 and total.pf == 1 and total.swings == 1,
	string.format("delta counters must add up: c=%d r=%d pf=%d sw=%d", total.confirmed, total.rejected, total.pf, total.swings))
H.check(total.events == 8, "Studio keeps every raw event (sample 1.0), got " .. total.events)

return H.report({ scenario = "studio_bridge", stats = CT.GetStats() })
