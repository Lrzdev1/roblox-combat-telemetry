import { useLocation } from '@/lib/router'
import type { CommonQuery, Source } from '@/lib/types'

export const SOURCES: readonly Source[] = ['all', 'live', 'studio', 'demo']
export const HOUR_OPTIONS: readonly number[] = [1, 6, 24, 72, 168, 336]
const DEFAULT_HOURS = 24

export function useGlobalFilters(): CommonQuery {
  const { params } = useLocation()
  const source = SOURCES.find((option) => option === params.get('source')) ?? 'all'
  const requested = Number(params.get('hours'))
  const hours = HOUR_OPTIONS.includes(requested) ? requested : DEFAULT_HOURS
  return { source, hours }
}

/** Link target that keeps the global filters (and drops page-specific ones). */
export function withGlobalFilters(path: string, params: URLSearchParams): string {
  const kept = new URLSearchParams()
  for (const key of ['source', 'hours']) {
    const value = params.get(key)
    if (value) kept.set(key, value)
  }
  const search = kept.toString()
  return search ? `${path}?${search}` : path
}
