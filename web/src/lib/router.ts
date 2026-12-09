import { useMemo, useSyncExternalStore } from 'react'

const listeners = new Set<() => void>()

function subscribe(listener: () => void): () => void {
  listeners.add(listener)
  window.addEventListener('popstate', listener)
  return () => {
    listeners.delete(listener)
    window.removeEventListener('popstate', listener)
  }
}

function snapshot(): string {
  return window.location.pathname + window.location.search
}

export function useLocation(): { pathname: string; params: URLSearchParams } {
  const href = useSyncExternalStore(subscribe, snapshot)
  return useMemo(() => {
    const url = new URL(window.location.origin + href)
    return { pathname: url.pathname, params: url.searchParams }
  }, [href])
}

export function navigate(to: string, replace = false): void {
  if (replace) window.history.replaceState(null, '', to)
  else window.history.pushState(null, '', to)
  listeners.forEach((listener) => listener())
}

/** Updates query parameters in place; empty or undefined values are removed. */
export function setQuery(updates: Record<string, string | undefined>): void {
  const url = new URL(window.location.href)
  for (const [key, value] of Object.entries(updates)) {
    if (value) url.searchParams.set(key, value)
    else url.searchParams.delete(key)
  }
  navigate(url.pathname + url.search, true)
}
