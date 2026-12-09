import { Sparkles } from 'lucide-react'
import { CopyButton } from '@/components/CopyButton'
import { formatMetadata, formatParryOffset, formatReason } from '@/components/DesyncTable'
import { EMPTY, formatPercent } from '@/lib/format'
import { useI18n, type Lang, type TFunction, type TranslationKey } from '@/lib/i18n'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, type CombatEvent, type DesyncProfile, type EventsQuery } from '@/lib/types'

const MAX_EVENTS = 30
const MAX_METADATA_LENGTH = 120

const COLUMNS: ReadonlyArray<{ name: string; legend: TranslationKey; value: (event: CombatEvent) => unknown }> = [
  { name: 'time', legend: 'ai.legendTime', value: (e) => e.time },
  { name: 'source', legend: 'ai.legendSource', value: (e) => e.source },
  { name: 'match', legend: 'ai.legendMatch', value: (e) => e.matchId },
  { name: 'type', legend: 'ai.legendType', value: (e) => e.eventType },
  { name: 'weapon', legend: 'ai.legendWeapon', value: (e) => e.weaponName },
  { name: 'damage', legend: 'ai.legendDamage', value: (e) => e.damage },
  { name: 'attacker_ping_ms', legend: 'ai.legendAttackerPing', value: (e) => e.attackerPingMs },
  { name: 'defender_ping_ms', legend: 'ai.legendDefenderPing', value: (e) => e.defenderPingMs },
  { name: 'distance_studs', legend: 'ai.legendDistance', value: (e) => e.distanceStuds },
  { name: 'attacker', legend: 'ai.legendPlayers', value: (e) => e.attacker },
  { name: 'defender', legend: 'ai.legendPlayers', value: (e) => e.defender },
  { name: 'reason', legend: 'ai.legendReason', value: (e) => e.rejectReason },
  { name: 'parry_offset_ms', legend: 'ai.legendParryOffset', value: (e) => e.parryOffsetMs },
  {
    name: 'metadata',
    legend: 'ai.legendMetadata',
    value: (e) => {
      const text = formatMetadata(e.metadata)
      return text.length > MAX_METADATA_LENGTH ? `${text.slice(0, MAX_METADATA_LENGTH)}…` : text
    },
  },
]

function cell(value: unknown): string {
  if (value === null || value === undefined || value === '') return EMPTY
  return String(value).replace(/\|/g, '\\|').replace(/[\r\n]+/g, ' ')
}

function buildMarkdown(
  events: CombatEvent[],
  total: number,
  query: EventsQuery,
  profile: DesyncProfile | undefined,
  maxPingMs: number,
  maxDistanceStuds: number,
  lang: Lang,
  t: TFunction,
): string {
  const shown = events.slice(0, MAX_EVENTS)
  const hoursKey = `hours.${query.hours}` as TranslationKey
  const summaryLines: string[] = []
  if (profile && (profile.rejectReasons.length > 0 || profile.parryTiming.total > 0)) {
    summaryLines.push('', `## ${t('ai.summary')}`)
    if (profile.rejectReasons.length > 0) {
      const reasons = profile.rejectReasons
        .map((r) => `${formatReason(r.reason, t)}: ${r.count} (${formatPercent(r.share, lang)})`)
        .join(', ')
      summaryLines.push(`- ${t('ai.summaryReasons')}: ${reasons}`)
    }
    if (profile.parryTiming.total > 0) {
      summaryLines.push(
        `- ${t('ai.summaryParry', {
          total: profile.parryTiming.total,
          early: profile.parryTiming.earlyFail,
          late: profile.parryTiming.lateFail,
          median: profile.parryTiming.medianFailOffsetMs !== null ? formatParryOffset(profile.parryTiming.medianFailOffsetMs) : EMPTY,
        })}`,
      )
    }
  }

  return [
    `# ${t('ai.title')}`,
    '',
    t('ai.intro'),
    '',
    `## ${t('ai.filters')}`,
    `- ${t('filter.source')}: ${t(`source.${query.source}`)}`,
    `- ${t('filter.hours')}: ${t(hoursKey)}`,
    `- ${t('desync.type')}: ${query.type ?? t('common.all')}`,
    `- ${t('desync.weapon')}: ${query.weapon ? cell(query.weapon) : t('common.all')}`,
    `- ${t('desync.reason')}: ${query.reason ? cell(query.reason) : t('common.all')}`,
    `- ${t('desync.minPing')}: ${query.minPing ?? EMPTY}`,
    `- ${t('desync.minDistance')}: ${query.minDistance ?? EMPTY}`,
    `- ${t('desync.anomaliesOnly')}: ${query.anomaliesOnly ? t('common.yes') : t('common.no')}`,
    `- ${t('ai.included', { shown: shown.length, total })}`,
    ...summaryLines,
    '',
    `## ${t('ai.thresholds')}`,
    `- ${t('ai.thresholdDistance', { distance: maxDistanceStuds })}`,
    `- ${t('ai.thresholdPing', { ping: maxPingMs })}`,
    `- ${t('ai.thresholdAnomaly')}`,
    '',
    `## ${t('ai.legend')}`,
    ...COLUMNS.map((column) => `- \`${column.name}\`: ${t(column.legend)}`),
    '',
    `## ${t('ai.events')}`,
    '',
    `| ${COLUMNS.map((column) => column.name).join(' | ')} |`,
    `| ${COLUMNS.map(() => '---').join(' | ')} |`,
    ...shown.map((event) => `| ${COLUMNS.map((column) => cell(column.value(event))).join(' | ')} |`),
    '',
    `## ${t('ai.questions')}`,
    `1. ${t('ai.question1')}`,
    `2. ${t('ai.question2')}`,
    `3. ${t('ai.question3')}`,
    '',
  ].join('\n')
}

interface CopyForAiButtonProps {
  events: CombatEvent[]
  total: number
  query: EventsQuery
  profile?: DesyncProfile
  maxPingMs?: number
  maxDistanceStuds?: number
}

export function CopyForAiButton({
  events,
  total,
  query,
  profile,
  maxPingMs = MAX_PING_MS,
  maxDistanceStuds = MAX_DISTANCE_STUDS,
}: CopyForAiButtonProps) {
  const { t, lang } = useI18n()
  return (
    <CopyButton
      variant="primary"
      icon={<Sparkles />}
      label={t('ai.button')}
      disabled={events.length === 0}
      getText={() => buildMarkdown(events, total, query, profile, maxPingMs, maxDistanceStuds, lang, t)}
    />
  )
}
