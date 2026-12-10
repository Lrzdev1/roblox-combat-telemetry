import { Download, X } from 'lucide-react'
import { useContext, useState, type ReactNode } from 'react'
import { Bullet, Envelope, LegendItem } from '@/components/charts'
import { ParryTimingChart, RateGrid, RateScale } from '@/components/rateCharts'
import { CopyForAiButton } from '@/components/CopyForAiButton'
import { DesyncTable, formatParryOffset, formatReason } from '@/components/DesyncTable'
import { EventTimeline } from '@/components/EventTimeline'
import { Empty, ErrorState, Loading, PageHeader } from '@/components/Feedback'
import { ScopeBar } from '@/components/Layout'
import { DemoNotice } from '@/components/PageBits'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Select } from '@/components/ui/select'
import { Switch } from '@/components/ui/switch'
import { api, downloadText } from '@/lib/api'
import { useGlobalFilters } from '@/lib/filters'
import { EMPTY, formatNumber, formatPercent } from '@/lib/format'
import { useI18n, type TranslationKey } from '@/lib/i18n'
import { setQuery, useLocation } from '@/lib/router'
import { StatusContext } from '@/lib/status'
import { useAction } from '@/lib/useAction'
import {
  EVENT_TYPES,
  MAX_DISTANCE_STUDS,
  MAX_PING_MS,
  MIN_SLICE_HITS,
  type CombatEvent,
  type DesyncProfile,
  type EventsQuery,
} from '@/lib/types'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

const LIMIT = 200

function parseMinimum(value: string): number | undefined {
  if (value.trim() === '') return undefined
  const number = Number(value)
  return Number.isFinite(number) && number >= 0 ? number : undefined
}

function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-1.5 text-xs text-muted">
      <span>{label}</span>
      {children}
    </div>
  )
}

/** Share of all rejections that happened with ping over the limit. */
function desyncFinding(profile: DesyncProfile | undefined): number | null {
  if (!profile) return null
  const total = profile.quadrants.reduce((sum, q) => sum + q.rejected, 0)
  if (total === 0) return null
  const overPing = profile.quadrants.filter((q) => q.key === 'ping' || q.key === 'both').reduce((sum, q) => sum + q.rejected, 0)
  return overPing / total
}

export function Desync() {
  const { t, lang } = useI18n()
  const filters = useGlobalFilters()
  const { params } = useLocation()
  const status = useContext(StatusContext)
  const [selectedEvent, setSelectedEvent] = useState<CombatEvent | null>(null)
  const exportAction = useAction()

  const typeParam = params.get('type')
  const weapon = params.get('weapon') ?? ''
  const reason = params.get('reason') ?? ''
  const minPing = params.get('minPing') ?? ''
  const minDistance = params.get('minDistance') ?? ''
  const anomaliesOnly = params.get('anomalies') === '1'
  const view = params.get('view') === 'sample' ? 'sample' : 'rate'

  const query: EventsQuery = {
    ...filters,
    type: EVENT_TYPES.find((option) => option === typeParam),
    weapon: weapon || undefined,
    reason: reason || undefined,
    minPing: parseMinimum(minPing),
    minDistance: parseMinimum(minDistance),
    anomaliesOnly: anomaliesOnly || undefined,
    limit: LIMIT,
  }

  const key = `${filters.source}:${filters.hours}`
  const { data, error } = usePoll((signal) => api.events(query, signal), 5000, `events:${JSON.stringify(query)}`)
  const profile = usePoll(
    (signal) => api.desyncProfile({ ...filters, weapon: weapon || undefined }, signal),
    15_000,
    `profile:${key}:${weapon}`,
  )
  const { data: names } = usePoll((signal) => api.weaponNames(filters, signal), 30_000, `weapon-names:${key}`)

  const maxPing = profile.data?.maxPingMs ?? status?.thresholds?.maxPingMs ?? MAX_PING_MS
  const maxDist = profile.data?.maxDistanceStuds ?? status?.thresholds?.maxDistanceStuds ?? MAX_DISTANCE_STUDS
  const limitsOrigin = profile.data?.limitsOrigin ?? status?.thresholds?.origin ?? 'default'

  const weaponOptions = names?.items ?? []
  const options = weapon && !weaponOptions.includes(weapon) ? [weapon, ...weaponOptions] : weaponOptions
  const reasonOptions = profile.data?.rejectReasons.filter((r) => !r.isOther).map((r) => r.reason) ?? []
  const allReasonOptions = reason && !reasonOptions.includes(reason) ? [reason, ...reasonOptions] : reasonOptions
  const hasPageFilters = Boolean(typeParam || weapon || reason || minPing || minDistance || anomaliesOnly)
  const share = desyncFinding(profile.data)
  const quadrantLabel = (key: string) =>
    t(`quadrant.${key}` as TranslationKey, { ping: maxPing, distance: maxDist })

  const toggleReason = (next: string) => {
    setQuery({ reason: reason === next ? undefined : next })
  }

  const exportEvents = (format: 'csv' | 'json') => {
    void exportAction.run(async () => {
      const content = await api.exportEvents(query, format)
      const mime = format === 'csv' ? 'text/csv; charset=utf-8' : 'application/json; charset=utf-8'
      downloadText(content, `combat-events-${filters.source}-${filters.hours}h.${format}`, mime)
    })
  }

  return (
    <>
      <PageHeader
        title={t('desync.title')}
        subtitle={
          profile.data
            ? share === null
              ? t('desync.findingEmpty')
              : t('desync.finding', { share: formatPercent(share, lang), ping: maxPing })
            : undefined
        }
        meta={
          <span className="inline-flex flex-wrap items-center gap-4">
            {status?.hasDemoData && <DemoNotice />}
            {profile.data && (
              <span className="fig text-muted">
                {t('desync.limitsMeta', {
                  ping: maxPing,
                  distance: formatNumber(maxDist, lang, maxDist % 1 === 0 ? 0 : 1),
                  origin: t(`limits.origin.${limitsOrigin}` as TranslationKey),
                })}
              </span>
            )}
            {weapon && (
              <span className="inline-flex items-center gap-1.5 text-soft">
                <span className="size-1.5 rounded-full bg-accent" aria-hidden />
                <span>{t('desync.weaponScoped', { weapon })}</span>
                <button
                  type="button"
                  onClick={() => setQuery({ weapon: undefined })}
                  className="text-muted underline-offset-4 hover:text-ink hover:underline"
                >
                  {t('desync.clear')}
                </button>
              </span>
            )}
          </span>
        }
        actions={
          <CopyForAiButton
            events={data?.items ?? []}
            total={data?.total ?? 0}
            query={query}
            profile={profile.data}
            maxPingMs={maxPing}
            maxDistanceStuds={maxDist}
          />
        }
        controls={<ScopeBar />}
      />

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-3">
        <Card className="flex flex-col xl:col-span-2">
          <CardHeader>
            <CardTitle>{view === 'rate' ? t('desync.rateMap') : t('desync.envelope')}</CardTitle>
            <div className="flex flex-wrap items-center gap-4">
              {view === 'sample' && (
                <>
                  <LegendItem swatch="dot-muted" label={t('legend.confirmed')} />
                  <LegendItem swatch="dot-negative" label={t('legend.rejected')} />
                </>
              )}
              <LegendItem swatch="dash" label={t('legend.limit')} />
              <div role="group" aria-label={t('desync.envelope')} className="inline-flex rounded-full border border-control p-0.5">
                {(['rate', 'sample'] as const).map((option) => (
                  <button
                    key={option}
                    type="button"
                    aria-pressed={view === option}
                    onClick={() => setQuery({ view: option === 'rate' ? undefined : option })}
                    className={cn('h-6 rounded-full px-3 text-xs transition-colors', view === option ? 'bg-ink text-surface' : 'text-muted hover:text-ink')}
                  >
                    {option === 'rate' ? t('desync.viewRate') : t('desync.viewSample')}
                  </button>
                ))}
              </div>
            </div>
          </CardHeader>
          <CardContent>
            {profile.error && !profile.data && <ErrorState error={profile.error} />}
            {!profile.data && !profile.error && <Loading rows={6} className="h-[300px]" />}
            {profile.data && view === 'rate' && (
              <>
                <RateGrid
                  height={300}
                  cells={profile.data.grid}
                  pingStep={profile.data.pingStepMs}
                  distanceStep={profile.data.distanceStepStuds}
                  maxPingMs={maxPing}
                  maxDistanceStuds={maxDist}
                  lang={lang}
                  labels={{
                    x: t('desync.axisPing'),
                    y: t('desync.axisDistance'),
                    rate: t('chart.rate'),
                    few: t('chart.few'),
                    caption: (hits, rejected) => t('overview.bandCaption', { hits, rejected }),
                  }}
                />
                <div className="mt-2 flex flex-wrap items-start justify-between gap-x-6 gap-y-2">
                  <RateScale lang={lang} labels={{ rate: t('chart.rate'), few: t('chart.few') }} />
                  <p className="max-w-[360px] text-xs text-muted">
                    {t('desync.gridNote', { ping: profile.data.pingStepMs, distance: formatNumber(profile.data.distanceStepStuds, lang, 1) })}
                  </p>
                </div>
              </>
            )}
            {profile.data && view === 'sample' && (
              <>
                <Envelope
                  height={300}
                  points={profile.data.points}
                  maxPingMs={maxPing}
                  maxDistanceStuds={maxDist}
                  lang={lang}
                  labels={{ x: t('desync.axisPing'), y: t('desync.axisDistance') }}
                />
                <p className="mt-2 text-xs text-muted">
                  {t('desync.sample', { shown: formatNumber(profile.data.points.length, lang), total: formatNumber(profile.data.pointsTotal, lang) })}
                </p>
              </>
            )}
          </CardContent>
        </Card>

        <Card className="flex flex-col">
          <CardHeader>
            <CardTitle>{t('desync.quadrants')}</CardTitle>
          </CardHeader>
          <CardContent className="flex flex-1 flex-col">
            {!profile.data && !profile.error && <Loading rows={4} />}
            {profile.data && (
              <ul className="flex flex-col">
                {profile.data.quadrants.map((quadrant) => {
                  const bad = quadrant.key !== 'within' && quadrant.hits >= MIN_SLICE_HITS && (quadrant.rejectionRate ?? 0) > 0.1
                  return (
                    <li key={quadrant.key} className="flex items-center justify-between gap-4 border-t border-rule py-3 first:border-t-0 first:pt-1">
                      <div className="min-w-0">
                        <span className="block text-ink">{quadrantLabel(quadrant.key)}</span>
                        <span className="fig block text-xs text-muted">
                          {t('overview.bandCaption', { hits: formatNumber(quadrant.hits, lang), rejected: formatNumber(quadrant.rejected, lang) })}
                        </span>
                      </div>
                      <span className={cn('fig text-[17px]', bad ? 'text-pill-negative-ink' : 'text-ink')}>
                        {formatPercent(quadrant.hits >= MIN_SLICE_HITS ? quadrant.rejectionRate : null, lang)}
                      </span>
                    </li>
                  )
                })}
              </ul>
            )}
            {profile.data && (() => {
              const hits = profile.data.quadrants.reduce((sum, q) => sum + q.hits, 0)
              const rejected = profile.data.quadrants.reduce((sum, q) => sum + q.rejected, 0)
              return (
                <div className="flex items-center justify-between gap-4 border-t border-line pt-3 pb-1">
                  <div className="min-w-0">
                    <span className="block text-soft">{t('desync.allWithDistance')}</span>
                    <span className="fig block text-xs text-muted">
                      {t('overview.bandCaption', { hits: formatNumber(hits, lang), rejected: formatNumber(rejected, lang) })}
                    </span>
                  </div>
                  <span className="fig text-[17px] text-soft">{formatPercent(hits >= MIN_SLICE_HITS ? rejected / hits : null, lang)}</span>
                </div>
              )
            })()}
            <p className="mt-auto pt-3 text-xs text-muted">{t('overview.byPingNote')}</p>
          </CardContent>
        </Card>
      </div>

      <div className="grid grid-cols-1 gap-6 xl:grid-cols-3">
        <Card className="flex flex-col xl:col-span-2">
          <CardHeader>
            <CardTitle>{t('desync.parryTiming')}</CardTitle>
            <div className="flex flex-wrap items-center gap-3">
              <LegendItem swatch="line-positive" label={t('legend.parrySuccess')} />
              <LegendItem swatch="line-negative" label={t('legend.parryFail')} />
              <LegendItem swatch="dash" label={t('legend.windowCenter')} />
            </div>
          </CardHeader>
          <CardContent className="flex flex-1 flex-col">
            {!profile.data && !profile.error && <Loading rows={4} className="h-[200px]" />}
            {profile.data && profile.data.parryTiming.total === 0 && (
              <Empty>{t('desync.parryTimingEmpty')}</Empty>
            )}
            {profile.data && profile.data.parryTiming.total > 0 && (
              <div className="flex flex-1 flex-col gap-3">
                <ParryTimingChart
                  height={264}
                  bins={profile.data.parryTiming.bins}
                  lang={lang}
                  labels={{
                    x: t('desync.axisOffset'),
                    success: t('legend.parrySuccess'),
                    fail: t('legend.parryFail'),
                    center: t('legend.windowCenter'),
                  }}
                />
                <dl className="grid grid-cols-3 gap-4 border-t border-rule pt-3">
                  <div className="flex flex-col gap-0.5">
                    <dt className="text-xs text-muted">{t('desync.parryEarly')}</dt>
                    <dd className="fig text-[17px] text-ink">{formatNumber(profile.data.parryTiming.earlyFail, lang)}</dd>
                  </div>
                  <div className="flex flex-col gap-0.5">
                    <dt className="text-xs text-muted">{t('desync.parryLate')}</dt>
                    <dd className={cn('fig text-[17px]', profile.data.parryTiming.lateFail > profile.data.parryTiming.earlyFail ? 'text-pill-negative-ink' : 'text-ink')}>
                      {formatNumber(profile.data.parryTiming.lateFail, lang)}
                    </dd>
                  </div>
                  <div className="flex flex-col gap-0.5">
                    <dt className="text-xs text-muted">{t('desync.parryMedianFail')}</dt>
                    <dd className="fig text-[17px] text-ink">
                      {profile.data.parryTiming.medianFailOffsetMs !== null
                        ? formatParryOffset(profile.data.parryTiming.medianFailOffsetMs)
                        : EMPTY}
                    </dd>
                  </div>
                </dl>
                <p className="text-xs text-muted">{t('desync.parryTimingNote')}</p>
              </div>
            )}
          </CardContent>
        </Card>

        <Card className="flex flex-col">
          <CardHeader>
            <CardTitle>{t('desync.reasons')}</CardTitle>
          </CardHeader>
          <CardContent className="flex flex-1 flex-col">
            {!profile.data && !profile.error && <Loading rows={4} />}
            {profile.data && profile.data.rejectReasons.length === 0 && (
              <Empty>{t('desync.reasonsEmpty')}</Empty>
            )}
            {profile.data && profile.data.rejectReasons.length > 0 && (
              <>
                <ul className="flex flex-col">
                  {profile.data.rejectReasons.map((item) => {
                    const active = !item.isOther && reason === item.reason
                    const rowContent = (
                      <>
                        <div className="min-w-0 flex-1">
                          <span className={cn('block truncate', item.isOther ? 'text-muted' : 'text-ink')}>{formatReason(item.reason, t)}</span>
                          <span className="mt-1 block">
                            <Bullet value={item.share} max={1} bad={!item.isOther && item.reason !== 'unspecified'} />
                          </span>
                        </div>
                        <div className="fig shrink-0 text-right">
                          <span className="block text-[15px] text-ink">{formatPercent(item.share, lang)}</span>
                          <span className="block text-xs text-muted">{formatNumber(item.count, lang)}</span>
                        </div>
                      </>
                    )
                    return (
                      <li key={item.isOther ? '__other__' : item.reason} className="border-t border-rule first:border-t-0">
                        {item.isOther ? (
                          <div className="-mx-2 flex w-[calc(100%+16px)] items-center justify-between gap-3 px-2 py-2.5">
                            {rowContent}
                          </div>
                        ) : (
                          <button
                            type="button"
                            onClick={() => toggleReason(item.reason)}
                            className={cn(
                              '-mx-2 flex w-[calc(100%+16px)] items-center justify-between gap-3 rounded-md px-2 py-2.5 text-left transition-colors hover:bg-raised/60',
                              active && 'bg-raised ring-1 ring-accent',
                            )}
                          >
                            {rowContent}
                          </button>
                        )}
                      </li>
                    )
                  })}
                </ul>
                <p className="mt-auto pt-3 text-xs text-muted">{t('desync.reasonsHint')}</p>
              </>
            )}
          </CardContent>
        </Card>
      </div>

      <Card>
        <CardHeader className="pb-1">
          <div className="flex flex-col gap-0.5">
            <CardTitle>{t('desync.events')}</CardTitle>
            <span className="text-xs text-muted">{t('timeline.clickHint')}</span>
          </div>
          {data && (
            <div className="flex flex-wrap items-center gap-2">
              <span className="fig text-xs text-muted">
                {t('desync.total', { total: formatNumber(data.total, lang), shown: formatNumber(data.items.length, lang) })}
              </span>
              {data.total > 0 && (
                <>
                  <Button variant="ghost" size="sm" disabled={exportAction.busy} onClick={() => exportEvents('csv')}>
                    <Download />
                    {t('export.csv')}
                  </Button>
                  <Button variant="ghost" size="sm" disabled={exportAction.busy} onClick={() => exportEvents('json')}>
                    <Download />
                    {t('export.json')}
                  </Button>
                </>
              )}
            </div>
          )}
        </CardHeader>
        <div className="flex flex-wrap items-end gap-3 px-5 pt-3 pb-4">
          <Field label={t('desync.type')}>
            <Select
              ariaLabel={t('desync.type')}
              value={query.type ?? ''}
              onChange={(next) => setQuery({ type: next })}
              options={[
                { value: '', label: t('common.all') },
                ...EVENT_TYPES.map((option) => ({
                  value: option,
                  label: t(`event.${option}` as TranslationKey),
                })),
              ]}
            />
          </Field>
          <Field label={t('desync.weapon')}>
            <Select
              ariaLabel={t('desync.weapon')}
              value={weapon}
              onChange={(next) => setQuery({ weapon: next })}
              options={[
                { value: '', label: t('common.all') },
                ...options.map((option) => ({ value: option, label: option })),
              ]}
            />
          </Field>
          {allReasonOptions.length > 0 && (
            <Field label={t('desync.reason')}>
              <Select
                ariaLabel={t('desync.reason')}
                value={reason}
                onChange={(next) => setQuery({ reason: next })}
                options={[
                  { value: '', label: t('common.all') },
                  ...allReasonOptions.map((option) => ({
                    value: option,
                    label: formatReason(option, t),
                  })),
                ]}
              />
            </Field>
          )}
          <Field label={t('desync.minPing')}>
            <Input type="number" min={0} step={10} className="fig w-32" value={minPing} onChange={(event) => setQuery({ minPing: event.target.value })} />
          </Field>
          <Field label={t('desync.minDistance')}>
            <Input type="number" min={0} step="any" className="fig w-36" value={minDistance} onChange={(event) => setQuery({ minDistance: event.target.value })} />
          </Field>
          <Switch label={t('desync.anomaliesOnly')} checked={anomaliesOnly} onCheckedChange={(checked) => setQuery({ anomalies: checked ? '1' : undefined })} />
          {hasPageFilters && (
            <Button
              variant="ghost"
              onClick={() => setQuery({ type: undefined, weapon: undefined, reason: undefined, minPing: undefined, minDistance: undefined, anomalies: undefined })}
            >
              <X />
              {t('desync.clear')}
            </Button>
          )}
        </div>
        {error && !data && <div className="px-5 pb-4"><ErrorState error={error} /></div>}
        {!data && !error && <div className="px-5 pb-5"><Loading rows={6} /></div>}
        {data && data.items.length === 0 && <div className="px-5 pb-5"><Empty>{t('desync.empty')}</Empty></div>}
        {data && data.items.length > 0 && (
          <div className="max-h-[640px] overflow-auto pb-2">
            <DesyncTable
              events={data.items}
              maxPingMs={maxPing}
              maxDistanceStuds={maxDist}
              selectedId={selectedEvent?.id}
              onSelect={setSelectedEvent}
            />
          </div>
        )}
      </Card>

      <EventTimeline event={selectedEvent} maxPingMs={maxPing} maxDistanceStuds={maxDist} onClose={() => setSelectedEvent(null)} />
    </>
  )
}
