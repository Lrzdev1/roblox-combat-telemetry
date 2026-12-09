import { ArrowRight } from 'lucide-react'
import { useContext, useState, type ReactNode } from 'react'
import { LegendItem } from '@/components/charts'
import { EventTimeline } from '@/components/EventTimeline'
import { HeatStrip, HourlyPanels, RateScale, RejectionCurve } from '@/components/rateCharts'
import { DemoNotice, EmptyStart, EventTypeBadge } from '@/components/PageBits'
import { Empty, ErrorState, Loading, PageHeader } from '@/components/Feedback'
import { ScopeBar } from '@/components/Layout'
import { Link } from '@/components/Link'
import { StatusPill } from '@/components/StatusPill'
import { Badge } from '@/components/ui/badge'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { api } from '@/lib/api'
import { useGlobalFilters, withGlobalFilters } from '@/lib/filters'
import { EMPTY, formatDateTime, formatNumber, formatPercent } from '@/lib/format'
import { useI18n, type TFunction } from '@/lib/i18n'
import { useLocation } from '@/lib/router'
import { OfflineContext, StatusContext } from '@/lib/status'
import { MAX_DISTANCE_STUDS, MAX_PING_MS, type CombatEvent, type Overview as OverviewData, type Slice } from '@/lib/types'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

const WATCH_RATE = 0.05
const DEGRADED_RATE = 0.1

function windowLabel(hours: number): string {
  return hours % 24 === 0 && hours >= 48 ? `${hours / 24} d` : `${hours} h`
}

function HealthPill({ rate, hits }: { rate: number | null; hits: number }) {
  const { t } = useI18n()
  if (hits === 0 || rate === null) return <Badge>{t('health.noData')}</Badge>
  if (rate >= DEGRADED_RATE) return <Badge variant="danger">{t('health.degraded')}</Badge>
  if (rate >= WATCH_RATE) return <Badge variant="warning">{t('health.watch')}</Badge>
  return <Badge variant="success">{t('health.healthy')}</Badge>
}

function rateOf(bands: Slice[]): number | null {
  const hits = bands.reduce((sum, band) => sum + band.hits, 0)
  const rejected = bands.reduce((sum, band) => sum + band.rejected, 0)
  return hits > 0 ? rejected / hits : null
}

/** The screen's finding: how much worse validation gets above the ping limit. */
function finding(t: TFunction, lang: Parameters<typeof formatPercent>[1], overview: OverviewData | undefined, bands: Slice[] | undefined, maxPing: number): string | undefined {
  if (!overview) return undefined
  if (overview.totalHits === 0) return t('overview.findingEmpty')
  if (bands) {
    const below = rateOf(bands.filter((band) => (band.maxMs ?? Infinity) <= maxPing))
    const above = rateOf(bands.filter((band) => (band.minMs ?? 0) >= maxPing))
    if (below !== null && above !== null && above > below * 1.5 && above - below > 0.02) {
      return t('overview.finding', { ping: maxPing, above: formatPercent(above, lang), below: formatPercent(below, lang) })
    }
  }
  return t('overview.findingFlat', { rate: formatPercent(overview.rejectionRate, lang) })
}

interface Delta {
  text: string
  tone: 'good' | 'bad' | 'flat'
}

/** Change in words, coloured by good or bad (never by up or down). */
function delta(current: number | null, previous: number | null | undefined, kind: 'count' | 'rate' | 'ms', betterWhen: 'up' | 'down', lang: Parameters<typeof formatNumber>[1]): Delta | null {
  if (current === null || previous === null || previous === undefined) return null
  const diff = current - previous
  const sign = diff > 0 ? '+' : diff < 0 ? '−' : '±'
  const magnitude = Math.abs(diff)
  const text =
    kind === 'rate'
      ? `${sign}${formatNumber(magnitude * 100, lang, 1)} pp`
      : kind === 'ms'
        ? `${sign}${formatNumber(magnitude, lang, 1)} ms`
        : `${sign}${formatNumber(magnitude, lang)}`
  const small = kind === 'rate' ? magnitude < 0.002 : kind === 'ms' ? magnitude < 1 : magnitude === 0
  if (small) return { text, tone: 'flat' }
  const improved = betterWhen === 'up' ? diff > 0 : diff < 0
  return { text, tone: improved ? 'good' : 'bad' }
}

function Metric({ label, value, unit, change, caption, lead }: { label: string; value: string; unit?: string; change: Delta | null; caption: string; lead?: boolean }) {
  return (
    <div className="flex min-w-0 flex-col gap-1 px-5 py-4">
      <span className="text-[13px] text-muted">{label}</span>
      <span className={cn('fig leading-tight text-ink', lead ? 'text-[30px]' : 'text-[22px]')}>
        {value}
        {unit && value !== EMPTY && <span className="ml-1 text-sm text-muted">{unit}</span>}
      </span>
      <span className="text-xs text-muted">
        {change ? (
          <>
            <span className={cn('fig', change.tone === 'bad' ? 'text-negative' : change.tone === 'good' ? 'text-positive' : 'text-muted')}>{change.text}</span>{' '}
            {caption}
          </>
        ) : (
          caption
        )}
      </span>
    </div>
  )
}

function Panel({ title, aside, children, className }: { title: string; aside?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <Card className={className}>
      <CardHeader>
        <CardTitle>{title}</CardTitle>
        {aside && <div className="flex flex-wrap items-center gap-3">{aside}</div>}
      </CardHeader>
      <CardContent>{children}</CardContent>
    </Card>
  )
}

export function Overview() {
  const { t, lang } = useI18n()
  const filters = useGlobalFilters()
  const { params } = useLocation()
  const status = useContext(StatusContext)
  const offline = useContext(OfflineContext)
  const key = `${filters.source}:${filters.hours}`
  const overview = usePoll((signal) => api.overview(filters, signal), 10_000, `overview:${key}`)
  const profile = usePoll((signal) => api.desyncProfile(filters, signal), 15_000, `profile:${key}`)
  const servers = usePoll((signal) => api.servers({ ...filters, limit: 6 }, signal), 15_000, `servers:${key}`)
  const recent = usePoll((signal) => api.events({ ...filters, anomaliesOnly: true, limit: 6 }, signal), 10_000, `recent:${key}`)

  const [selectedEvent, setSelectedEvent] = useState<CombatEvent | null>(null)
  const data = overview.data
  const previous = data?.previous
  const window = windowLabel(filters.hours)
  const compare = previous ? t('overview.vsPrevious', { window }) : t('overview.noPrevious')
  const bands = profile.data?.pingBands
  const maxPing = profile.data?.maxPingMs ?? status?.thresholds?.maxPingMs ?? MAX_PING_MS
  const maxDist = profile.data?.maxDistanceStuds ?? status?.thresholds?.maxDistanceStuds ?? MAX_DISTANCE_STUDS
  // Servers has a RateScale legend underneath its rows (~1 row tall), so recent anomalies shows one extra row to end level.
  const rowCap = servers.data ? Math.min(6, Math.max(4, servers.data.items.length + 1)) : 5
  const auditBase = withGlobalFilters('/desync', params)
  const auditHref = `${auditBase}${auditBase.includes('?') ? '&' : '?'}anomalies=1`
  const isEmpty = status !== undefined && status.totals.events === 0 && data?.totalHits === 0

  return (
    <>
      <PageHeader
        title={t('overview.title')}
        pill={data && <HealthPill rate={data.rejectionRate} hits={data.totalHits} />}
        subtitle={finding(t, lang, data, bands, maxPing)}
        meta={status?.hasDemoData ? <DemoNotice /> : undefined}
        actions={<StatusPill status={status} offline={offline} />}
        controls={<ScopeBar />}
      />

      {overview.error && !data && <ErrorState error={overview.error} />}
      {isEmpty && <EmptyStart />}

      <Card aria-label={t('overview.title')} className="grid grid-cols-2 divide-rule lg:grid-cols-4 lg:divide-x [&>*]:border-rule max-lg:[&>*:nth-child(-n+2)]:border-b max-lg:[&>*:nth-child(odd)]:border-r">
        <Metric
          label={t('overview.rejection')}
          lead
          value={formatPercent(data?.rejectionRate, lang)}
          change={delta(data?.rejectionRate ?? null, previous?.rejectionRate, 'rate', 'down', lang)}
          caption={compare}
        />
        <Metric
          label={t('overview.hits')}
          value={formatNumber(data?.totalHits, lang)}
          change={delta(data?.totalHits ?? null, previous?.totalHits, 'count', 'up', lang)}
          caption={compare}
        />
        <Metric
          label={t('overview.ping')}
          value={formatNumber(data?.avgPingMs, lang, 1)}
          unit="ms"
          change={delta(data?.avgPingMs ?? null, previous?.avgPingMs, 'ms', 'down', lang)}
          caption={compare}
        />
        <Metric
          label={t('overview.parry')}
          value={formatPercent(data?.parryRate, lang)}
          change={delta(data?.parryRate ?? null, previous?.parryRate, 'rate', 'up', lang)}
          caption={compare}
        />
      </Card>

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-3">
        <Panel
          className="xl:col-span-2"
          title={t('overview.byHour')}
          aside={
            <>
              <LegendItem swatch="bar" label={t('legend.confirmed')} />
              <LegendItem swatch="negative" label={t('legend.rejected')} />
            </>
          }
        >
          {data ? (
            <HourlyPanels
              series={data.series}
              hours={filters.hours}
              lang={lang}
              maxPingMs={maxPing}
              labels={{
                hits: t('legend.hits'),
                rejected: t('legend.rejected'),
                rate: t('chart.rate'),
                ping: t('chart.ping'),
                watch: t('chart.watch'),
                degraded: t('chart.degraded'),
                limit: t('chart.limit'),
              }}
            />
          ) : (
            <Loading rows={8} className="h-[406px]" />
          )}
        </Panel>
        <Panel title={t('overview.curve')}>
          {profile.error && !profile.data && <ErrorState error={profile.error} />}
          {!profile.data && !profile.error && <Loading rows={6} />}
          {profile.data && bands && (
            <div className="flex flex-col gap-4">
              <RejectionCurve
                bins={profile.data.curve}
                step={profile.data.pingStepMs}
                lang={lang}
                maxPingMs={maxPing}
                labels={{
                  x: t('desync.axisPing'),
                  y: t('chart.rate'),
                  interval: t('chart.interval'),
                  few: t('chart.few'),
                  caption: (hits, rejected) => t('overview.bandCaption', { hits, rejected }),
                }}
              />
              <dl className="grid grid-cols-2 gap-4 border-t border-rule pt-3">
                {[
                  { key: 'below', label: t('overview.upTo', { ping: maxPing }), rate: rateOf(bands.filter((band) => (band.maxMs ?? Infinity) <= maxPing)), bad: false },
                  { key: 'above', label: t('overview.over', { ping: maxPing }), rate: rateOf(bands.filter((band) => (band.minMs ?? 0) >= maxPing)), bad: true },
                ].map((item) => (
                  <div key={item.key} className="flex flex-col gap-0.5">
                    <dt className="text-xs text-muted">{item.label}</dt>
                    <dd className={cn('fig text-[20px] leading-7', item.bad && (item.rate ?? 0) >= DEGRADED_RATE ? 'text-pill-negative-ink' : 'text-ink')}>
                      {formatPercent(item.rate, lang)}
                    </dd>
                  </div>
                ))}
              </dl>
              <p className="text-xs text-muted">{t('overview.curveNote')}</p>
            </div>
          )}
        </Panel>
      </div>

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-[minmax(0,4fr)_minmax(0,3fr)]">
        <Card className="flex flex-col">
          <CardHeader>
            <CardTitle>{t('overview.servers')}</CardTitle>
            {servers.data && servers.data.total > 0 && (
              <span className="fig text-xs text-muted">
                {t('overview.serversCount', { shown: servers.data.items.length, total: servers.data.total })}
              </span>
            )}
          </CardHeader>
          <div className="pt-2 pb-2">
            {servers.error && !servers.data && <div className="px-5"><ErrorState error={servers.error} /></div>}
            {!servers.data && !servers.error && <div className="px-5"><Loading rows={4} /></div>}
            {servers.data && servers.data.items.length === 0 && <div className="px-5 pb-3"><Empty>{t('overview.noServers')}</Empty></div>}
            {servers.data && servers.data.items.length > 0 && (
              <Table>
                <TableHeader>
                  <tr>
                    <TableHead>{t('col.server')}</TableHead>
                    <TableHead className="text-right">{t('col.hits')}</TableHead>
                    <TableHead className="text-right">{t('col.rejection')}</TableHead>
                    <TableHead className="text-right">{t('col.ping')}</TableHead>
                    <TableHead className="hidden pl-6 sm:table-cell">{t('col.byHour')}</TableHead>
                  </tr>
                </TableHeader>
                <TableBody>
                  {servers.data.items.map((server) => {
                    const bad = (server.rejectionRate ?? 0) >= DEGRADED_RATE
                    return (
                      <TableRow key={server.sid}>
                        <TableCell className="max-w-[260px]">
                          <span className="block truncate text-ink">{server.lastMatchId ?? server.sid}</span>
                          <span className="fig block truncate text-xs text-muted">
                            {server.sid}
                            {server.jobId ? ` · ${server.jobId.slice(0, 8)}` : ''}
                          </span>
                        </TableCell>
                        <TableCell className="fig text-right">{formatNumber(server.hits, lang)}</TableCell>
                        <TableCell className={cn('fig text-right', bad ? 'text-pill-negative-ink' : 'text-soft')}>
                          {formatPercent(server.rejectionRate, lang)}
                          <span className="block text-xs text-muted">{formatNumber(server.rejected, lang)}</span>
                        </TableCell>
                        <TableCell className={cn('fig text-right', (server.avgPingMs ?? 0) > maxPing ? 'text-pill-negative-ink' : 'text-soft')}>
                          {formatNumber(server.avgPingMs, lang, 0)} <span className="text-muted">ms</span>
                        </TableCell>
                        <TableCell className="hidden pl-6 sm:table-cell">
                          <HeatStrip cells={server.hourly} sinceUtc={servers.data!.sinceUtc} lang={lang} labels={{ few: t('chart.few'), none: t('chart.none') }} />
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            )}
            {servers.data && servers.data.items.length > 0 && (
              <div className="hidden px-5 pt-4 pb-2 sm:block">
                <RateScale lang={lang} labels={{ rate: t('col.byHour'), few: t('chart.few') }} />
              </div>
            )}
          </div>
        </Card>

        <Card>
          <CardHeader>
            <CardTitle>{t('overview.recent')}</CardTitle>
            <Link to={auditHref} className="inline-flex items-center gap-1 text-xs text-soft hover:text-ink">
              {t('overview.openAudit')}
              <ArrowRight className="size-3.5" />
            </Link>
          </CardHeader>
          <div className="px-5 pt-2 pb-4">
            {recent.error && !recent.data && <ErrorState error={recent.error} />}
            {!recent.data && !recent.error && <Loading rows={4} />}
            {recent.data && recent.data.items.length === 0 && <Empty>{t('overview.noAnomalies')}</Empty>}
            {recent.data && recent.data.items.length > 0 && (
              <ul className="flex flex-col">
                {recent.data.items.slice(0, rowCap).map((event) => (
                  <li
                    key={event.id}
                    onClick={() => setSelectedEvent(event)}
                    className="-mx-2 flex cursor-pointer items-center justify-between gap-4 rounded-md border-t border-rule px-2 py-2.5 transition-colors first:border-t-0 hover:bg-raised/60"
                  >
                    <div className="min-w-0">
                      <span className="block truncate text-ink">
                        {event.weaponName}
                        <span className="text-muted"> · {event.attacker ?? '—'} → {event.defender ?? '—'}</span>
                      </span>
                      <span className="fig block truncate text-xs text-muted">{formatDateTime(event.time, lang)}</span>
                    </div>
                    <div className="fig flex shrink-0 items-baseline gap-4 text-right">
                      <span className={cn((event.attackerPingMs ?? 0) > maxPing || (event.defenderPingMs ?? 0) > maxPing ? 'text-pill-negative-ink' : 'text-soft')}>
                        {formatNumber(Math.max(event.attackerPingMs ?? -1, event.defenderPingMs ?? -1) < 0 ? null : Math.max(event.attackerPingMs ?? 0, event.defenderPingMs ?? 0), lang)}
                        <span className="text-muted"> ms</span>
                      </span>
                      <span className={cn((event.distanceStuds ?? 0) > maxDist ? 'text-pill-negative-ink' : 'text-soft')}>
                        {formatNumber(event.distanceStuds, lang, 1)}
                        <span className="text-muted"> st</span>
                      </span>
                      <span className="flex w-[92px] justify-end">
                        <EventTypeBadge type={event.eventType} />
                      </span>
                    </div>
                  </li>
                ))}
              </ul>
            )}
          </div>
        </Card>
      </div>
      <EventTimeline event={selectedEvent} maxPingMs={maxPing} maxDistanceStuds={maxDist} onClose={() => setSelectedEvent(null)} />
    </>
  )
}
