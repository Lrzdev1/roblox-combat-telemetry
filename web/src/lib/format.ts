import type { Lang } from '@/lib/i18n'

export const EMPTY = '—'

type Maybe = number | null | undefined

export function formatNumber(value: Maybe, lang: Lang, digits = 0): string {
  if (value === null || value === undefined) return EMPTY
  return new Intl.NumberFormat(lang, { maximumFractionDigits: digits }).format(value)
}

/** Formats a 0..1 rate as a percentage. */
export function formatPercent(rate: Maybe, lang: Lang): string {
  if (rate === null || rate === undefined) return EMPTY
  return new Intl.NumberFormat(lang, { style: 'percent', minimumFractionDigits: 1, maximumFractionDigits: 1 }).format(rate)
}

/** Axis ticks: as few decimals as the tick needs (5%, 12,5%). */
export function formatPercentTick(rate: number, lang: Lang): string {
  return new Intl.NumberFormat(lang, { style: 'percent', maximumFractionDigits: 1 }).format(rate)
}

export function formatDateTime(iso: string | null | undefined, lang: Lang): string {
  if (!iso) return EMPTY
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return new Intl.DateTimeFormat(lang, {
    month: '2-digit',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    hour12: false,
  }).format(date)
}
