import { X } from 'lucide-react'
import { useEffect, useState } from 'react'
import { formatMetadata, formatParryOffset, formatReason } from '@/components/DesyncTable'
import { Empty, ErrorState, Loading } from '@/components/Feedback'
import { EventTypeBadge } from '@/components/PageBits'
import { Button } from '@/components/ui/button'
import { api } from '@/lib/api'
import { EMPTY, formatDateTime, formatNumber } from '@/lib/format'
import { useI18n } from '@/lib/i18n'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, type CombatEvent, type EventContext } from '@/lib/types'
import { cn } from '@/lib/utils'

function formatDeltaMs(deltaMs: number): string {
  if (deltaMs === 0) return '0 ms'
  const sign = deltaMs > 0 ? '+' : '−'
  const abs = Math.abs(deltaMs)
  if (abs >= 1000) return `${sign}${(abs / 1000).toFixed(2)} s`
  return `${sign}${abs} ms`
}

export function EventTimeline({
  event,
  maxPingMs = MAX_PING_MS,
  maxDistanceStuds = MAX_DISTANCE_STUDS,
  onClose,
}: {
  event: CombatEvent | null
  maxPingMs?: number
  maxDistanceStuds?: number
  onClose: () => void
}) {
  const { t, lang } = useI18n()
  const [context, setContext] = useState<EventContext | null>(null)
  const [error, setError] = useState<Error | null>(null)
  const [loading, setLoading] = useState(false)

  useEffect(() => {
    if (!event) return
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') onClose()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [event, onClose])

  useEffect(() => {
    if (!event) {
      setContext(null)
      setError(null)
      return
    }
    const controller = new AbortController()
    setLoading(true)
    setError(null)
    api
      .eventContext(event.id, 5000, controller.signal)
      .then((data) => {
        setContext(data)
        setLoading(false)
      })
      .catch((err) => {
        if (controller.signal.aborted) return
        setError(err instanceof Error ? err : new Error(String(err)))
        setLoading(false)
      })
    return () => controller.abort()
  }, [event])

  if (!event) return null

  const focusMs = Date.parse(event.time)
  const subtitle = context
    ? t('timeline.subtitle', {
        match: context.matchId,
        attacker: context.attacker,
        defender: context.defender,
        sec: Math.round(context.windowMs / 1000),
      })
    : `${event.matchId ?? EMPTY} · ${event.attacker ?? EMPTY} ↔ ${event.defender ?? EMPTY}`

  return (
    <div
      className="fixed inset-0 z-40 flex justify-end bg-black/60"
      role="dialog"
      aria-modal="true"
      aria-label={t('timeline.title')}
      onClick={onClose}
    >
      <div
        className="flex h-full w-full max-w-[600px] flex-col border-l border-line bg-surface"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-start justify-between gap-4 border-b border-line px-5 py-4">
          <div className="min-w-0">
            <h2 className="text-[15px] font-semibold text-ink">{t('timeline.title')}</h2>
            <p className="fig mt-0.5 truncate text-xs text-muted">{subtitle}</p>
          </div>
          <Button variant="ghost" size="sm" onClick={onClose} aria-label={t('timeline.close')}>
            <X />
          </Button>
        </div>

        <div className="flex-1 overflow-y-auto px-5 py-4">
          {loading && !context && <Loading rows={6} />}
          {error && !context && <ErrorState error={error} />}
          {context && context.events.length === 0 && <Empty>{t('timeline.empty')}</Empty>}
          {context && context.events.length > 0 && (
            <ol className="flex flex-col">
              {context.events.map((item) => {
                const isFocus = String(item.id) === String(context.focusEventId)
                const deltaMs = Date.parse(item.time) - focusMs
                const worstPing = Math.max(item.attackerPingMs ?? -1, item.defenderPingMs ?? -1)
                const badPing = worstPing > maxPingMs
                const badDist = item.distanceStuds !== null && item.distanceStuds > maxDistanceStuds
                const reasonLabel = formatReason(item.rejectReason, t)
                const offsetLabel = formatParryOffset(item.parryOffsetMs)
                const meta = formatMetadata(item.metadata)

                return (
                  <li
                    key={item.id}
                    className={cn(
                      'flex flex-col gap-1.5 border-t border-rule px-3 py-3 first:border-t-0',
                      isFocus && 'border-l-2 border-l-accent bg-raised',
                    )}
                  >
                    <div className="flex items-center justify-between gap-3">
                      <div className="flex min-w-0 items-center gap-2.5">
                        <span className={cn('fig w-16 shrink-0 text-xs', isFocus ? 'text-ink' : 'text-muted')}>
                          {formatDeltaMs(deltaMs)}
                        </span>
                        <EventTypeBadge type={item.eventType} />
                        <span className="truncate text-[13px] text-ink">{item.weaponName}</span>
                      </div>
                      <span className="fig shrink-0 text-xs text-muted">{formatDateTime(item.time, lang)}</span>
                    </div>

                    <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 pl-[74px] text-xs">
                      <span className="fig text-soft">
                        {item.attacker ?? EMPTY} → {item.defender ?? EMPTY}
                        {item.damage ? ` · ${formatNumber(item.damage, lang, 1)} dmg` : ''}
                      </span>
                      <span className="fig flex items-center gap-3 text-soft">
                        {worstPing >= 0 && (
                          <span className={badPing ? 'text-pill-negative-ink' : undefined}>
                            {formatNumber(worstPing, lang)} <span className="text-muted">ms</span>
                          </span>
                        )}
                        {item.distanceStuds !== null && (
                          <span className={badDist ? 'text-pill-negative-ink' : undefined}>
                            {formatNumber(item.distanceStuds, lang, 1)} <span className="text-muted">st</span>
                          </span>
                        )}
                      </span>
                    </div>

                    {(reasonLabel || offsetLabel || meta) && (
                      <div className="flex flex-wrap items-center gap-x-3 gap-y-0.5 pl-[74px] text-xs">
                        {reasonLabel && <span className="text-pill-negative-ink">{reasonLabel}</span>}
                        {offsetLabel && (
                          <span className={cn('fig', item.eventType === 'PARRY_FAIL' ? 'text-pill-warning-ink' : 'text-positive')}>
                            {offsetLabel}
                          </span>
                        )}
                        {meta && <span className="fig truncate text-muted">{meta}</span>}
                      </div>
                    )}
                  </li>
                )
              })}
            </ol>
          )}
        </div>
      </div>
    </div>
  )
}
