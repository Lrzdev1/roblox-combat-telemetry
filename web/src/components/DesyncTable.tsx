import { EventTypeBadge } from '@/components/PageBits'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { EMPTY, formatDateTime, formatNumber } from '@/lib/format'
import { useI18n, type TFunction, type TranslationKey } from '@/lib/i18n'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, type CombatEvent } from '@/lib/types'
import { cn } from '@/lib/utils'

export function formatMetadata(metadata: CombatEvent['metadata']): string {
  if (!metadata) return ''
  const text = typeof metadata === 'string' ? metadata : JSON.stringify(metadata)
  return text === '{}' ? '' : text
}

const KNOWN_REASONS = new Set(['unspecified', 'out_of_range', 'ping_window', 'los', 'iframes', 'cooldown', 'other'])

export function formatReason(reason: string | null | undefined, t: TFunction): string {
  if (!reason) return ''
  if (KNOWN_REASONS.has(reason)) return t(`reason.${reason}` as TranslationKey)
  return reason.replace(/_/g, ' ')
}

export function formatParryOffset(offsetMs: number | null | undefined): string {
  if (offsetMs === null || offsetMs === undefined) return ''
  const rounded = Math.round(offsetMs)
  return `${rounded > 0 ? '+' : ''}${rounded} ms`
}

const over = (value: number | null, limit: number) => value !== null && value > limit

/** Raw events: only the value that broke a limit is red, the rest stays in the soft grey. */
export function DesyncTable({
  events,
  maxPingMs = MAX_PING_MS,
  maxDistanceStuds = MAX_DISTANCE_STUDS,
  selectedId,
  onSelect,
}: {
  events: CombatEvent[]
  maxPingMs?: number
  maxDistanceStuds?: number
  selectedId?: string | number | null
  onSelect?: (event: CombatEvent) => void
}) {
  const { t, lang } = useI18n()
  const figure = (offending: boolean) => cn('fig text-right', offending ? 'text-pill-negative-ink' : 'text-soft')

  return (
    <Table>
      <TableHeader>
        <tr>
          <TableHead>{t('col.time')}</TableHead>
          <TableHead>{t('col.type')}</TableHead>
          <TableHead>{t('col.weapon')}</TableHead>
          <TableHead>{t('col.attacker')} → {t('col.defender')}</TableHead>
          <TableHead className="text-right">{t('col.damage')}</TableHead>
          <TableHead className="text-right">{t('col.attackerPing')}</TableHead>
          <TableHead className="text-right">{t('col.defenderPing')}</TableHead>
          <TableHead className="text-right">{t('col.distance')}</TableHead>
          <TableHead>{t('col.detail')}</TableHead>
        </tr>
      </TableHeader>
      <TableBody>
        {events.map((event) => {
          const metadata = formatMetadata(event.metadata)
          const reasonLabel = formatReason(event.rejectReason, t)
          const offsetLabel = formatParryOffset(event.parryOffsetMs)
          const active = selectedId !== undefined && selectedId !== null && String(selectedId) === String(event.id)
          return (
            <TableRow
              key={event.id}
              onClick={onSelect ? () => onSelect(event) : undefined}
              className={cn(
                onSelect && 'cursor-pointer transition-colors hover:bg-raised/60',
                active && 'bg-raised',
              )}
            >
              <TableCell className="fig text-soft">{formatDateTime(event.time, lang)}</TableCell>
              <TableCell>
                <EventTypeBadge type={event.eventType} />
              </TableCell>
              <TableCell className="max-w-[220px]">
                <span className="block truncate text-ink">{event.weaponName}</span>
                <span className="block truncate text-xs text-muted">
                  {t(`source.${event.source}`)} · {event.matchId ?? EMPTY}
                </span>
              </TableCell>
              <TableCell className="fig text-soft">
                {event.attacker ?? EMPTY} → {event.defender ?? EMPTY}
              </TableCell>
              <TableCell className="fig text-right text-soft">{event.damage ? formatNumber(event.damage, lang, 1) : EMPTY}</TableCell>
              <TableCell className={figure(over(event.attackerPingMs, maxPingMs))}>
                {formatNumber(event.attackerPingMs, lang)}
                {event.attackerPingMs !== null && <span className="text-muted"> ms</span>}
              </TableCell>
              <TableCell className={figure(over(event.defenderPingMs, maxPingMs))}>
                {formatNumber(event.defenderPingMs, lang)}
                {event.defenderPingMs !== null && <span className="text-muted"> ms</span>}
              </TableCell>
              <TableCell className={figure(over(event.distanceStuds, maxDistanceStuds))}>
                {formatNumber(event.distanceStuds, lang, 1)}
                {event.distanceStuds !== null && <span className="text-muted"> st</span>}
              </TableCell>
              <TableCell className="max-w-[280px] truncate text-xs" title={metadata || undefined}>
                {reasonLabel ? (
                  <span className="text-pill-negative-ink">{reasonLabel}</span>
                ) : offsetLabel ? (
                  <span className={cn('fig', event.eventType === 'PARRY_FAIL' ? 'text-pill-warning-ink' : 'text-soft')}>{offsetLabel}</span>
                ) : (
                  <span className="fig text-muted">{metadata || EMPTY}</span>
                )}
              </TableCell>
            </TableRow>
          )
        })}
      </TableBody>
    </Table>
  )
}
