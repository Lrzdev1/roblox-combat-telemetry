import { Empty, ErrorState, Loading } from '@/components/Feedback'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Select } from '@/components/ui/select'
import { compare, DumbbellPanel, type DumbbellLabels, type DumbbellRow } from '@/components/versionChart'
import { formatNumber, formatPercent } from '@/lib/format'
import { useI18n } from '@/lib/i18n'
import { setQuery, useLocation } from '@/lib/router'
import type { PlaceVersion, VersionWeapon, WeaponVersions } from '@/lib/types'

/** Below this many attempts in either version a weapon is too thin to compare. */
const MIN_ATTEMPTS = 30
/** A version needs this much play to be offered as a default side of the comparison. */
const MIN_VERSION_ATTEMPTS = 100

/** Versions with enough play to stand for the game in that period. */
export function playedVersions(versions: PlaceVersion[]): PlaceVersion[] {
  return versions.filter((version) => version.attempts >= MIN_VERSION_ATTEMPTS)
}

function defaultPair(versions: PlaceVersion[]): [number, number] | null {
  const played = playedVersions(versions)
  if (played.length < 2) return null
  return [played[played.length - 2].placeVersion, played[played.length - 1].placeVersion]
}

/** Weapon balance before and after an update, per place version, with only real changes in full ink. */
export function VersionCompare({ data, error }: { data: WeaponVersions | undefined; error: Error | undefined }) {
  const { t, lang } = useI18n()
  const { params } = useLocation()

  const versions = data?.versions ?? []
  const fallback = defaultPair(versions)
  const known = (value: string | null) => (value && versions.some((v) => String(v.placeVersion) === value) ? Number(value) : null)
  const before = known(params.get('before')) ?? fallback?.[0] ?? null
  const after = known(params.get('after')) ?? fallback?.[1] ?? null

  const span = new Intl.DateTimeFormat(lang, { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false })
  const describe = (version: PlaceVersion) =>
    t('versions.meta', {
      servers: formatNumber(version.servers, lang),
      attempts: formatNumber(version.attempts, lang),
      from: span.format(Date.parse(version.from)),
      to: span.format(Date.parse(version.to)),
    })

  const byVersion = (version: number | null) => new Map((data?.weapons ?? []).filter((w) => w.placeVersion === version).map((w) => [w.weaponName, w]))
  const left = byVersion(before)
  const right = byVersion(after)
  const both = [...right.values()].filter((w) => (left.get(w.weaponName)?.attempts ?? 0) >= MIN_ATTEMPTS && w.attempts >= MIN_ATTEMPTS)

  const pairs = both.map((w) => {
    const old = left.get(w.weaponName) as VersionWeapon
    return {
      name: w.weaponName,
      old,
      now: w,
      hit: compare({ hits: old.confirmed, total: old.attempts }, { hits: w.confirmed, total: w.attempts }),
      parry: compare({ hits: old.parrySuccess, total: old.attempts }, { hits: w.parrySuccess, total: w.attempts }),
    }
  })
  const strength = (pair: (typeof pairs)[number]) => Math.max(Math.abs(pair.hit?.z ?? 0), Math.abs(pair.parry?.z ?? 0))
  pairs.sort((a, b) => strength(b) - strength(a))

  const rowsFor = (metric: 'hit' | 'parry'): DumbbellRow[] =>
    pairs
      .filter((pair) => pair[metric] !== null)
      .map((pair) => ({
        name: pair.name,
        change: pair[metric]!,
        totals: { before: pair.old.attempts, after: pair.now.attempts },
        emphasis: Boolean(pair.hit?.significant || pair.parry?.significant),
      }))

  const lead = pairs.find((pair) => pair.hit?.significant || pair.parry?.significant)
  const onlyAfter = [...right.keys()].filter((name) => !left.has(name))
  const onlyBefore = [...left.keys()].filter((name) => !right.has(name))

  const panelLabels = (title: string): DumbbellLabels => ({
    title,
    before: `v${before}`,
    after: `v${after}`,
    change: t('versions.change'),
    significant: t('versions.significant'),
    noise: t('versions.noise'),
  })

  const picker = (label: string, value: number | null, key: 'before' | 'after') => (
    <div className="flex items-center gap-2 text-xs text-muted">
      <span>{label}</span>
      <Select
        ariaLabel={label}
        align="right"
        value={value === null ? '' : String(value)}
        onChange={(next) => setQuery({ [key]: next })}
        className="h-7 min-w-[92px] text-xs"
        options={versions.map((version) => ({
          value: String(version.placeVersion),
          label: `v${version.placeVersion}`,
        }))}
      />
    </div>
  )

  const beforeVersion = versions.find((v) => v.placeVersion === before)
  const afterVersion = versions.find((v) => v.placeVersion === after)

  return (
    <Card>
      <CardHeader>
        <CardTitle>{t('versions.title')}</CardTitle>
        {versions.length >= 2 && (
          <div className="flex flex-wrap items-center gap-3">
            {picker(t('versions.before'), before, 'before')}
            {picker(t('versions.after'), after, 'after')}
          </div>
        )}
      </CardHeader>
      <CardContent>
        {error && !data && <ErrorState error={error} />}
        {!data && !error && <Loading rows={5} />}
        {data && versions.length === 0 && <Empty>{t('versions.none')}</Empty>}
        {data && versions.length > 0 && (before === null || after === null) && (
          <Empty>
            {t('versions.single', { version: (playedVersions(versions).at(-1) ?? versions[versions.length - 1]).placeVersion })}
          </Empty>
        )}
        {data && before !== null && after !== null && (
          <div className="flex flex-col gap-5">
            <p className="text-[14px] text-soft">
              {lead && lead.hit && lead.parry
                ? t('versions.finding', {
                    version: after,
                    weapon: lead.name,
                    hitBefore: formatPercent(lead.hit.before, lang),
                    hitAfter: formatPercent(lead.hit.after, lang),
                    parryBefore: formatPercent(lead.parry.before, lang),
                    parryAfter: formatPercent(lead.parry.after, lang),
                  })
                : t('versions.findingNone', { before, after })}
            </p>
            <div className="flex flex-wrap gap-x-6 gap-y-1.5 text-xs text-muted">
              {beforeVersion && (
                <span className="inline-flex items-center gap-2">
                  <span className="size-2.5 rounded-full border-[1.5px] border-soft" aria-hidden />
                  <span className="fig text-soft">v{before}</span> {describe(beforeVersion)}
                </span>
              )}
              {afterVersion && (
                <span className="inline-flex items-center gap-2">
                  <span className="size-2.5 rounded-full bg-ink" aria-hidden />
                  <span className="fig text-ink">v{after}</span> {describe(afterVersion)}
                </span>
              )}
              <span className="inline-flex items-center gap-2">
                <span className="w-4 border-t-2 border-ink" aria-hidden />
                {t('versions.significant')}
              </span>
            </div>
            {pairs.length === 0 ? (
              <Empty>{t('versions.tooFew', { min: MIN_ATTEMPTS })}</Empty>
            ) : (
              <div className="grid grid-cols-1 gap-x-10 gap-y-6 md:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)]">
                <DumbbellPanel rows={rowsFor('hit')} lang={lang} labels={panelLabels(t('weapons.hitRate'))} showNames />
                <div className="hidden md:block">
                  <DumbbellPanel rows={rowsFor('parry')} lang={lang} labels={panelLabels(t('weapons.parrySuffered'))} showNames={false} />
                </div>
                <div className="md:hidden">
                  <DumbbellPanel rows={rowsFor('parry')} lang={lang} labels={panelLabels(t('weapons.parrySuffered'))} showNames />
                </div>
              </div>
            )}
            {(onlyAfter.length > 0 || onlyBefore.length > 0) && (
              <p className="text-xs text-muted">
                {onlyAfter.length > 0 && t('versions.only', { version: after, names: onlyAfter.join(' · ') })}
                {onlyAfter.length > 0 && onlyBefore.length > 0 && ' — '}
                {onlyBefore.length > 0 && t('versions.only', { version: before, names: onlyBefore.join(' · ') })}
              </p>
            )}
          </div>
        )}
      </CardContent>
    </Card>
  )
}
