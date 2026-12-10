import { Camera, Download, Loader2, Trash2, Upload } from 'lucide-react'
import { useContext, useRef, useState } from 'react'
import { formatParryOffset, formatReason } from '@/components/DesyncTable'
import { Empty, ErrorState, Loading, Notice, PageHeader } from '@/components/Feedback'
import { ScopeBar } from '@/components/Layout'
import { DemoNotice } from '@/components/PageBits'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Select } from '@/components/ui/select'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { api, downloadText } from '@/lib/api'
import { useGlobalFilters } from '@/lib/filters'
import { EMPTY, formatDateTime, formatNumber, formatPercent } from '@/lib/format'
import { useI18n, type Lang } from '@/lib/i18n'
import { StatusContext } from '@/lib/status'
import type { SnapshotDetail, SnapshotSummary } from '@/lib/types'
import { useAction } from '@/lib/useAction'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

interface Diff {
  text: string
  tone: 'good' | 'bad' | 'flat'
}

function diffMetric(
  before: number | null | undefined,
  after: number | null | undefined,
  kind: 'count' | 'rate' | 'ms' | 'dmg',
  betterWhen: 'up' | 'down' | 'neutral',
  lang: Lang,
): Diff | null {
  if (before === null || before === undefined || after === null || after === undefined) return null
  const delta = after - before
  const sign = delta > 0 ? '+' : delta < 0 ? '−' : '±'
  const mag = Math.abs(delta)
  const text =
    kind === 'rate'
      ? `${sign}${formatNumber(mag * 100, lang, 1)} pp`
      : kind === 'ms'
        ? `${sign}${formatNumber(mag, lang, 1)} ms`
        : kind === 'dmg'
          ? `${sign}${formatNumber(mag, lang, 1)}`
          : `${sign}${formatNumber(mag, lang)}`
  const small = kind === 'rate' ? mag < 0.002 : kind === 'ms' ? mag < 1 : kind === 'dmg' ? mag < 0.2 : mag === 0
  if (small || betterWhen === 'neutral') return { text, tone: 'flat' }
  const improved = betterWhen === 'up' ? delta > 0 : delta < 0
  return { text, tone: improved ? 'good' : 'bad' }
}

function toneClass(diff: Diff | null): string {
  if (!diff || diff.tone === 'flat') return 'text-muted'
  return diff.tone === 'good' ? 'text-positive' : 'text-negative'
}

function slugFile(name: string): string {
  const slug = name
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '')
    .slice(0, 48)
  return `${slug || 'snapshot'}.ct-snapshot.json`
}

function CompareSection({
  items,
  beforeId,
  afterId,
  onSelectBefore,
  onSelectAfter,
}: {
  items: SnapshotSummary[]
  beforeId: number
  afterId: number
  onSelectBefore: (id: number) => void
  onSelectAfter: (id: number) => void
}) {
  const { t, lang } = useI18n()
  const beforePoll = usePoll((signal) => api.snapshot(beforeId, signal), 60_000, `snap:${beforeId}`)
  const afterPoll = usePoll((signal) => api.snapshot(afterId, signal), 60_000, `snap:${afterId}`)

  const before: SnapshotDetail | undefined = beforePoll.data
  const after: SnapshotDetail | undefined = afterPoll.data
  const options = items.map((item) => ({ value: String(item.id), label: item.name }))

  const reasons = (() => {
    if (!before || !after) return []
    const left = new Map(before.data.profile.rejectReasons.filter((r) => !r.isOther).map((r) => [r.reason, r]))
    const right = new Map(after.data.profile.rejectReasons.filter((r) => !r.isOther).map((r) => [r.reason, r]))
    const keys = [...new Set([...left.keys(), ...right.keys()])]
    return keys
      .map((reason) => ({
        reason,
        before: left.get(reason),
        after: right.get(reason),
      }))
      .sort((a, b) => (b.after?.count ?? 0) + (b.before?.count ?? 0) - ((a.after?.count ?? 0) + (a.before?.count ?? 0)))
  })()

  const weapons = (() => {
    if (!before || !after) return []
    const left = new Map(before.data.weapons.map((w) => [w.weaponName, w]))
    const right = new Map(after.data.weapons.map((w) => [w.weaponName, w]))
    const names = [...new Set([...left.keys(), ...right.keys()])].sort((a, b) => a.localeCompare(b))
    return names.map((name) => ({ name, before: left.get(name), after: right.get(name) }))
  })()

  return (
    <div className="flex flex-col gap-6">
      <Card>
        <CardHeader>
          <CardTitle>{t('snapshots.compareTitle')}</CardTitle>
          <div className="flex flex-wrap items-center gap-4">
            <div className="flex items-center gap-2 text-xs text-muted">
              <span>{t('snapshots.before')}</span>
              <Select
                ariaLabel={t('snapshots.before')}
                align="right"
                value={String(beforeId)}
                onChange={(next) => onSelectBefore(Number(next))}
                className="h-7 min-w-[148px] text-xs"
                options={options}
              />
            </div>
            <div className="flex items-center gap-2 text-xs text-muted">
              <span>{t('snapshots.after')}</span>
              <Select
                ariaLabel={t('snapshots.after')}
                align="right"
                value={String(afterId)}
                onChange={(next) => onSelectAfter(Number(next))}
                className="h-7 min-w-[148px] text-xs"
                options={options}
              />
            </div>
          </div>
        </CardHeader>
        <CardContent>
          {(beforePoll.error || afterPoll.error) && <ErrorState error={(beforePoll.error || afterPoll.error)!} />}
          {(!before || !after) && !beforePoll.error && !afterPoll.error && <Loading rows={4} />}
          {before && after && (
            <div className="grid grid-cols-2 divide-rule rounded-md border lg:grid-cols-4 lg:divide-x [&>*]:border-rule max-lg:[&>*:nth-child(-n+2)]:border-b max-lg:[&>*:nth-child(odd)]:border-r">
              {[
                {
                  label: t('overview.rejection'),
                  from: formatPercent(before.data.overview.rejectionRate, lang),
                  to: formatPercent(after.data.overview.rejectionRate, lang),
                  diff: diffMetric(before.data.overview.rejectionRate, after.data.overview.rejectionRate, 'rate', 'down', lang),
                },
                {
                  label: t('overview.hits'),
                  from: formatNumber(before.data.overview.totalHits, lang),
                  to: formatNumber(after.data.overview.totalHits, lang),
                  diff: diffMetric(before.data.overview.totalHits, after.data.overview.totalHits, 'count', 'neutral', lang),
                },
                {
                  label: t('overview.ping'),
                  from: before.data.overview.avgPingMs !== null ? `${formatNumber(before.data.overview.avgPingMs, lang, 1)} ms` : EMPTY,
                  to: after.data.overview.avgPingMs !== null ? `${formatNumber(after.data.overview.avgPingMs, lang, 1)} ms` : EMPTY,
                  diff: diffMetric(before.data.overview.avgPingMs, after.data.overview.avgPingMs, 'ms', 'down', lang),
                },
                {
                  label: t('overview.parry'),
                  from: formatPercent(before.data.overview.parryRate, lang),
                  to: formatPercent(after.data.overview.parryRate, lang),
                  diff: diffMetric(before.data.overview.parryRate, after.data.overview.parryRate, 'rate', 'up', lang),
                },
              ].map((kpi) => (
                <div key={kpi.label} className="flex min-w-0 flex-col gap-1 px-4 py-3.5">
                  <span className="text-xs text-muted">{kpi.label}</span>
                  <div className="fig flex items-baseline gap-2 text-[19px] text-ink">
                    <span>{kpi.to}</span>
                    {kpi.diff && <span className={cn('text-xs', toneClass(kpi.diff))}>{kpi.diff.text}</span>}
                  </div>
                  <span className="fig text-xs text-muted">
                    {kpi.from} → {kpi.to}
                  </span>
                </div>
              ))}
            </div>
          )}
        </CardContent>
      </Card>

      {before && after && (
        <div className="grid grid-cols-1 gap-6 xl:grid-cols-2">
          <Card className="flex flex-col">
            <CardHeader>
              <CardTitle>{t('snapshots.parryDiff')}</CardTitle>
            </CardHeader>
            <CardContent className="flex-1">
              <dl className="grid grid-cols-3 gap-4">
                {[
                  {
                    label: t('desync.parryEarly'),
                    from: formatNumber(before.data.profile.parryTiming.earlyFail, lang),
                    to: formatNumber(after.data.profile.parryTiming.earlyFail, lang),
                    diff: diffMetric(before.data.profile.parryTiming.earlyFail, after.data.profile.parryTiming.earlyFail, 'count', 'down', lang),
                  },
                  {
                    label: t('desync.parryLate'),
                    from: formatNumber(before.data.profile.parryTiming.lateFail, lang),
                    to: formatNumber(after.data.profile.parryTiming.lateFail, lang),
                    diff: diffMetric(before.data.profile.parryTiming.lateFail, after.data.profile.parryTiming.lateFail, 'count', 'down', lang),
                  },
                  {
                    label: t('desync.parryMedianFail'),
                    from:
                      before.data.profile.parryTiming.medianFailOffsetMs !== null
                        ? formatParryOffset(before.data.profile.parryTiming.medianFailOffsetMs)
                        : EMPTY,
                    to:
                      after.data.profile.parryTiming.medianFailOffsetMs !== null
                        ? formatParryOffset(after.data.profile.parryTiming.medianFailOffsetMs)
                        : EMPTY,
                    diff: diffMetric(
                      before.data.profile.parryTiming.medianFailOffsetMs !== null
                        ? Math.abs(before.data.profile.parryTiming.medianFailOffsetMs)
                        : null,
                      after.data.profile.parryTiming.medianFailOffsetMs !== null
                        ? Math.abs(after.data.profile.parryTiming.medianFailOffsetMs)
                        : null,
                      'ms',
                      'down',
                      lang,
                    ),
                  },
                ].map((metric) => (
                  <div key={metric.label} className="flex flex-col gap-0.5">
                    <dt className="text-xs text-muted">{metric.label}</dt>
                    <dd className="fig text-[17px] text-ink">{metric.to}</dd>
                    <dd className="fig text-xs text-muted">
                      {metric.from} → {metric.to}
                      {metric.diff && <span className={cn('ml-1.5', toneClass(metric.diff))}>{metric.diff.text}</span>}
                    </dd>
                  </div>
                ))}
              </dl>
            </CardContent>
          </Card>

          <Card className="flex flex-col">
            <CardHeader>
              <CardTitle>{t('snapshots.reasonsDiff')}</CardTitle>
            </CardHeader>
            <CardContent className="flex-1">
              {reasons.length === 0 ? (
                <Empty>{t('snapshots.noReasons')}</Empty>
              ) : (
                <ul className="flex flex-col">
                  {reasons.slice(0, 6).map((row) => {
                    const diff = diffMetric(row.before?.share ?? 0, row.after?.share ?? 0, 'rate', 'down', lang)
                    return (
                      <li key={row.reason} className="flex items-center justify-between gap-4 border-t border-rule py-2 first:border-t-0 first:pt-0">
                        <span className="truncate text-ink">{formatReason(row.reason, t)}</span>
                        <span className="fig shrink-0 text-xs text-soft">
                          {formatPercent(row.before?.share ?? 0, lang)} → {formatPercent(row.after?.share ?? 0, lang)}
                          {diff && <span className={cn('ml-2', toneClass(diff))}>{diff.text}</span>}
                        </span>
                      </li>
                    )
                  })}
                </ul>
              )}
            </CardContent>
          </Card>
        </div>
      )}

      {before && after && (
        <Card>
          <CardHeader>
            <CardTitle>{t('snapshots.weaponsDiff')}</CardTitle>
            <span className="fig text-xs text-muted">{formatNumber(weapons.length, lang)}</span>
          </CardHeader>
          <div className="pt-2 pb-2">
            {weapons.length === 0 ? (
              <div className="px-5 pb-3">
                <Empty>{t('snapshots.noWeapons')}</Empty>
              </div>
            ) : (
              <Table>
                <TableHeader>
                  <tr>
                    <TableHead>{t('col.weapon')}</TableHead>
                    <TableHead className="text-right">{t('weapons.attempts')}</TableHead>
                    <TableHead className="text-right">{t('weapons.hitRate')}</TableHead>
                    <TableHead className="text-right">{t('weapons.parrySuffered')}</TableHead>
                    <TableHead className="text-right">{t('weapons.rejectionRate')}</TableHead>
                    <TableHead className="text-right">{t('weapons.avgDamage')}</TableHead>
                  </tr>
                </TableHeader>
                <TableBody>
                  {weapons.map(({ name, before: b, after: a }) => {
                    const hitDiff = diffMetric(b?.hitRate, a?.hitRate, 'rate', 'neutral', lang)
                    const parryDiff = diffMetric(b?.parrySufferedRate, a?.parrySufferedRate, 'rate', 'neutral', lang)
                    const rejDiff = diffMetric(b?.rejectionRate, a?.rejectionRate, 'rate', 'down', lang)
                    const dmgDiff = diffMetric(b?.avgDamage, a?.avgDamage, 'dmg', 'neutral', lang)
                    return (
                      <TableRow key={name}>
                        <TableCell className="text-ink">{name}</TableCell>
                        <TableCell className="fig text-right text-soft">
                          {formatNumber(b?.attempts, lang)} → {formatNumber(a?.attempts, lang)}
                        </TableCell>
                        <TableCell className="fig text-right">
                          <span className="text-soft">
                            {formatPercent(b?.hitRate, lang)} → {formatPercent(a?.hitRate, lang)}
                          </span>
                          {hitDiff && <span className="ml-2 text-xs text-muted">{hitDiff.text}</span>}
                        </TableCell>
                        <TableCell className="fig text-right">
                          <span className="text-soft">
                            {formatPercent(b?.parrySufferedRate, lang)} → {formatPercent(a?.parrySufferedRate, lang)}
                          </span>
                          {parryDiff && <span className="ml-2 text-xs text-muted">{parryDiff.text}</span>}
                        </TableCell>
                        <TableCell className="fig text-right">
                          <span className="text-soft">
                            {formatPercent(b?.rejectionRate, lang)} → {formatPercent(a?.rejectionRate, lang)}
                          </span>
                          {rejDiff && <span className={cn('ml-2 text-xs', toneClass(rejDiff))}>{rejDiff.text}</span>}
                        </TableCell>
                        <TableCell className="fig text-right">
                          <span className="text-soft">
                            {formatNumber(b?.avgDamage, lang, 1)} → {formatNumber(a?.avgDamage, lang, 1)}
                          </span>
                          {dmgDiff && <span className="ml-2 text-xs text-muted">{dmgDiff.text}</span>}
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            )}
          </div>
        </Card>
      )}
    </div>
  )
}

export function Snapshots() {
  const { t, lang } = useI18n()
  const filters = useGlobalFilters()
  const status = useContext(StatusContext)
  const { data, error } = usePoll((signal) => api.snapshots(signal), 15_000, 'snapshots')
  const createAction = useAction()
  const importAction = useAction()
  const exportAction = useAction()
  const deleteAction = useAction()
  const fileInputRef = useRef<HTMLInputElement>(null)

  const [name, setName] = useState('')
  const [note, setNote] = useState('')
  const [message, setMessage] = useState<string | null>(null)
  const [selectedBefore, setSelectedBefore] = useState<number | null>(null)
  const [selectedAfter, setSelectedAfter] = useState<number | null>(null)

  const items = data?.items ?? []
  const validIds = new Set(items.map((item) => item.id))
  const afterId = selectedAfter !== null && validIds.has(selectedAfter) ? selectedAfter : items[0]?.id ?? null
  const beforeId =
    selectedBefore !== null && validIds.has(selectedBefore)
      ? selectedBefore
      : (items.find((item) => item.id !== afterId)?.id ?? items[1]?.id ?? null)

  const saveSnapshot = async () => {
    const clean = name.trim()
    if (!clean) return
    setMessage(null)
    const created = await createAction.run(() =>
      api.createSnapshot({
        name: clean,
        note: note.trim() || undefined,
        source: filters.source,
        hours: filters.hours,
      }),
    )
    if (created) {
      setName('')
      setNote('')
      setMessage(t('snapshots.saved'))
    }
  }

  const handleImportFile = async (file: File) => {
    setMessage(null)
    const result = await importAction.run(async () => {
      const text = await file.text()
      const parsed: unknown = JSON.parse(text)
      return api.importSnapshot(parsed)
    })
    if (result) {
      setMessage(t('snapshots.imported', { name: result.name }))
    }
  }

  const handleExport = async (item: SnapshotSummary) => {
    await exportAction.run(async () => {
      const json = await api.exportSnapshot(item.id)
      downloadText(json, slugFile(item.name), 'application/json; charset=utf-8')
    })
  }

  const actionError = createAction.error || importAction.error || exportAction.error || deleteAction.error

  return (
    <>
      <PageHeader
        title={t('snapshots.title')}
        subtitle={t('snapshots.subtitle')}
        meta={status?.hasDemoData ? <DemoNotice /> : undefined}
        actions={
          <>
            <input
              ref={fileInputRef}
              type="file"
              accept=".json,application/json"
              className="hidden"
              onChange={(event) => {
                const file = event.target.files?.[0]
                event.target.value = ''
                if (file) void handleImportFile(file)
              }}
            />
            <Button disabled={importAction.busy} onClick={() => fileInputRef.current?.click()}>
              {importAction.busy ? <Loader2 className="animate-spin" /> : <Upload />}
              {t('snapshots.import')}
            </Button>
          </>
        }
        controls={<ScopeBar />}
      />

      <Card>
        <CardHeader>
          <CardTitle>{t('snapshots.saveTitle')}</CardTitle>
          <span className="fig text-xs text-muted">
            {t('snapshots.scope', { source: t(`source.${filters.source}`), hours: filters.hours })}
          </span>
        </CardHeader>
        <CardContent className="flex flex-col gap-3">
          <form
            className="flex flex-wrap items-center gap-3"
            onSubmit={(event) => {
              event.preventDefault()
              void saveSnapshot()
            }}
          >
            <Input
              className="min-w-[220px] flex-1"
              maxLength={80}
              placeholder={t('snapshots.namePlaceholder')}
              value={name}
              onChange={(event) => setName(event.target.value)}
            />
            <Input
              className="min-w-[220px] flex-1"
              maxLength={300}
              placeholder={t('snapshots.notePlaceholder')}
              value={note}
              onChange={(event) => setNote(event.target.value)}
            />
            <Button type="submit" variant="primary" disabled={createAction.busy || !name.trim()}>
              {createAction.busy ? <Loader2 className="animate-spin" /> : <Camera />}
              {t('snapshots.save')}
            </Button>
          </form>
          {message && <Notice tone="success">{message}</Notice>}
          {actionError && <Notice tone="error">{actionError}</Notice>}
        </CardContent>
      </Card>

      {error && !data && <ErrorState error={error} />}
      {!data && !error && <Loading rows={4} />}

      {data && items.length >= 2 && beforeId !== null && afterId !== null && (
        <CompareSection
          items={items}
          beforeId={beforeId}
          afterId={afterId}
          onSelectBefore={setSelectedBefore}
          onSelectAfter={setSelectedAfter}
        />
      )}

      {data && items.length === 1 && <Empty>{t('snapshots.needTwo')}</Empty>}

      {data && (
        <Card>
          <CardHeader>
            <CardTitle>{t('snapshots.listTitle')}</CardTitle>
            <span className="fig text-xs text-muted">{formatNumber(items.length, lang)}</span>
          </CardHeader>
          <CardContent>
            {items.length === 0 ? (
              <Empty>{t('snapshots.empty')}</Empty>
            ) : (
              <ul className="flex flex-col">
                {items.map((item) => (
                  <li
                    key={item.id}
                    className="flex flex-wrap items-center justify-between gap-4 border-t border-rule py-3 first:border-t-0 first:pt-1"
                  >
                    <div className="min-w-0 flex-1">
                      <span className="block truncate font-medium text-ink">{item.name}</span>
                      {item.note && <span className="block truncate text-xs text-soft">{item.note}</span>}
                      <span className="fig block text-xs text-muted">
                        {formatDateTime(item.createdUtc, lang)} · {t(`source.${item.source}`)} · {item.hours} h ·{' '}
                        {t('snapshots.weaponsCount', { count: item.weaponCount })}
                      </span>
                    </div>
                    <div className="fig flex flex-wrap items-center gap-5 text-xs text-soft">
                      <span>{formatNumber(item.totalHits, lang)} hits</span>
                      <span>
                        {t('col.rejection')}: <strong className="font-normal text-ink">{formatPercent(item.rejectionRate, lang)}</strong>
                      </span>
                      <span>
                        {t('col.ping')}:{' '}
                        <strong className="font-normal text-ink">
                          {item.avgPingMs !== null ? `${formatNumber(item.avgPingMs, lang, 1)} ms` : EMPTY}
                        </strong>
                      </span>
                      <span>
                        {t('overview.parryRate')}: <strong className="font-normal text-ink">{formatPercent(item.parryRate, lang)}</strong>
                      </span>
                      <div className="flex items-center gap-1.5">
                        <Button
                          variant="ghost"
                          size="sm"
                          disabled={exportAction.busy}
                          onClick={() => void handleExport(item)}
                          title={t('snapshots.export')}
                        >
                          <Download />
                          {t('snapshots.export')}
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          disabled={deleteAction.busy}
                          onClick={() => void deleteAction.run(() => api.deleteSnapshot(item.id))}
                          title={t('snapshots.delete')}
                          aria-label={t('snapshots.delete')}
                        >
                          <Trash2 className="text-muted hover:text-pill-negative-ink" />
                        </Button>
                      </div>
                    </div>
                  </li>
                ))}
              </ul>
            )}
          </CardContent>
        </Card>
      )}
    </>
  )
}
