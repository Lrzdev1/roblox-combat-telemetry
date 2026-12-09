import { useEffect, useRef, useState, useSyncExternalStore } from 'react'

let dataVersion = 0
const versionListeners = new Set<() => void>()

/** Makes every active usePoll refetch now (call after a mutation). */
export function invalidateData(): void {
  dataVersion += 1
  versionListeners.forEach((listener) => listener())
}

function subscribeVersion(listener: () => void): () => void {
  versionListeners.add(listener)
  return () => {
    versionListeners.delete(listener)
  }
}

interface PollState<T> {
  key: string
  data?: T
  error?: Error
}

export interface PollResult<T> {
  data: T | undefined
  error: Error | undefined
}

/**
 * Fetches now and then every `intervalMs`, pausing while the document is hidden.
 * `key` identifies the query: data from a different key is never returned.
 */
export function usePoll<T>(
  fetcher: (signal: AbortSignal) => Promise<T>,
  intervalMs: number,
  key: string,
): PollResult<T> {
  const [state, setState] = useState<PollState<T>>({ key })
  const version = useSyncExternalStore(subscribeVersion, () => dataVersion)
  const fetcherRef = useRef(fetcher)

  useEffect(() => {
    fetcherRef.current = fetcher
  })

  useEffect(() => {
    const controller = new AbortController()
    let timer: number | undefined
    let inFlight = false
    let stopped = false

    const run = async (): Promise<void> => {
      window.clearTimeout(timer)
      if (stopped || inFlight || document.hidden) return
      inFlight = true
      try {
        const data = await fetcherRef.current(controller.signal)
        if (!stopped) setState({ key, data })
      } catch (cause) {
        if (!stopped) {
          const error = cause instanceof Error ? cause : new Error(String(cause))
          setState((previous) => ({ key, data: previous.key === key ? previous.data : undefined, error }))
        }
      } finally {
        inFlight = false
        if (!stopped) timer = window.setTimeout(() => void run(), intervalMs)
      }
    }

    const onVisibilityChange = (): void => {
      if (!document.hidden) void run()
    }

    document.addEventListener('visibilitychange', onVisibilityChange)
    void run()

    return () => {
      stopped = true
      controller.abort()
      window.clearTimeout(timer)
      document.removeEventListener('visibilitychange', onVisibilityChange)
    }
  }, [key, intervalMs, version])

  const current = state.key === key
  return {
    data: current ? state.data : undefined,
    error: current ? state.error : undefined,
  }
}
