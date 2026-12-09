import { useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { formatNumber, formatPercent, formatPercentTick } from '@/lib/format'
import type { Lang } from '@/lib/i18n'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, type OverviewPoint } from '@/lib/types'
import { cn } from '@/lib/utils'

/* ------------------------------------------------------------------ scales */

/** Round step (1, 2, 2.5, 5 × 10^k) so that `count` steps cover `range`. */
function niceStep(range: number, count: number): number {
  const raw = Math.max(range, 1e-9) / Math.max(count, 1)
  const power = 10 ** Math.floor(Math.log10(raw))
  const unit = raw / power
  const nice = unit <= 1 ? 1 : unit <= 2 ? 2 : unit <= 2.5 ? 2.5 : unit <= 5 ? 5 : 10
  return nice * power
}

/** Ticks from `min` to a top strictly above `max` (the line never touches the plot's edge). */
export function niceTicks(max: number, count = 4, min = 0, integer = false): number[] {
  let step = niceStep(max - min, count)
  if (integer) step = Math.max(1, Math.ceil(step))
  const start = Math.floor(min / step) * step
  const ticks: number[] = []
  for (let value = start; value <= max + step * 0.001 || ticks.length < 2; value += step) {
    ticks.push(Number(value.toFixed(10)))
  }
  if (ticks[ticks.length - 1] <= max) ticks.push(Number((ticks[ticks.length - 1] + step).toFixed(10)))
  return ticks
}

export function useWidth<T extends HTMLElement>(): [React.RefObject<T | null>, number] {
  const ref = useRef<T>(null)
  const [width, setWidth] = useState(0)
  useLayoutEffect(() => {
    const element = ref.current
    if (!element) return
    const observer = new ResizeObserver(([entry]) => setWidth(Math.floor(entry.contentRect.width)))
    observer.observe(element)
    setWidth(Math.floor(element.getBoundingClientRect().width))
    return () => observer.disconnect()
  }, [])
  return [ref, width]
}

export const TICK = { fontSize: 12, fill: 'var(--color-muted)' } as const

/* ------------------------------------------------------------------ shared bits */

/** A legend swatch is the mark it explains, scaled down. */
export function LegendItem({ swatch, label }: { swatch: 'bar' | 'negative' | 'positive' | 'line-positive' | 'line-negative' | 'dot-muted' | 'dot-negative' | 'dash'; label: string }) {
  return (
    <span className="inline-flex items-center gap-1.5 text-xs text-muted">
      {swatch === 'bar' && <span className="size-2 bg-bar" />}
      {swatch === 'negative' && <span className="size-2 bg-negative" />}
      {swatch === 'positive' && <span className="size-2 bg-positive" />}
      {swatch === 'line-positive' && <span className="w-3 border-t-2 border-positive" />}
      {swatch === 'line-negative' && <span className="w-3 border-t-2 border-negative" />}
      {swatch === 'dot-muted' && <span className="size-1.5 rounded-full bg-muted/70" />}
      {swatch === 'dot-negative' && <span className="size-1.5 rounded-full bg-negative" />}
      {swatch === 'dash' && <span className="w-3 border-t border-dashed border-muted" />}
      {label}
    </span>
  )
}

export function Tooltip({ x, y, width, children }: { x: number; y: number; width: number; children: ReactNode }) {
  const left = Math.min(Math.max(x + 12, 0), Math.max(0, width - 220))
  return (
    <div
      role="presentation"
      className="pointer-events-none absolute z-10 w-[208px] rounded-md border border-control bg-raised px-3 py-2 text-xs leading-5 shadow-[0_12px_28px_rgba(0,0,0,.45)]"
      style={{ left, top: Math.max(0, y) }}
    >
      {children}
    </div>
  )
}

/* ------------------------------------------------------------------ desync envelope */

/** Ping × distance of sampled hits, with the validation limits as dashed lines. Rejected hits in red. */
export function Envelope({
  points,
  lang,
  labels,
  height = 316,
  maxPingMs = MAX_PING_MS,
  maxDistanceStuds = MAX_DISTANCE_STUDS,
}: {
  points: Array<[number, number, number]>
  lang: Lang
  labels: { x: string; y: string }
  height?: number
  maxPingMs?: number
  maxDistanceStuds?: number
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const margin = { top: 14, right: 12, bottom: 46, left: 40 }
  const innerW = Math.max(0, width - margin.left - margin.right)
  const innerH = height - margin.top - margin.bottom

  const { xTicks, yTicks, clipped } = useMemo(() => {
    const pings = points.map((p) => p[0]).sort((a, b) => a - b)
    const dists = points.map((p) => p[1]).sort((a, b) => a - b)
    const p99 = (values: number[]) => (values.length ? values[Math.min(values.length - 1, Math.floor(values.length * 0.99))] : 0)
    const xMax = Math.max(maxPingMs * 1.4, p99(pings) * 1.05)
    const yMax = Math.max(maxDistanceStuds * 1.5, p99(dists) * 1.05)
    const xt = niceTicks(xMax, width > 0 && width < 420 ? 3 : 5, 0, true)
    const yt = niceTicks(yMax, 4, 0, true)
    const xTop = xt[xt.length - 1]
    const yTop = yt[yt.length - 1]
    return { xTicks: xt, yTicks: yt, clipped: points.filter((p) => p[0] > xTop || p[1] > yTop).length }
  }, [points, width, maxPingMs, maxDistanceStuds])

  const xTop = xTicks[xTicks.length - 1]
  const yTop = yTicks[yTicks.length - 1]
  const x = (value: number) => margin.left + (Math.min(value, xTop) / xTop) * innerW
  const y = (value: number) => margin.top + innerH - (Math.min(value, yTop) / yTop) * innerH
  const confirmed = points.filter((p) => p[2] === 0)
  const rejected = points.filter((p) => p[2] === 1)

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg width={width} height={height} className="block" role="img" aria-label={`${labels.x} × ${labels.y}`}>
          {yTicks.map((tick) => (
            <g key={`y${tick}`}>
              <line x1={margin.left} x2={width - margin.right} y1={y(tick)} y2={y(tick)} stroke={tick === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
              <text x={margin.left - 8} y={y(tick)} dy="0.32em" textAnchor="end" {...TICK}>
                {formatNumber(tick, lang)}
              </text>
            </g>
          ))}
          {xTicks.map((tick, index) => (
            <text
              key={`x${tick}`}
              x={x(tick)}
              y={height - 26}
              textAnchor={index === 0 ? 'start' : index === xTicks.length - 1 ? 'end' : 'middle'}
              {...TICK}
            >
              {formatNumber(tick, lang)}
            </text>
          ))}
          {confirmed.map((p, index) => (
            <circle key={`c${index}`} cx={x(p[0])} cy={y(p[1])} r={1.6} fill="var(--color-muted)" opacity={0.42} />
          ))}
          {rejected.map((p, index) => (
            <circle key={`r${index}`} cx={x(p[0])} cy={y(p[1])} r={2} fill="var(--color-negative)" opacity={0.85} />
          ))}
          <line x1={x(maxPingMs)} x2={x(maxPingMs)} y1={margin.top} y2={y(0)} stroke="var(--color-soft)" strokeDasharray="3 3" />
          <line x1={margin.left} x2={width - margin.right} y1={y(maxDistanceStuds)} y2={y(maxDistanceStuds)} stroke="var(--color-soft)" strokeDasharray="3 3" />
          <text x={x(maxPingMs) + 6} y={margin.top + 4} dy="0.6em" fontSize={12} fill="var(--color-soft)">
            {maxPingMs} ms
          </text>
          <text x={width - margin.right} y={y(maxDistanceStuds) - 6} textAnchor="end" fontSize={12} fill="var(--color-soft)">
            {maxDistanceStuds} studs
          </text>
          <text x={margin.left + 4} y={margin.top + 4} dy="0.6em" fontSize={12} fill="var(--color-muted)">
            {labels.y}
          </text>
          <text x={width - margin.right} y={height - 4} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.x}
            {clipped > 0 ? ` · +${formatNumber(clipped, lang)} ›` : ''}
          </text>
        </svg>
      )}
    </div>
  )
}

/* ------------------------------------------------------------------ weapon map */

export interface WeaponPoint {
  name: string
  hitRate: number
  parryRate: number
  attempts: number
  flagged: boolean
}

/** Hit rate × parry suffered, one labelled dot per weapon, the medians as a dashed cross. */
export function WeaponMap({
  weapons,
  medians,
  lang,
  labels,
  height = 316,
}: {
  weapons: WeaponPoint[]
  medians: { hit: number | null; parry: number | null }
  lang: Lang
  labels: { x: string; y: string; median: string }
  height?: number
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const margin = { top: 14, right: 16, bottom: 46, left: 44 }
  const innerW = Math.max(0, width - margin.left - margin.right)
  const innerH = height - margin.top - margin.bottom

  const hits = weapons.map((w) => w.hitRate)
  const parries = weapons.map((w) => w.parryRate)
  const xMin = Math.max(0, Math.floor((Math.min(...hits, 1) - 0.05) * 20) / 20)
  const xTicks = niceTicks(Math.min(1, Math.max(...hits, 0) + 0.04), innerW < 360 ? 3 : 4, xMin)
  const yTicks = niceTicks(Math.max(...parries, 0.05) * 1.15, 4, 0)
  const x0 = xTicks[0]
  const x1 = xTicks[xTicks.length - 1]
  const y1 = yTicks[yTicks.length - 1]
  const x = (value: number) => margin.left + ((value - x0) / (x1 - x0)) * innerW
  const y = (value: number) => margin.top + innerH - (value / y1) * innerH

  // Labels to the right of their dot; nudged down when they would overlap a previous one.
  const placed: Array<{ w: WeaponPoint; lx: number; ly: number; anchor: 'start' | 'end' }> = []
  for (const w of [...weapons].sort((a, b) => b.parryRate - a.parryRate)) {
    const cx = x(w.hitRate)
    const anchor = cx > width - 140 ? 'end' : 'start'
    const lx = anchor === 'start' ? cx + 9 : cx - 9
    let ly = y(w.parryRate)
    const textW = w.name.length * 6.6
    for (const other of placed) {
      const otherW = other.w.name.length * 6.6
      const a0 = anchor === 'start' ? lx : lx - textW
      const b0 = other.anchor === 'start' ? other.lx : other.lx - otherW
      const overlapX = a0 < b0 + otherW && b0 < a0 + textW
      if (overlapX && Math.abs(other.ly - ly) < 14) ly = other.ly + 14
    }
    placed.push({ w, lx, ly, anchor })
  }

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg width={width} height={height} className="block" role="img" aria-label={`${labels.x} × ${labels.y}`}>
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
              {formatPercentTick(tick, lang)}
            </text>
          ))}
          {medians.hit !== null && (
            <line x1={x(medians.hit)} x2={x(medians.hit)} y1={margin.top} y2={y(0)} stroke="var(--color-control)" strokeDasharray="3 3" />
          )}
          {medians.parry !== null && (
            <line x1={margin.left} x2={width - margin.right} y1={y(medians.parry)} y2={y(medians.parry)} stroke="var(--color-control)" strokeDasharray="3 3" />
          )}
          {medians.hit !== null && (
            <text x={x(medians.hit) + 6} y={margin.top + 4} dy="0.6em" fontSize={12} fill="var(--color-muted)">
              {labels.median}
            </text>
          )}
          {placed.map(({ w, lx, ly, anchor }) => (
            <g key={w.name}>
              <circle cx={x(w.hitRate)} cy={y(w.parryRate)} r={4.5} fill={w.flagged ? 'var(--color-negative)' : 'var(--color-ink)'} />
              <text x={lx} y={ly} dy="0.32em" textAnchor={anchor} fontSize={12} fill={w.flagged ? 'var(--color-pill-negative-ink)' : 'var(--color-soft)'}>
                {w.name}
              </text>
            </g>
          ))}
          <text x={margin.left + 4} y={margin.top + 4} dy="0.6em" fontSize={12} fill="var(--color-muted)">
            {labels.y}
          </text>
          <text x={width - margin.right} y={height - 4} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.x}
          </text>
        </svg>
      )}
    </div>
  )
}

/* ------------------------------------------------------------------ inline bars */

/** A thin bar at the true ratio with a 1px tick at the reference (the median). */
export function Bullet({ value, reference, max = 1, bad }: { value: number | null; reference?: number | null; max?: number; bad?: boolean }) {
  if (value === null) return null
  const pct = (v: number) => `${Math.min(100, Math.max(0, (v / max) * 100))}%`
  return (
    <span className="relative inline-block h-1 w-20 rounded-full bg-raised align-middle" aria-hidden>
      <span className={cn('absolute inset-y-0 left-0 rounded-full', bad ? 'bg-negative' : 'bg-soft/70')} style={{ width: pct(value) }} />
      {reference !== null && reference !== undefined && (
        <span className="absolute -inset-y-1 w-px bg-ink" style={{ left: pct(reference) }} />
      )}
    </span>
  )
}
