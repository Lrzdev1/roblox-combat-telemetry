import { createContext } from 'react'
import type { Status } from '@/lib/types'

/** Latest GET /api/status, polled once by the layout. */
export const StatusContext = createContext<Status | undefined>(undefined)

/** True when the latest /api/status poll failed (app unreachable). */
export const OfflineContext = createContext<boolean>(false)
