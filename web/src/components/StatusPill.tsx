import { Loader2, MonitorPlay, Wifi, WifiOff, type LucideIcon } from 'lucide-react'
import { Badge, type BadgeProps } from '@/components/ui/badge'
import { useI18n, type TranslationKey } from '@/lib/i18n'
import type { DrainerState, Status } from '@/lib/types'
import { cn } from '@/lib/utils'

const BRIDGE_LIVE_MS = 30_000

interface PillStyle {
  variant: BadgeProps['variant']
  icon: LucideIcon
  label: TranslationKey
  spin?: boolean
}

const DRAINER_STYLES: Record<DrainerState, PillStyle> = {
  not_configured: { variant: 'neutral', icon: WifiOff, label: 'status.not_configured' },
  idle: { variant: 'success', icon: Wifi, label: 'status.idle' },
  draining: { variant: 'accent', icon: Loader2, label: 'status.draining', spin: true },
  backoff: { variant: 'warning', icon: Wifi, label: 'status.backoff' },
  error: { variant: 'danger', icon: WifiOff, label: 'status.error' },
  lease_held_elsewhere: { variant: 'warning', icon: Wifi, label: 'status.lease_held_elsewhere' },
}

function pillStyle(status: Status | undefined, offline: boolean): PillStyle {
  if (offline) return { variant: 'danger', icon: WifiOff, label: 'status.offline' }
  if (!status) return { variant: 'neutral', icon: Loader2, label: 'status.loading', spin: true }
  const lastBatch = status.bridge.lastBatchUtc ? Date.parse(status.bridge.lastBatchUtc) : Number.NaN
  if (Date.now() - lastBatch < BRIDGE_LIVE_MS) {
    return { variant: 'success', icon: MonitorPlay, label: 'status.bridge' }
  }
  return DRAINER_STYLES[status.drainer.state]
}

export function StatusPill({ status, offline }: { status: Status | undefined; offline: boolean }) {
  const { t } = useI18n()
  const style = pillStyle(status, offline)
  const Icon = style.icon
  return (
    <Badge variant={style.variant} className="py-1" title={status?.drainer.lastError ?? undefined}>
      <Icon className={cn('size-3.5', style.spin && 'animate-spin')} />
      {t(style.label)}
    </Badge>
  )
}
