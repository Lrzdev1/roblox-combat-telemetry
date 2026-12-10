import { ArrowDown, ArrowUp, Download } from 'lucide-react'
import { useContext, useState } from 'react'
import { Bullet, LegendItem, WeaponMap } from '@/components/charts'
import { Empty, ErrorState, Loading, PageHeader } from '@/components/Feedback'
import { ScopeBar } from '@/components/Layout'
import { Link } from '@/components/Link'
import { DemoNotice } from '@/components/PageBits'
import { playedVersions, VersionCompare } from '@/components/VersionCompare'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { api, downloadText } from '@/lib/api'
import { useGlobalFilters, withGlobalFilters } from '@/lib/filters'
import { formatNumber, formatPercent } from '@/lib/format'
import { useI18n, type TranslationKey } from '@/lib/i18n'
import { useLocation } from '@/lib/router'
import { StatusContext } from '@/lib/status'
import { MAX_PING_MS, type WeaponStats } from '@/lib/types'
import { useAction } from '@/lib/useAction'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

type SortKey = 'weaponName' | 'attempts' | 'hitRate' | 'rejectionRate' | 'parrySufferedRate' | 'avgDamage' | 'avgPingMs'

interface Sort {
  key: SortKey
  descending: boolean
}

const COLUMNS: ReadonlyArray<{ key: SortKey; label: TranslationKey; numeric: boolean }> = [
  { key: 'weaponName', label: 'col.weapon', numeric: false },
  { key: 'attempts', label: 'weapons.attempts', numeric: true },
  { key: 'hitRate', label: 'weapons.hitRate', numeric: true },
  { key: 'parrySufferedRate', label: 'weapons.parrySuffered', numeric: true },
  { key: 'rejectionRate', label: 'weapons.rejectionRate', numeric: true },
  { key: 'avgDamage', label: 'weapons.avgDamage', numeric: true },
  { key: 'avgPingMs', label: 'weapons.avgPing', numeric: true },
]

/** Weapons with fewer attempts than this are too noisy to compare. */
const MIN_ATTEMPTS = 30

type Flag = 'high' | 'low' | null

interface FlagRule {
  /** Relative distance from the median that counts as an outlier (0.15 = ±15%). */
  relative: number
  /** Minimum absolute gap (in rate units) so tiny rates don't flag on noise. */
  absolute: number
}

const HIT_RULE: FlagRule = { relative: 0.15, absolute: 0.05 }
const PARRY_RULE: FlagRule = { relative: 0.5, absolute: 0.02 }

function median(values: Array<number | null>): number | null {
  const sorted = values.filter((value): value is number => value !== null).sort((a, b) => a - b)
  if (sorted.length < 3) return null
  const middle = Math.floor(sorted.length / 2)
  return sorted.length % 2 === 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2
}

function flagFor(value: number | null, middle: number | null, rule: FlagRule): Flag {
  if (value === null || middle === null) return null
  if (Math.abs(value - middle) < rule.absolute) return null
  if (value > middle * (1 + rule.relative)) return 'high'
  if (value < middle * (1 - rule.relative)) return 'low'
  return null
}

function sortWeapons(items: WeaponStats[], { key, descending }: Sort): WeaponStats[] {
  const direction = descending ? -1 : 1
  return [...items].sort((a, b) => {
    const left = a[key]
    const right = b[key]
    if (left === null) return right === null ? 0 : 1
    if (right === null) return -1
    if (typeof left === 'string' && typeof right === 'string') return left.localeCompare(right) * direction
    return ((left as number) - (right as number)) * direction
  })
}

interface Judged {
  weapon: WeaponStats
  hit: Flag
  parry: Flag
  /** Hits more and gets parried less than the rest: the balance problem. */
  op: boolean
}

export function Weapons() {
  const { t, lang } = useI18n()
  const filters = useGlobalFilters()
  const { params } = useLocation()
  const status = useContext(StatusContext)
  const maxPing = status?.thresholds?.maxPingMs ?? MAX_PING_MS
  const desyncHref = (weaponName: string) => {
    const base = withGlobalFilters('/desync', params)
    return `${base}${base.includes('?') ? '&' : '?'}weapon=${encodeURIComponent(weaponName)}`
  }
  const [sort, setSort] = useState<Sort>({ key: 'attempts', descending: true })
  const exportAction = useAction()
  const { data, error } = usePoll((signal) => api.weapons(filters, signal), 10_000, `weapons:${filters.source}:${filters.hours}`)
  const versions = usePoll((signal) => api.weaponVersions(filters, signal), 30_000, `versions:${filters.source}:${filters.hours}`)
  const mixed = playedVersions(versions.data?.versions ?? [])

  const items = data?.items ?? []
  const comparable = items.filter((weapon) => weapon.attempts >= MIN_ATTEMPTS)
  const medianHit = median(comparable.map((weapon) => weapon.hitRate))
  const medianParry = median(comparable.map((weapon) => weapon.parrySufferedRate))
  const judged = new Map<string, Judged>(
    comparable.map((weapon) => {
      const hit = flagFor(weapon.hitRate, medianHit, HIT_RULE)
      const parry = flagFor(weapon.parrySufferedRate, medianParry, PARRY_RULE)
      return [weapon.weaponName, { weapon, hit, parry, op: hit === 'high' && parry === 'low' }]
    }),
  )
  const outliers = [...judged.values()].filter((entry) => entry.hit || entry.parry).sort((a, b) => Number(b.op) - Number(a.op))
  const lead = outliers[0]

  const subtitle = !data
    ? undefined
    : lead && lead.weapon.hitRate !== null && lead.weapon.parrySufferedRate !== null
      ? t('weapons.finding', {
          weapon: lead.weapon.weaponName,
          hit: formatPercent(lead.weapon.hitRate, lang),
          medianHit: formatPercent(medianHit, lang),
          parry: formatPercent(lead.weapon.parrySufferedRate, lang),
          medianParry: formatPercent(medianParry, lang),
        })
      : t('weapons.findingNone')

  const toggleSort = (key: SortKey) =>
    setSort((current) => (current.key === key ? { key, descending: !current.descending } : { key, descending: key !== 'weaponName' }))

  const exportWeapons = (format: 'csv' | 'json') => {
    void exportAction.run(async () => {
      const content = await api.exportWeapons(filters, format)
      const mime = format === 'csv' ? 'text/csv; charset=utf-8' : 'application/json; charset=utf-8'
      downloadText(content, `combat-weapons-${filters.source}-${filters.hours}h.${format}`, mime)
    })
  }

  return (
    <>
      <PageHeader
        title={t('weapons.title')}
        subtitle={subtitle}
        meta={status?.hasDemoData ? <DemoNotice /> : undefined}
        actions={
          items.length > 0 ? (
            <>
              <Button size="sm" disabled={exportAction.busy} onClick={() => exportWeapons('csv')}>
                <Download />
                {t('export.csv')}
              </Button>
              <Button size="sm" disabled={exportAction.busy} onClick={() => exportWeapons('json')}>
                <Download />
                {t('export.json')}
              </Button>
            </>
          ) : undefined
        }
        controls={<ScopeBar />}
      />

      {error && !data && <ErrorState error={error} />}
      {!data && !error && <Loading rows={6} />}
      {data && items.length === 0 && <Empty>{t('weapons.empty')}</Empty>}

      {data && items.length > 0 && (
        <>
          <div className="grid grid-cols-1 items-start gap-6 xl:grid-cols-3">
            <Card className="xl:col-span-2">
              <CardHeader>
                <CardTitle>{t('weapons.map')}</CardTitle>
                <div className="flex flex-wrap items-center gap-3">
                  <LegendItem swatch="dot-negative" label={t('weapons.outliers')} />
                  <LegendItem swatch="dash" label={t('weapons.median')} />
                </div>
              </CardHeader>
              <CardContent>
                {comparable.length > 0 ? (
                  <WeaponMap
                    lang={lang}
                    medians={{ hit: medianHit, parry: medianParry }}
                    labels={{ x: t('weapons.axisHit'), y: t('weapons.axisParry'), median: t('weapons.median') }}
                    weapons={comparable
                      .filter((weapon) => weapon.hitRate !== null && weapon.parrySufferedRate !== null)
                      .map((weapon) => {
                        const entry = judged.get(weapon.weaponName)
                        return {
                          name: weapon.weaponName,
                          hitRate: weapon.hitRate as number,
                          parryRate: weapon.parrySufferedRate as number,
                          attempts: weapon.attempts,
                          flagged: Boolean(entry && (entry.hit || entry.parry)),
                        }
                      })}
                  />
                ) : (
                  <Empty>{t('weapons.tooFew', { min: MIN_ATTEMPTS })}</Empty>
                )}
                {comparable.length > 0 && comparable.length < items.length && (
                  <p className="mt-2 text-xs text-muted">{t('weapons.tooFew', { min: MIN_ATTEMPTS })}</p>
                )}
              </CardContent>
            </Card>

            <Card>
              <CardHeader>
                <CardTitle>{t('weapons.outliers')}</CardTitle>
              </CardHeader>
              <CardContent>
                {outliers.length === 0 ? (
                  <Empty>{t('weapons.noOutliers', { min: MIN_ATTEMPTS })}</Empty>
                ) : (
                  <ul className="flex flex-col">
                    {outliers.map(({ weapon, hit, parry, op }) => (
                      <li key={weapon.weaponName} className="flex flex-col gap-2 border-t border-rule py-3 first:border-t-0 first:pt-1">
                        <div className="flex items-center justify-between gap-3">
                          <Link to={desyncHref(weapon.weaponName)} className="truncate text-[14px] font-semibold text-ink underline-offset-4 hover:underline">
                            {weapon.weaponName}
                          </Link>
                          {op && <Badge variant="danger">{t('weapons.flagOp')}</Badge>}
                        </div>
                        <dl className="grid grid-cols-2 gap-x-4 text-xs">
                          <dt className="text-muted">{t('weapons.hitRate')}</dt>
                          <dt className="text-muted">{t('weapons.parrySuffered')}</dt>
                          <dd className={cn('fig text-[15px]', hit ? 'text-pill-negative-ink' : 'text-soft')}>
                            {formatPercent(weapon.hitRate, lang)}
                            <span className="ml-1.5 font-sans text-xs text-muted">{t('weapons.median')} {formatPercent(medianHit, lang)}</span>
                          </dd>
                          <dd className={cn('fig text-[15px]', parry ? 'text-pill-negative-ink' : 'text-soft')}>
                            {formatPercent(weapon.parrySufferedRate, lang)}
                            <span className="ml-1.5 font-sans text-xs text-muted">{t('weapons.median')} {formatPercent(medianParry, lang)}</span>
                          </dd>
                        </dl>
                      </li>
                    ))}
                  </ul>
                )}
                {comparable.length > outliers.length && (
                  <div className="mt-2 border-t border-rule pt-3">
                    <span className="text-xs text-muted">{t('weapons.within')}</span>
                    <p className="mt-1 text-[13px] text-soft">
                      {comparable
                        .filter((weapon) => !outliers.some((entry) => entry.weapon.weaponName === weapon.weaponName))
                        .map((weapon) => weapon.weaponName)
                        .join(' · ')}
                    </p>
                  </div>
                )}
                {mixed.length >= 2 && (
                  <p className="mt-3 flex items-start gap-2 border-t border-rule pt-3 text-xs text-soft">
                    <span className="mt-1.5 size-1.5 shrink-0 rounded-full bg-warning" aria-hidden />
                    {t('versions.mixed', { versions: mixed.map((version) => `v${version.placeVersion}`).join(', ') })}
                  </p>
                )}
              </CardContent>
            </Card>
          </div>

          <VersionCompare data={versions.data} error={versions.error} />

          <Card>
            <CardHeader>
              <CardTitle>{t('weapons.all')}</CardTitle>
              <span className="fig text-xs text-muted">{formatNumber(items.length, lang)}</span>
            </CardHeader>
            <div className="pt-2 pb-2">
              <Table>
                <TableHeader>
                  <tr>
                    {COLUMNS.map((column) => {
                      const active = sort.key === column.key
                      const Arrow = sort.descending ? ArrowDown : ArrowUp
                      return (
                        <TableHead key={column.key} className={cn(column.numeric && 'text-right')} aria-sort={active ? (sort.descending ? 'descending' : 'ascending') : undefined}>
                          <button type="button" onClick={() => toggleSort(column.key)} className={cn('inline-flex items-center gap-1 hover:text-ink', active && 'text-ink')}>
                            {t(column.label)}
                            {active && <Arrow className="size-3" />}
                          </button>
                        </TableHead>
                      )
                    })}
                  </tr>
                </TableHeader>
                <TableBody>
                  {sortWeapons(items, sort).map((weapon) => {
                    const entry = judged.get(weapon.weaponName)
                    const few = weapon.attempts < MIN_ATTEMPTS
                    return (
                      <TableRow key={weapon.weaponName}>
                        <TableCell className="max-w-[240px]">
                          <span className={cn('inline-flex items-center gap-2', few ? 'text-muted' : 'text-ink')}>
                            <Link to={desyncHref(weapon.weaponName)} className="truncate underline-offset-4 hover:underline">
                              {weapon.weaponName}
                            </Link>
                            {entry?.op && <Badge variant="danger">{t('weapons.flagOp')}</Badge>}
                          </span>
                        </TableCell>
                        <TableCell className="fig text-right text-soft">{formatNumber(weapon.attempts, lang)}</TableCell>
                        <TableCell className="text-right">
                          <span className="inline-flex items-center gap-3">
                            <Bullet value={weapon.hitRate} reference={few ? null : medianHit} bad={Boolean(entry?.hit)} />
                            <span className={cn('fig w-14', entry?.hit ? 'text-pill-negative-ink' : 'text-ink')}>{formatPercent(weapon.hitRate, lang)}</span>
                          </span>
                        </TableCell>
                        <TableCell className="text-right">
                          <span className="inline-flex items-center gap-3">
                            <Bullet value={weapon.parrySufferedRate} reference={few ? null : medianParry} max={Math.max(0.2, (medianParry ?? 0) * 2.5)} bad={Boolean(entry?.parry)} />
                            <span className={cn('fig w-14', entry?.parry ? 'text-pill-negative-ink' : 'text-ink')}>{formatPercent(weapon.parrySufferedRate, lang)}</span>
                          </span>
                        </TableCell>
                        <TableCell className="fig text-right text-soft">{formatPercent(weapon.rejectionRate, lang)}</TableCell>
                        <TableCell className="fig text-right text-soft">{formatNumber(weapon.avgDamage, lang, 1)}</TableCell>
                        <TableCell className={cn('fig text-right', (weapon.avgPingMs ?? 0) > maxPing ? 'text-pill-negative-ink' : 'text-soft')}>
                          {formatNumber(weapon.avgPingMs, lang, 0)}
                          {weapon.avgPingMs !== null && <span className="text-muted"> ms</span>}
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            </div>
          </Card>
        </>
      )}
    </>
  )
}
