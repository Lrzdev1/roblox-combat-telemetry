import { useState } from 'react'
import { niceTicks, TICK, Tooltip, useWidth } from '@/components/charts'
import { formatNumber, formatPercent, formatPercentTick } from '@/lib/format'
import type { Lang } from '@/lib/i18n'

/** |z| at or above this counts as a real change. 99%, because a screen compares a dozen rates at once. */
export const SIGNIFICANT_Z = 2.576

export interface Proportion {
  hits: number
  total: number
}

export interface Change {
  before: number
  after: number
  diff: number
  z: number
  significant: boolean
}

/** Two-proportion z-test on exact counts (no sampling: the counters are complete). */
export function compare(before: Proportion, after: Proportion): Change | null {
  if (before.total <= 0 || after.total <= 0) return null
  const p1 = before.hits / before.total
  const p2 = after.hits / after.total
  const pooled = (before.hits + after.hits) / (before.total + after.total)
  const se = Math.sqrt(pooled * (1 - pooled) * (1 / before.total + 1 / after.total))
  const z = se > 0 ? (p2 - p1) / se : 0
  return { before: p1, after: p2, diff: p2 - p1, z, significant: Math.abs(z) >= SIGNIFICANT_Z }
}

export interface DumbbellRow {
  name: string
  change: Change
  totals: { before: number; after: number }
  /** The weapon changed beyond noise in any metric: its name stays in full ink in every panel. */
  emphasis: boolean
}

export interface DumbbellLabels {
  title: string
  before: string
  after: string
  change: string
  significant: string
  noise: string
}

const ROW = 34
const NAMES = 132
const DELTA = 70

const signedPoints = (diff: number, lang: Lang) => {
  const points = new Intl.NumberFormat(lang, { minimumFractionDigits: 1, maximumFractionDigits: 1 }).format(Math.abs(diff) * 100)
  const zero = Number(points.replace(',', '.')) === 0
  return `${zero ? '±' : diff > 0 ? '+' : '−'}${points} pp`
}

/**
 * One rate per weapon before and after an update: a ring for the old version, a dot for the new one. Only changes
 * beyond noise are drawn in full ink; the rest stay grey so the eye goes to what moved.
 */
export function DumbbellPanel({ rows, lang, labels, showNames }: { rows: DumbbellRow[]; lang: Lang; labels: DumbbellLabels; showNames: boolean }) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)

  const top = 26
  const bottom = 30
  const height = top + rows.length * ROW + bottom
  const narrow = width > 0 && width < 480
  const left = showNames ? (narrow ? 104 : NAMES) : 8
  const right = narrow ? 60 : DELTA
  const plotW = Math.max(0, width - left - right)

  const values = rows.flatMap((row) => [row.change.before, row.change.after])
  const low = Math.min(...values)
  const high = Math.max(...values)
  const span = Math.max(high - low, 0.1)
  const min = Math.max(0, Math.floor((low - span * 0.15) * 20) / 20)
  const ticks = niceTicks(Math.min(1, high + span * 0.15), plotW < 160 ? 2 : plotW < 260 ? 3 : 4, min)
  const x0 = ticks[0]
  const x1 = ticks[ticks.length - 1]
  const x = (rate: number) => left + ((rate - x0) / (x1 - x0)) * plotW
  const rowY = (index: number) => top + index * ROW + ROW / 2

  const hovered = hover === null ? null : rows[hover]

  return (
    <div ref={ref} className="relative w-full" style={{ height }}>
      {width > 0 && (
        <svg width={width} height={height} className="block" role="img" aria-label={labels.title} onMouseLeave={() => setHover(null)}>
          <text x={left} y={14} fontSize={12} fill="var(--color-soft)">
            {labels.title}
          </text>
          <text x={width} y={14} textAnchor="end" fontSize={12} fill="var(--color-muted)">
            {labels.change}
          </text>

          {ticks.map((tick, index) => (
            <g key={tick}>
              <line x1={x(tick)} x2={x(tick)} y1={top} y2={height - bottom} stroke={index === 0 ? 'var(--color-control)' : 'var(--color-grid)'} />
              {/* Keep the ends; drop an inner label when it would touch its neighbour (the end labels hang inward). */}
              {(index === 0 || index === ticks.length - 1 || plotW / (ticks.length - 1) >= (index === 1 || index === ticks.length - 2 ? 72 : 44)) && (
                <text x={x(tick)} y={height - 10} textAnchor={index === 0 ? 'start' : index === ticks.length - 1 ? 'end' : 'middle'} {...TICK}>
                  {formatPercentTick(tick, lang)}
                </text>
              )}
            </g>
          ))}

          {rows.map((row, index) => {
            const y = rowY(index)
            const { before, after, diff, significant } = row.change
            const active = hover === index
            return (
              <g key={row.name}>
                {active && <rect x={0} y={y - ROW / 2} width={width} height={ROW} fill="var(--color-raised)" />}
                {index > 0 && <line x1={0} x2={width} y1={y - ROW / 2} y2={y - ROW / 2} stroke="var(--color-rule)" />}
                {showNames && (
                  <text x={0} y={y} dy="0.32em" fontSize={13} fill={row.emphasis ? 'var(--color-ink)' : 'var(--color-muted)'}>
                    {row.name.length > (narrow ? 12 : 16) ? `${row.name.slice(0, narrow ? 11 : 15)}…` : row.name}
                  </text>
                )}
                <line x1={x(before)} x2={x(after)} y1={y} y2={y} stroke={significant ? 'var(--color-ink)' : 'var(--color-control)'} strokeWidth={2} />
                <circle cx={x(before)} cy={y} r={4.5} fill="var(--color-surface)" stroke={significant ? 'var(--color-soft)' : 'var(--color-muted)'} strokeWidth={1.5} />
                <circle cx={x(after)} cy={y} r={4.5} fill={significant ? 'var(--color-ink)' : 'var(--color-muted)'} stroke="var(--color-surface)" strokeWidth={2} />
                <text x={width} y={y} dy="0.32em" textAnchor="end" className="fig" fontSize={12} fill={significant ? 'var(--color-ink)' : 'var(--color-muted)'}>
                  {signedPoints(diff, lang)}
                </text>
                <rect x={0} y={y - ROW / 2} width={width} height={ROW} fill="transparent" onMouseEnter={() => setHover(index)} />
              </g>
            )
          })}
        </svg>
      )}
      {hovered && hover !== null && (
        <Tooltip x={Math.min(x(Math.max(hovered.change.before, hovered.change.after)), width - 8)} y={rowY(hover) + 10} width={width}>
          <p className="text-muted">{hovered.name}</p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.before}</span>
            <span className="fig text-soft">
              {formatPercent(hovered.change.before, lang)} <span className="text-muted">/ {formatNumber(hovered.totals.before, lang)}</span>
            </span>
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.after}</span>
            <span className="fig text-ink">
              {formatPercent(hovered.change.after, lang)} <span className="text-muted">/ {formatNumber(hovered.totals.after, lang)}</span>
            </span>
          </p>
          <p className="flex justify-between gap-3">
            <span className="text-soft">{labels.change}</span>
            <span className={hovered.change.significant ? 'fig text-ink' : 'fig text-muted'}>{signedPoints(hovered.change.diff, lang)}</span>
          </p>
          <p className={hovered.change.significant ? 'text-soft' : 'text-muted'}>{hovered.change.significant ? labels.significant : labels.noise}</p>
        </Tooltip>
      )}
    </div>
  )
}
