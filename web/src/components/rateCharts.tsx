import { useId, useMemo, useState } from 'react'
import { niceTicks, TICK, Tooltip, useWidth } from '@/components/charts'
import { formatNumber, formatPercent, formatPercentTick } from '@/lib/format'
import type { Lang } from '@/lib/i18n'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, MIN_SLICE_HITS, type CurveBin, type GridCell, type HourCell, type OverviewPoint, type ParryTimingBin } from '@/lib/types'

/* ------------------------------------------------------------------ rate colour scale */

type Lab = [number, number, number]

const toLinear = (channel: number) => {
  const c = channel / 255
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
}
const toSrgb = (linear: number) => {
  const c = linear <= 0.0031308 ? 12.92 * linear : 1.055 * linear ** (1 / 2.4) - 0.055
  return Math.round(Math.min(1, Math.max(0, c)) * 255)
}

function hexToOklab(hex: string): Lab {
  const n = Number.parseInt(hex.slice(1), 16)
  const [r, g, b] = [(n >> 16) & 255, (n >> 8) & 255, n & 255].map(toLinear)
  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b)
  const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b)
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b)
  return [
    0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s,
    1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s,
    0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s,
  ]
}

function oklabToHex([L, a, b]: Lab): string {
  const l = (L + 0.3963377774 * a + 0.2158037573 * b) ** 3
  const m = (L - 0.1055613458 * a - 0.0638541728 * b) ** 3
  const s = (L - 0.0894841775 * a - 1.291485548 * b) ** 3
  const r = toSrgb(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s)
  const g = toSrgb(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s)
  const bl = toSrgb(-0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s)
  return `#${((1 << 24) | (r << 16) | (g << 8) | bl).toString(16).slice(1)}`
}

/** Rates at or above this read as the full red. */
export const RATE_CAP = 0.4
const RATE_GAMMA = 0.75
const LOW = hexToOklab('#2a2a30')
const HIGH = hexToOklab('#e5566f')
const RAMP = Array.from({ length: 41 }, (_, i) => {
  const t = i / 40
  return oklabToHex([LOW[0] + (HIGH[0] - LOW[0]) * t, LOW[1] + (HIGH[1] - LOW[1]) * t, LOW[2] + (HIGH[2] - LOW[2]) * t])
})

const ratePosition = (rate: number) => (Math.min(Math.max(rate, 0), RATE_CAP) / RATE_CAP) ** RATE_GAMMA

/** One hue, dark to bright: low rates recede into the card, high rates burn red. */
export function rateColor(rate: number): string {
  return RAMP[Math.round(ratePosition(rate) * 40)]
}

/** The scale every rate heatmap uses, with the "too few hits" mark beside it. */
export function RateScale({ lang, labels }: { lang: Lang; labels: { rate: string; few: string } }) {
  const ticks = [0, 0.05, 0.1, 0.2, RATE_CAP]
  return (
    <div className="flex flex-wrap items-center gap-x-5 gap-y-2 text-xs text-muted">
      <span>{labels.rate}</span>
      <span className="relative inline-block w-[180px] pb-4">
        <span className="block h-2 rounded-[2px]" style={{ background: `linear-gradient(90deg, ${RAMP.join(', ')})` }} />
        {ticks.map((tick) => (
          <span
            key={tick}
            className="fig absolute top-3 -translate-x-1/2 text-[11px]"
            style={{ left: `${ratePosition(tick) * 100}%` }}
          >
            {formatPercentTick(tick, lang)}
            {tick === RATE_CAP ? '+' : ''}
          </span>
        ))}
      </span>
      <span className="inline-flex items-center gap-1.5">
        <span className="size-2.5 rounded-[2px] border border-dashed border-control" />
        {labels.few}
      </span>
    </div>
  )
}

/* ------------------------------------------------------------------ helpers */

/** Contiguous runs of points with a value, so a line breaks where data is missing. */
function runs<T>(items: T[], has: (item: T) => boolean): T[][] {
  const out: T[][] = []
  let current: T[] = []
  for (const item of items) {
    if (has(item)) current.push(item)
    else if (current.length) {
      out.push(current)
      current = []
    }
  }
  if (current.length) out.push(current)
  return out
}

const path = (points: Array<[number, number]>) => points.map(([x, y], i) => `${i ? 'L' : 'M'}${x.toFixed(1)},${y.toFixed(1)}`).join('')

/* ------------------------------------------------------------------ hourly panels */

interface HourBucket {
  start: number
  confirmed: number
  rejected: number
  pingTotal: number
  pingWeight: number
}

/** Hours (or 6-hour blocks past 3 days) from the window start to now, empty ones included. */
function bucketize(series: OverviewPoint[], hours: number, nowMs: number): { buckets: HourBucket[]; size: number } {
  const size = hours > 72 ? 6 : 1
  const hourMs = 3_600_000
  const end = Math.floor(nowMs / hourMs) * hourMs
  const first = Math.floor((nowMs - hours * hourMs) / hourMs) * hourMs
  const alignedFirst = size === 1 ? first : Math.floor(first / (size * hourMs)) * size * hourMs
  const buckets: HourBucket[] = []
  for (let t = alignedFirst; t <= end; t += size * hourMs) buckets.push({ start: t, confirmed: 0, rejected: 0, pingTotal: 0, pingWeight: 0 })
  for (const point of series) {
    const index = Math.floor((Date.parse(point.hourUtc) - alignedFirst) / (size * hourMs))
    if (index < 0 || index >= buckets.length) continue
    const bucket = buckets[index]
    bucket.confirmed += point.confirmed
    bucket.rejected += point.rejected
    const hits = point.confirmed + point.rejected
    if (point.avgPingMs !== null && hits > 0) {
      bucket.pingTotal += point.avgPingMs * hits
      bucket.pingWeight += hits
    }
  }
  return { buckets, size }
}

export interface HourlyLabels {
  hits: string
  rejected: string
  rate: string
  ping: string
  watch: string
  degraded: string
  limit: string
}

/**
 * Hits, rejection rate and average ping on one shared time axis, one panel each (never two scales on one plot),
 * with one crosshair across all three. A line turns red where it crosses its limit.
 */
export function HourlyPanels({
  series,
  hours,
  lang,
  labels,
  maxPingMs = MAX_PING_MS,
}: {
  series: OverviewPoint[]
  hours: number
  lang: Lang
  labels: HourlyLabels
  maxPingMs?: number
}) {
  const id = useId().replace(/:/g, '')
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const { buckets, size } = useMemo(() => bucketize(series, hours, Date.now()), [series, hours])

  const margin = { left: 48, right: 10 }
  const panel = {
    hits: { top: 22, height: 128 },
    rate: { top: 22 + 128 + 34, height: 84 },
    ping: { top: 22 + 128 + 34 + 84 + 34, height: 84 },
  }
  const height = panel.ping.top + panel.ping.height + 26
  const innerW = Math.max(0, width - margin.left - margin.right)
  const band = buckets.length > 0 ? innerW / buckets.length : 0
  const barW = Math.max(1, band * (band > 8 ? 0.7 : 0.86))
  const cx = (index: number) => margin.left + index * band + band / 2

  // Hits
  const hitTicks = niceTicks(Math.max(1, ...buckets.map((b) => b.confirmed + b.rejected)), 2, 0, true)
  const hitTop = hitTicks[hitTicks.length - 1]
  const yHits = (v: number) => panel.hits.top + panel.hits.height - (v / hitTop) * panel.hits.height

  // Rejection rate: only where the hour has enough hits to mean something.
  const rateOf = (b: HourBucket) => (b.confirmed + b.rejected >= MIN_SLICE_HITS ? b.rejected / (b.confirmed + b.rejected) : null)
  const rates = buckets.map(rateOf)
  const rateTicks = niceTicks(Math.max(0.14, ...rates.map((r) => (r ?? 0) * 1.08)), 2)
  const rateTop = rateTicks[rateTicks.length - 1]
  const yRate = (v: number) => panel.rate.top + panel.rate.height - (Math.min(v, rateTop) / rateTop) * panel.rate.height

  // Average ping
  const pingOf = (b: HourBucket) => (b.pingWeight > 0 ? b.pingTotal / b.pingWeight : null)
  const pings = buckets.map(pingOf)
  const pingTicks = niceTicks(Math.max(maxPingMs * 1.2, ...pings.map((p) => (p ?? 0) * 1.08)), 2, 0, true)
  const pingTop = pingTicks[pingTicks.length - 1]
  const yPing = (v: number) => panel.ping.top + panel.ping.height - (Math.min(v, pingTop) / pingTop) * panel.ping.height

  const indexed = buckets.map((_, index) => index)
  const rateRuns = runs(indexed, (i) => rates[i] !== null).map((run) => path(run.map((i) => [cx(i), yRate(rates[i] as number)])))
  const pingRuns = runs(indexed, (i) => pings[i] !== null).map((run) => path(run.map((i) => [cx(i), yPing(pings[i] as number)])))
  // A lone point has no segment to draw; show it as a dot.
  const lone = (values: Array<number | null>) => indexed.filter((i) => values[i] !== null && values[i - 1] == null && values[i + 1] == null)

  const timeFormat = new Intl.DateTimeFormat(lang, hours > 24 ? { day: '2-digit', month: '2-digit', hour: '2-digit', hour12: false } : { hour: '2-digit', minute: '2-digit', hour12: false })
  const maxLabels = Math.max(2, Math.min(7, Math.floor(innerW / (hours > 24 ? 84 : 56))))
  const labelEvery = Math.max(1, Math.ceil(buckets.length / maxLabels))
  const labelIndices = indexed.filter((index) => (buckets.length - 1 - index) % labelEvery === 0)
  const fullFormat = new Intl.DateTimeFormat(lang, { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false })

  const axis = (ticks: number[], y: (v: number) => number, format: (v: number) => string, key: string) =>
    ticks.map((tick) => (
      <g key={`${key}${tick}`}>
        <line x1={margin.left} x2={width - margin.right} y1={y(tick)} y2={y(tick)} stroke={tick === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
        <text x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end" {...TICK}>
          {format(tick)}
        </text>
      </g>
    ))

  const reference = (y: number, text: string, key: string) => (
    <g key={key}>
      <line x1={margin.left} x2={width - margin.right} y1={y} y2={y} stroke="var(--color-muted)" strokeDasharray="3 3" />
      <text x={width - margin.right} y={y - 4} textAnchor="end" fontSize={11} fill="var(--color-muted)">
        {text}
      </text>
    </g>
  )

  const title = (y: number, text: string) => (
    <text x={margin.left} y={y - 10} fontSize={12} fill="var(--color-soft)">
      {text}
    </text>
  )

  const hovered = hover === null ? null : buckets[hover]
  const hoveredRate = hover === null ? null : rates[hover]
  const hoveredPing = hover === null ? null : pings[hover]

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg width={width} height={height} className="block" onMouseLeave={() => setHover(null)} role="img" aria-label={`${labels.hits}, ${labels.rate}, ${labels.ping}`}>
          <defs>
            <clipPath id={`${id}-rate-over`}>
              <rect x={0} y={0} width={width} height={yRate(0.1)} />
            </clipPath>
            <clipPath id={`${id}-ping-over`}>
              <rect x={0} y={0} width={width} height={yPing(maxPingMs)} />
            </clipPath>
          </defs>

          {/* hits */}
          {title(panel.hits.top, labels.hits)}
          {axis(hitTicks, yHits, (v) => formatNumber(v, lang), 'h')}
          {buckets.map((bucket, index) => {
            const x = margin.left + index * band + (band - barW) / 2
            const total = bucket.confirmed + bucket.rejected
            const confirmedTop = yHits(bucket.confirmed)
            const active = hover === index
            return (
              <g key={bucket.start}>
                {bucket.confirmed > 0 && <rect x={x} y={confirmedTop} width={barW} height={yHits(0) - confirmedTop} fill={active ? 'var(--color-bar-hover)' : 'var(--color-bar)'} />}
                {bucket.rejected > 0 && (
                  <rect x={x} y={yHits(total)} width={barW} height={Math.max(1, confirmedTop - yHits(total) - (bucket.confirmed > 0 ? 1 : 0))} fill="var(--color-negative)" />
                )}
              </g>
            )
          })}

          {/* rejection rate */}
          {title(panel.rate.top, labels.rate)}
          {axis(rateTicks, yRate, (v) => formatPercentTick(v, lang), 'r')}
          {reference(yRate(0.05), labels.watch, 'r5')}
          {reference(yRate(0.1), labels.degraded, 'r10')}
          {rateRuns.map((d) => (
            <g key={`r${d}`}>
              <path d={d} fill="none" stroke="var(--color-soft)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
              <path d={d} fill="none" stroke="var(--color-negative)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" clipPath={`url(#${id}-rate-over)`} />
            </g>
          ))}
          {lone(rates).map((i) => (
            <circle key={`rl${i}`} cx={cx(i)} cy={yRate(rates[i] as number)} r={2.5} fill={(rates[i] as number) >= 0.1 ? 'var(--color-negative)' : 'var(--color-soft)'} />
          ))}

          {/* ping */}
          {title(panel.ping.top, labels.ping)}
          {axis(pingTicks, yPing, (v) => `${formatNumber(v, lang)}`, 'p')}
          {reference(yPing(maxPingMs), labels.limit, 'p180')}
          {pingRuns.map((d) => (
            <g key={`p${d}`}>
              <path d={d} fill="none" stroke="var(--color-soft)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
              <path d={d} fill="none" stroke="var(--color-negative)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" clipPath={`url(#${id}-ping-over)`} />
            </g>
          ))}
          {lone(pings).map((i) => (
            <circle key={`pl${i}`} cx={cx(i)} cy={yPing(pings[i] as number)} r={2.5} fill={(pings[i] as number) > maxPingMs ? 'var(--color-negative)' : 'var(--color-soft)'} />
          ))}

          {/* crosshair */}
          {hover !== null && (
            <g pointerEvents="none">
              <line x1={cx(hover)} x2={cx(hover)} y1={panel.hits.top} y2={panel.ping.top + panel.ping.height} stroke="var(--color-control)" />
              {hoveredRate !== null && (
                <circle cx={cx(hover)} cy={yRate(hoveredRate)} r={4} fill={hoveredRate >= 0.1 ? 'var(--color-negative)' : 'var(--color-ink)'} stroke="var(--color-surface)" strokeWidth={2} />
              )}
              {hoveredPing !== null && (
                <circle cx={cx(hover)} cy={yPing(hoveredPing)} r={4} fill={hoveredPing > maxPingMs ? 'var(--color-negative)' : 'var(--color-ink)'} stroke="var(--color-surface)" strokeWidth={2} />
              )}
            </g>
          )}

          {labelIndices.map((index) => {
            const anchor = index === 0 && labelIndices.length > 1 ? 'start' : index === buckets.length - 1 ? 'end' : 'middle'
            const x = anchor === 'start' ? margin.left + index * band + (band - barW) / 2 : anchor === 'end' ? margin.left + index * band + (band + barW) / 2 : cx(index)
            return (
              <text key={index} x={x} y={height - 8} textAnchor={anchor} {...TICK}>
                {timeFormat.format(buckets[index].start)}
              </text>
            )
          })}

          {buckets.map((bucket, index) => (
            <rect key={`hit${bucket.start}`} x={margin.left + index * band} y={panel.hits.top} width={band} height={panel.ping.top + panel.ping.height - panel.hits.top} fill="transparent" onMouseEnter={() => setHover(index)} />
          ))}
        </svg>
      )}
      {hovered && hover !== null && (
        <Tooltip x={cx(hover)} y={panel.hits.top} width={width}>
          <p className="text-muted">
            {fullFormat.format(hovered.start)}
            {size > 1 ? ` · ${size} h` : ''}
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.hits}</span>
            <span className="fig text-ink">{formatNumber(hovered.confirmed + hovered.rejected, lang)}</span>
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.rejected}</span>
            <span className={hoveredRate !== null && hoveredRate >= 0.1 ? 'fig text-pill-negative-ink' : 'fig text-ink'}>
              {formatNumber(hovered.rejected, lang)} · {formatPercent(hoveredRate, lang)}
            </span>
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.ping}</span>
            <span className={hoveredPing !== null && hoveredPing > maxPingMs ? 'fig text-pill-negative-ink' : 'fig text-ink'}>
              {formatNumber(hoveredPing, lang, 0)} ms
            </span>
          </p>
        </Tooltip>
      )}
    </div>
  )
}

/* ------------------------------------------------------------------ rejection × ping curve */

export interface CurveLabels {
  x: string
  y: string
  interval: string
  few: string
  caption: (hits: string, rejected: string) => string
}

const binLabel = (bin: CurveBin) => (bin.toMs === null ? `≥ ${bin.fromMs} ms` : `${bin.fromMs}–${bin.toMs} ms`)

/**
 * Estimated rejection rate along ping, with its 95% interval as a band. The curve turns red past the ping limit;
 * steps with too few raw hits leave a gap instead of a guess.
 */
export function RejectionCurve({
  bins,
  step,
  lang,
  labels,
  height = 280,
  maxPingMs = MAX_PING_MS,
}: {
  bins: CurveBin[]
  step: number
  lang: Lang
  labels: CurveLabels
  height?: number
  maxPingMs?: number
}) {
  const id = useId().replace(/:/g, '')
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)

  const margin = { top: 22, right: 12, bottom: 44, left: 42 }
  const innerW = Math.max(0, width - margin.left - margin.right)
  const innerH = height - margin.top - margin.bottom

  const present = bins.filter((bin) => bin.hits > 0)
  const lastFrom = present.length ? Math.max(...present.map((bin) => bin.fromMs)) : maxPingMs
  const xTicks = niceTicks(Math.max(maxPingMs * 1.4, lastFrom + step), width > 0 && width < 420 ? 3 : 4, 0, true)
  const xTop = xTicks[xTicks.length - 1]
  const yTicks = niceTicks(Math.max(0.1, ...present.map((bin) => bin.high ?? 0)), 4)
  const yTop = yTicks[yTicks.length - 1]
  const x = (ms: number) => margin.left + (Math.min(ms, xTop) / xTop) * innerW
  const y = (rate: number) => margin.top + innerH - (Math.min(rate, yTop) / yTop) * innerH
  const centre = (bin: CurveBin) => bin.fromMs + step / 2

  const sorted = [...present].sort((a, b) => a.fromMs - b.fromMs)
  // Consecutive steps only: a missing step breaks the line.
  const withRate = (bin: CurveBin) => bin.rate !== null
  const segments: CurveBin[][] = []
  for (const run of runs(sorted, withRate)) {
    let current: CurveBin[] = []
    for (const bin of run) {
      if (current.length && bin.fromMs - current[current.length - 1].fromMs > step) {
        segments.push(current)
        current = []
      }
      current.push(bin)
    }
    if (current.length) segments.push(current)
  }

  const hovered = hover === null ? null : sorted[hover]

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg
          width={width}
          height={height}
          className="block"
          role="img"
          aria-label={`${labels.y} × ${labels.x}`}
          onMouseLeave={() => setHover(null)}
          onMouseMove={(event) => {
            if (!sorted.length) return
            const box = event.currentTarget.getBoundingClientRect()
            const ms = ((event.clientX - box.left - margin.left) / innerW) * xTop
            let best = 0
            sorted.forEach((bin, index) => {
              if (Math.abs(centre(bin) - ms) < Math.abs(centre(sorted[best]) - ms)) best = index
            })
            setHover(best)
          }}
        >
          <defs>
            <clipPath id={`${id}-over`}>
              <rect x={x(maxPingMs)} y={0} width={width} height={height} />
            </clipPath>
          </defs>
          {yTicks.map((tick) => (
            <g key={`y${tick}`}>
              <line x1={margin.left} x2={width - margin.right} y1={y(tick)} y2={y(tick)} stroke={tick === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
              <text x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end" {...TICK}>
                {formatPercentTick(tick, lang)}
              </text>
            </g>
          ))}
          {xTicks.map((tick, index) => (
            <text key={`x${tick}`} x={x(tick)} y={height - 26} textAnchor={index === 0 ? 'start' : index === xTicks.length - 1 ? 'end' : 'middle'} {...TICK}>
              {formatNumber(tick, lang)}
            </text>
          ))}
          <text x={width - margin.right} y={height - 4} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.x}
          </text>
          <text x={margin.left} y={margin.top - 10} fontSize={12} fill="var(--color-muted)">
            {labels.y}
          </text>

          {/* validation limit */}
          <line x1={x(maxPingMs)} x2={x(maxPingMs)} y1={margin.top} y2={y(0)} stroke="var(--color-muted)" strokeDasharray="3 3" />
          <text x={x(maxPingMs) + 6} y={margin.top + 10} fontSize={11} fill="var(--color-muted)">
            {maxPingMs} ms
          </text>

          {segments.map((segment) => {
            const top = segment.map((bin): [number, number] => [x(centre(bin)), y(bin.high ?? bin.rate ?? 0)])
            const bottom = segment.map((bin): [number, number] => [x(centre(bin)), y(bin.low ?? bin.rate ?? 0)]).reverse()
            const line = path(segment.map((bin) => [x(centre(bin)), y(bin.rate as number)]))
            return (
              <g key={segment[0].fromMs}>
                <path d={`${path([...top, ...bottom])}Z`} fill="var(--color-soft)" opacity={0.1} />
                <path d={`${path([...top, ...bottom])}Z`} fill="var(--color-negative)" opacity={0.16} clipPath={`url(#${id}-over)`} />
                {segment.length === 1 ? (
                  <circle cx={x(centre(segment[0]))} cy={y(segment[0].rate as number)} r={2.5} fill="var(--color-soft)" />
                ) : (
                  <>
                    <path d={line} fill="none" stroke="var(--color-soft)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
                    <path d={line} fill="none" stroke="var(--color-negative)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" clipPath={`url(#${id}-over)`} />
                  </>
                )}
              </g>
            )
          })}

          {/* thin steps: a tick on the baseline says "there is data here, too little to rate" */}
          {sorted
            .filter((bin) => bin.rate === null)
            .map((bin) => (
              <line key={`thin${bin.fromMs}`} x1={x(centre(bin))} x2={x(centre(bin))} y1={y(0) - 4} y2={y(0)} stroke="var(--color-muted)" />
            ))}

          {hovered && (
            <g pointerEvents="none">
              <line x1={x(centre(hovered))} x2={x(centre(hovered))} y1={margin.top} y2={y(0)} stroke="var(--color-control)" />
              {hovered.rate !== null && (
                <circle
                  cx={x(centre(hovered))}
                  cy={y(hovered.rate)}
                  r={4}
                  fill={hovered.fromMs >= maxPingMs ? 'var(--color-negative)' : 'var(--color-ink)'}
                  stroke="var(--color-surface)"
                  strokeWidth={2}
                />
              )}
            </g>
          )}
        </svg>
      )}
      {hovered && (
        <Tooltip x={x(centre(hovered))} y={margin.top} width={width}>
          <p className="text-muted">{binLabel(hovered)}</p>
          {hovered.rate === null ? (
            <p className="text-soft">{labels.few}</p>
          ) : (
            <>
              <p className="flex justify-between gap-3">
                <span className="text-soft">{labels.y}</span>
                <span className={hovered.fromMs >= maxPingMs ? 'fig text-pill-negative-ink' : 'fig text-ink'}>{formatPercent(hovered.rate, lang)}</span>
              </p>
              <p className="flex justify-between gap-3">
                <span className="text-soft">{labels.interval}</span>
                <span className="fig text-soft">
                  {formatPercentTick(hovered.low ?? 0, lang)}–{formatPercentTick(hovered.high ?? 0, lang)}
                </span>
              </p>
            </>
          )}
          <p className="fig text-muted">{labels.caption(formatNumber(hovered.hits, lang), formatNumber(hovered.rejected, lang))}</p>
        </Tooltip>
      )}
    </div>
  )
}

/* ------------------------------------------------------------------ ping × distance rate grid */

export interface GridLabels {
  x: string
  y: string
  rate: string
  few: string
  caption: (hits: string, rejected: string) => string
}

/** Rejection rate over ping × distance, one cell per step, with the validation limits drawn over it. */
export function RateGrid({
  cells,
  pingStep,
  distanceStep,
  lang,
  labels,
  height = 300,
  maxPingMs = MAX_PING_MS,
  maxDistanceStuds = MAX_DISTANCE_STUDS,
}: {
  cells: GridCell[]
  pingStep: number
  distanceStep: number
  lang: Lang
  labels: GridLabels
  height?: number
  maxPingMs?: number
  maxDistanceStuds?: number
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<GridCell | null>(null)

  const margin = { top: 14, right: 12, bottom: 46, left: 40 }
  const innerW = Math.max(0, width - margin.left - margin.right)
  const innerH = height - margin.top - margin.bottom
  const maxPing = cells.length ? Math.max(...cells.map((cell) => cell.pingMs)) + pingStep : maxPingMs
  const maxDistance = cells.length ? Math.max(...cells.map((cell) => cell.distanceStuds)) + distanceStep : maxDistanceStuds
  const xTicks = niceTicks(Math.max(maxPingMs * 1.4, maxPing), width > 0 && width < 420 ? 3 : 5, 0, true)
  const yTicks = niceTicks(Math.max(maxDistanceStuds * 1.4, maxDistance), 4, 0, true)
  const xTop = xTicks[xTicks.length - 1]
  const yTop = yTicks[yTicks.length - 1]
  const x = (ms: number) => margin.left + (Math.min(ms, xTop) / xTop) * innerW
  const y = (studs: number) => margin.top + innerH - (Math.min(studs, yTop) / yTop) * innerH

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg width={width} height={height} className="block" role="img" aria-label={`${labels.rate}: ${labels.x} × ${labels.y}`} onMouseLeave={() => setHover(null)}>
          {yTicks.map((tick) => (
            <g key={`y${tick}`}>
              <line x1={margin.left} x2={width - margin.right} y1={y(tick)} y2={y(tick)} stroke={tick === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
              <text x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end" {...TICK}>
                {formatNumber(tick, lang)}
              </text>
            </g>
          ))}
          {xTicks.map((tick, index) => (
            <text key={`x${tick}`} x={x(tick)} y={height - 26} textAnchor={index === 0 ? 'start' : index === xTicks.length - 1 ? 'end' : 'middle'} {...TICK}>
              {formatNumber(tick, lang)}
            </text>
          ))}
          <text x={width - margin.right} y={height - 4} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.x}
          </text>
          <text x={margin.left + 6} y={margin.top + 12} fontSize={12} fill="var(--color-muted)">
            {labels.y}
          </text>

          {cells.map((cell) => {
            const left = x(cell.pingMs) + 0.5
            const right = x(cell.pingMs + pingStep) - 0.5
            const top = y(cell.distanceStuds + distanceStep) + 0.5
            const bottom = y(cell.distanceStuds) - 0.5
            const active = hover === cell
            return (
              <rect
                key={`${cell.pingMs}:${cell.distanceStuds}`}
                x={left}
                y={top}
                width={Math.max(1, right - left)}
                height={Math.max(1, bottom - top)}
                fill={cell.rate === null ? 'transparent' : rateColor(cell.rate)}
                stroke={active ? 'var(--color-ink)' : cell.rate === null ? 'var(--color-control)' : 'none'}
                strokeDasharray={cell.rate === null && !active ? '2 2' : undefined}
                strokeWidth={1}
                onMouseEnter={() => setHover(cell)}
              />
            )
          })}

          <g pointerEvents="none">
            <line x1={x(maxPingMs)} x2={x(maxPingMs)} y1={margin.top} y2={y(0)} stroke="var(--color-ink)" strokeOpacity={0.7} strokeDasharray="3 3" />
            <line x1={margin.left} x2={width - margin.right} y1={y(maxDistanceStuds)} y2={y(maxDistanceStuds)} stroke="var(--color-ink)" strokeOpacity={0.7} strokeDasharray="3 3" />
            <text x={x(maxPingMs) + 6} y={margin.top + 12} fontSize={11} fill="var(--color-soft)">
              {maxPingMs} ms
            </text>
            <text x={width - margin.right} y={y(maxDistanceStuds) - 5} textAnchor="end" fontSize={11} fill="var(--color-soft)">
              {maxDistanceStuds} studs
            </text>
          </g>
        </svg>
      )}
      {hover && (
        <Tooltip x={x(hover.pingMs + pingStep)} y={Math.max(0, y(hover.distanceStuds + distanceStep) - 8)} width={width}>
          <p className="fig text-muted">
            {hover.pingMs}–{hover.pingMs + pingStep} ms · {formatNumber(hover.distanceStuds, lang, 1)}–{formatNumber(hover.distanceStuds + distanceStep, lang, 1)} st
          </p>
          {hover.rate === null ? (
            <p className="text-soft">{labels.few}</p>
          ) : (
            <p className="flex justify-between gap-3">
              <span className="text-soft">{labels.rate}</span>
              <span className="fig text-ink">{formatPercent(hover.rate, lang)}</span>
            </p>
          )}
          <p className="fig text-muted">{labels.caption(formatNumber(hover.hits, lang), formatNumber(hover.rejected, lang))}</p>
        </Tooltip>
      )}
    </div>
  )
}

/* ------------------------------------------------------------------ per-server heat strip */

const STRIP_MIN_HITS = 10

/** A server's rejection rate across the window, one cell per hour (or block of hours), on the shared scale. */
export function HeatStrip({ cells, sinceUtc, lang, labels }: { cells: HourCell[]; sinceUtc: string; lang: Lang; labels: { few: string; none: string } }) {
  const hourMs = 3_600_000
  const start = Date.parse(sinceUtc)
  const end = Math.floor(Date.now() / hourMs) * hourMs
  const hours = Math.max(1, Math.round((end - start) / hourMs) + 1)
  const size = Math.ceil(hours / 24)
  const count = Math.ceil(hours / size)
  const buckets = Array.from({ length: count }, (_, i) => ({ start: start + i * size * hourMs, hits: 0, rejected: 0 }))
  for (const cell of cells) {
    const index = Math.floor((Date.parse(cell.hourUtc) - start) / (size * hourMs))
    if (index >= 0 && index < count) {
      buckets[index].hits += cell.hits
      buckets[index].rejected += cell.rejected
    }
  }
  const cellW = 6
  const gap = 1.5
  const format = new Intl.DateTimeFormat(lang, { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false })
  return (
    <svg width={count * (cellW + gap) - gap} height={16} className="block" role="img" aria-label={labels.none}>
      {buckets.map((bucket, i) => {
        const rate = bucket.hits >= STRIP_MIN_HITS ? bucket.rejected / bucket.hits : null
        const text = `${format.format(bucket.start)}${size > 1 ? ` · ${size} h` : ''} · ${
          bucket.hits === 0 ? labels.none : rate === null ? `${formatNumber(bucket.hits, lang)} hits · ${labels.few}` : `${formatPercent(rate, lang)} · ${formatNumber(bucket.hits, lang)} hits`
        }`
        return (
          <rect
            key={bucket.start}
            x={i * (cellW + gap) + 0.5}
            y={0.5}
            width={cellW - 1}
            height={15}
            rx={1}
            fill={bucket.hits === 0 ? 'transparent' : rate === null ? 'transparent' : rateColor(rate)}
            stroke={bucket.hits === 0 ? 'var(--color-rule)' : rate === null ? 'var(--color-control)' : 'none'}
          >
            <title>{text}</title>
          </rect>
        )
      })}
    </svg>
  )
}

/* ------------------------------------------------------------------ parry timing distribution curves */

/** Monotone cubic spline (Fritsch-Carlson) for strictly increasing x; never overshoots zero or peaks. */
function monotonePath(points: Array<[number, number]>): string {
  const n = points.length
  if (n === 0) return ''
  if (n === 1) return `M${points[0][0].toFixed(1)},${points[0][1].toFixed(1)}`
  if (n === 2) return path(points)

  const d: number[] = []
  for (let i = 0; i < n - 1; i++) {
    const dx = points[i + 1][0] - points[i][0]
    d.push(dx === 0 ? 0 : (points[i + 1][1] - points[i][1]) / dx)
  }

  const m: number[] = new Array(n).fill(0)
  m[0] = d[0]
  m[n - 1] = d[n - 2]
  for (let i = 1; i < n - 1; i++) {
    m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2
  }

  for (let i = 0; i < n - 1; i++) {
    if (d[i] === 0) {
      m[i] = 0
      m[i + 1] = 0
    } else {
      const a = m[i] / d[i]
      const b = m[i + 1] / d[i]
      const s = a * a + b * b
      if (s > 9) {
        const t = 3 / Math.sqrt(s)
        m[i] = t * a * d[i]
        m[i + 1] = t * b * d[i]
      }
    }
  }

  const parts = [`M${points[0][0].toFixed(1)},${points[0][1].toFixed(1)}`]
  for (let i = 0; i < n - 1; i++) {
    const [x0, y0] = points[i]
    const [x1, y1] = points[i + 1]
    const step = (x1 - x0) / 3
    parts.push(
      `C${(x0 + step).toFixed(1)},${(y0 + m[i] * step).toFixed(1)} ${(x1 - step).toFixed(1)},${(y1 - m[i + 1] * step).toFixed(1)} ${x1.toFixed(1)},${y1.toFixed(1)}`,
    )
  }
  return parts.join('')
}

export interface ParryTimingLabels {
  x: string
  success: string
  fail: string
  center: string
}

/** Distribution curves of parry timing offsets (ms): negative = early, positive = late, 0 = window center. */
export function ParryTimingChart({
  bins,
  lang,
  labels,
  height = 200,
}: {
  bins: ParryTimingBin[]
  lang: Lang
  labels: ParryTimingLabels
  height?: number
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)

  const margin = { top: 22, right: 12, bottom: 42, left: 42 }
  const innerW = Math.max(0, width - margin.left - margin.right)
  const innerH = height - margin.top - margin.bottom

  const maxCount = Math.max(1, ...bins.map((b) => Math.max(b.success, b.fail)))
  const yTicks = niceTicks(maxCount, 3, 0, true)
  const yTop = yTicks[yTicks.length - 1]
  const y = (v: number) => margin.top + innerH - (v / yTop) * innerH
  const baseY = y(0)

  const band = bins.length > 0 ? innerW / bins.length : 0
  const minMs = bins.length ? bins[0].fromMs : -200
  const maxMs = bins.length ? bins[bins.length - 1].toMs : 200
  const xMs = (ms: number) => margin.left + ((ms - minMs) / Math.max(1, maxMs - minMs)) * innerW
  const cx = (index: number) => xMs((bins[index].fromMs + bins[index].toMs) / 2)
  const xTickValues = [-200, -120, -60, 0, 60, 120, 200].filter((v) => v >= minMs && v <= maxMs)
  const hovered = hover === null ? null : bins[hover]

  const successPoints: Array<[number, number]> = bins.map((bin, i) => [cx(i), y(bin.success)])
  const failPoints: Array<[number, number]> = bins.map((bin, i) => [cx(i), y(bin.fail)])
  const successLine = monotonePath(successPoints)
  const failLine = monotonePath(failPoints)
  const areaOf = (line: string, pts: Array<[number, number]>) =>
    pts.length >= 2 ? `${line}L${pts[pts.length - 1][0].toFixed(1)},${baseY.toFixed(1)}L${pts[0][0].toFixed(1)},${baseY.toFixed(1)}Z` : ''

  const fmtSigned = (ms: number) => (ms > 0 ? `+${ms}` : `${ms}`)

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg
          width={width}
          height={height}
          className="block"
          role="img"
          aria-label={labels.x}
          onMouseLeave={() => setHover(null)}
          onMouseMove={(event) => {
            if (!bins.length) return
            const box = event.currentTarget.getBoundingClientRect()
            const rel = event.clientX - box.left - margin.left
            const idx = Math.max(0, Math.min(bins.length - 1, Math.floor(rel / Math.max(1, band))))
            setHover(idx)
          }}
        >
          {yTicks.map((tick) => (
            <g key={`y${tick}`}>
              <line x1={margin.left} x2={width - margin.right} y1={y(tick)} y2={y(tick)} stroke={tick === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
              <text x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end" {...TICK}>
                {formatNumber(tick, lang)}
              </text>
            </g>
          ))}

          {/* 0 ms reference */}
          <line x1={xMs(0)} x2={xMs(0)} y1={margin.top} y2={baseY} stroke="var(--color-ink)" strokeOpacity={0.55} strokeDasharray="3 3" pointerEvents="none" />
          <text x={xMs(0)} y={margin.top - 6} textAnchor="middle" fontSize={11} fill="var(--color-muted)" pointerEvents="none">
            {labels.center}
          </text>

          {/* success & fail distribution curves */}
          {successPoints.length >= 2 && (
            <g pointerEvents="none">
              <path d={areaOf(successLine, successPoints)} fill="var(--color-positive)" opacity={0.14} />
              <path d={successLine} fill="none" stroke="var(--color-positive)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
            </g>
          )}
          {failPoints.length >= 2 && (
            <g pointerEvents="none">
              <path d={areaOf(failLine, failPoints)} fill="var(--color-negative)" opacity={0.16} />
              <path d={failLine} fill="none" stroke="var(--color-negative)" strokeWidth={2} strokeLinejoin="round" strokeLinecap="round" />
            </g>
          )}

          {/* hover crosshair and points */}
          {hovered && hover !== null && (
            <g pointerEvents="none">
              <line x1={cx(hover)} x2={cx(hover)} y1={margin.top} y2={baseY} stroke="var(--color-control)" />
              <circle cx={cx(hover)} cy={y(hovered.success)} r={3.5} fill="var(--color-positive)" stroke="var(--color-surface)" strokeWidth={2} />
              <circle cx={cx(hover)} cy={y(hovered.fail)} r={3.5} fill="var(--color-negative)" stroke="var(--color-surface)" strokeWidth={2} />
            </g>
          )}

          {xTickValues.map((ms, index) => (
            <text
              key={`x${ms}`}
              x={xMs(ms)}
              y={height - 24}
              textAnchor={index === 0 ? 'start' : index === xTickValues.length - 1 ? 'end' : 'middle'}
              {...TICK}
            >
              {fmtSigned(ms)}
            </text>
          ))}
          <text x={width - margin.right} y={height - 4} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.x}
          </text>
        </svg>
      )}
      {hovered && hover !== null && (
        <Tooltip x={cx(hover)} y={margin.top} width={width}>
          <p className="fig text-muted">
            {fmtSigned(hovered.fromMs)}..{fmtSigned(hovered.toMs)} ms
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.success}</span>
            <span className="fig text-ink">{formatNumber(hovered.success, lang)}</span>
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.fail}</span>
            <span className={hovered.fail > 0 ? 'fig text-pill-negative-ink' : 'fig text-ink'}>
              {formatNumber(hovered.fail, lang)}
            </span>
          </p>
        </Tooltip>
      )}
    </div>
  )
}
