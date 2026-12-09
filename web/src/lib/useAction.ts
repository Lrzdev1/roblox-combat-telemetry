import { useState } from 'react'
import { invalidateData } from '@/lib/usePoll'

/** Runs a mutation, tracks busy/error state and refreshes polled data afterwards. */
export function useAction() {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const run = async <T>(action: () => Promise<T>): Promise<T | undefined> => {
    setBusy(true)
    setError(null)
    try {
      return await action()
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause))
      return undefined
    } finally {
      setBusy(false)
      invalidateData()
    }
  }

  return { busy, error, run }
}
