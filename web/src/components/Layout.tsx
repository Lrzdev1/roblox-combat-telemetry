import { Crosshair, Gauge, GitCompareArrows, Power, Settings, Swords, type LucideIcon } from 'lucide-react'
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { DrainAlert } from '@/components/DrainAlert'
import { Link } from '@/components/Link'
import { Button } from '@/components/ui/button'
import { api } from '@/lib/api'
import { HOUR_OPTIONS, SOURCES, useGlobalFilters } from '@/lib/filters'
import { setLang, useI18n, type TranslationKey } from '@/lib/i18n'
import { setQuery, useLocation } from '@/lib/router'
import { OfflineContext, StatusContext } from '@/lib/status'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

const NAV: ReadonlyArray<{ path: string; label: TranslationKey; short: TranslationKey; icon: LucideIcon }> = [
  { path: '/', label: 'nav.overview', short: 'nav.overviewShort', icon: Gauge },
  { path: '/desync', label: 'nav.desync', short: 'nav.desyncShort', icon: Crosshair },
  { path: '/weapons', label: 'nav.weapons', short: 'nav.weaponsShort', icon: Swords },
  { path: '/snapshots', label: 'nav.snapshots', short: 'nav.snapshotsShort', icon: GitCompareArrows },
]
const SETUP = { path: '/setup', label: 'nav.setup' as TranslationKey, short: 'nav.setupShort' as TranslationKey, icon: Settings }

const HOUR_LABELS: Record<number, string> = { 1: '1 h', 6: '6 h', 24: '24 h', 72: '3 d', 168: '7 d', 336: '14 d' }

/** Two blades crossing; the point of contact (the hit) in the accent. */
export function BrandMark({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 24 24" className={className} aria-hidden fill="none">
      {/* blades */}
      <path d="M6.5 17.5 L20 4" stroke="currentColor" strokeWidth="1.75" />
      <path d="M17.5 17.5 L4 4" stroke="currentColor" strokeWidth="1.75" />
      {/* cross-guards and grips */}
      <path d="M4.5 15.5 L8.5 19.5 M17.5 19.5 L21.5 15.5 M6.5 17.5 L3.5 20.5 M17.5 17.5 L20.5 20.5" stroke="currentColor" strokeWidth="1.75" />
      {/* the point of contact */}
      <rect x="10" y="9" width="4" height="4" transform="rotate(45 12 11)" fill="var(--color-ground)" />
      <rect x="10.75" y="9.75" width="2.5" height="2.5" transform="rotate(45 12 11)" fill="var(--color-accent)" />
    </svg>
  )
}

/** A text selector: the active option carries the 1px accent line on the row's rule. */
function TextTabs<T extends string | number>({
  label,
  options,
  value,
  render,
  onSelect,
}: {
  label: string
  options: readonly T[]
  value: T
  render: (option: T) => string
  onSelect: (option: T) => void
}) {
  return (
    <div role="group" aria-label={label} className="flex min-w-0 items-center gap-4 overflow-x-auto pb-px [scrollbar-width:none] [&::-webkit-scrollbar]:hidden">
      {options.map((option) => {
        const active = option === value
        return (
          <button
            key={String(option)}
            type="button"
            aria-pressed={active}
            onClick={() => onSelect(option)}
            className={cn(
              'relative h-9 shrink-0 text-[13px] whitespace-nowrap transition-colors',
              active ? 'text-ink' : 'text-muted hover:text-soft',
            )}
          >
            {render(option)}
            {active && <span aria-hidden className="absolute inset-x-0 -bottom-px h-px bg-accent" />}
          </button>
        )
      })}
    </div>
  )
}

/** Scope row shared by the data screens: source on the left, look-back on the right. */
export function ScopeBar({ extra }: { extra?: ReactNode }) {
  const { t } = useI18n()
  const { source, hours } = useGlobalFilters()
  return (
    <div className="flex flex-wrap items-end justify-between gap-x-8 border-b border-line">
      <TextTabs
        label={t('filter.source')}
        options={SOURCES}
        value={source}
        render={(option) => t(`source.${option}`)}
        onSelect={(option) => setQuery({ source: option === 'all' ? undefined : option })}
      />
      <div className="flex items-end gap-8">
        {extra}
        <TextTabs
          label={t('filter.hours')}
          options={HOUR_OPTIONS}
          value={hours}
          render={(option) => HOUR_LABELS[option] ?? `${option} h`}
          onSelect={(option) => setQuery({ hours: option === 24 ? undefined : String(option) })}
        />
      </div>
    </div>
  )
}

function RailLink({ path, label, short, icon: Icon, active }: (typeof NAV)[number] & { active: boolean }) {
  const { t } = useI18n()
  return (
    <Link
      to={path}
      aria-current={active ? 'page' : undefined}
      aria-label={t(label)}
      title={t(label)}
      className={cn(
        'relative flex flex-1 flex-col items-center justify-center gap-1 transition-colors md:h-11 md:flex-none',
        active ? 'text-ink' : 'text-muted hover:text-soft',
      )}
    >
      <Icon className="size-[18px]" strokeWidth={1.5} />
      <span className="text-[11px] leading-3 md:hidden">{t(short)}</span>
      {active && (
        <span
          aria-hidden
          className="absolute inset-x-3 top-0 h-px bg-accent md:inset-x-auto md:inset-y-2.5 md:top-auto md:right-[-1px] md:h-auto md:w-px"
        />
      )}
    </Link>
  )
}

export function Layout({ children }: { children: ReactNode }) {
  const { t, lang } = useI18n()
  const { pathname } = useLocation()
  const { data: status, error: statusError } = usePoll((signal) => api.status(signal), 5000, 'status')
  const active = [...NAV, SETUP].some((item) => item.path === pathname) ? pathname : '/'
  const [confirmStop, setConfirmStop] = useState(false)
  const [stopping, setStopping] = useState(false)
  const [stopped, setStopped] = useState(false)
  const stopRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!confirmStop) return
    const onPointerDown = (event: PointerEvent) => {
      if (stopRef.current && !stopRef.current.contains(event.target as Node)) {
        setConfirmStop(false)
      }
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setConfirmStop(false)
    }
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [confirmStop])

  const stopApp = async () => {
    setStopping(true)
    try {
      await api.shutdown()
    } catch {
      // Connection closing immediately is expected when shutting down.
    }
    setConfirmStop(false)
    setStopped(true)
  }

  if (stopped) {
    return (
      <div className="flex min-h-screen items-center justify-center px-6">
        <div className="flex max-w-sm flex-col items-center gap-3 rounded-md border bg-surface px-8 py-7 text-center">
          <BrandMark className="size-7 text-muted" />
          <h1 className="text-base font-semibold text-ink">{t('app.stoppedTitle')}</h1>
          <p className="text-[13px] text-muted">{t('app.stoppedDescription')}</p>
        </div>
      </div>
    )
  }

  return (
    <StatusContext.Provider value={status}>
      <OfflineContext.Provider value={Boolean(statusError)}>
      <div className="min-h-screen md:pl-14">
        <nav
          aria-label={t('nav.label')}
          className="fixed inset-x-0 bottom-0 z-20 flex h-16 border-t bg-ground md:inset-y-0 md:right-auto md:left-0 md:h-auto md:w-14 md:flex-col md:border-t-0 md:border-r md:pt-3 md:pb-3"
        >
          <Link to="/" aria-label={t('app.name')} title={t('app.name')} className="hidden h-12 items-center justify-center text-ink md:flex">
            <BrandMark className="size-[22px]" />
          </Link>
          <div className="contents md:mt-4 md:flex md:flex-col md:gap-1">
            {NAV.map((item) => (
              <RailLink key={item.path} {...item} active={active === item.path} />
            ))}
          </div>
          <div className="contents md:mt-auto md:flex md:flex-col md:gap-1">
            <RailLink {...SETUP} active={active === SETUP.path} />
            <button
              type="button"
              onClick={() => setLang(lang === 'en' ? 'pt-BR' : 'en')}
              aria-label={t('lang.label')}
              title={t('lang.label')}
              className="hidden h-10 items-center justify-center text-xs font-medium text-muted hover:text-ink md:flex"
            >
              {lang === 'en' ? 'EN' : 'PT'}
            </button>
            <div ref={stopRef} className="relative hidden md:flex md:justify-center">
              <button
                type="button"
                onClick={() => setConfirmStop((prev) => !prev)}
                aria-label={t('app.stop')}
                title={t('app.stop')}
                aria-expanded={confirmStop}
                className="flex h-10 w-full items-center justify-center text-muted transition-colors hover:text-pill-negative-ink"
              >
                <Power className="size-[16px]" strokeWidth={1.6} />
              </button>
              {confirmStop && (
                <div
                  role="dialog"
                  aria-label={t('app.stopConfirm')}
                  className="absolute bottom-1 left-12 z-50 flex w-52 flex-col gap-2.5 rounded-lg border border-control bg-raised p-3 shadow-[0_12px_32px_rgba(0,0,0,0.55)]"
                >
                  <p className="text-[13px] font-medium text-ink">{t('app.stopConfirm')}</p>
                  <div className="flex items-center gap-2">
                    <Button variant="danger" size="sm" disabled={stopping} onClick={() => void stopApp()}>
                      <Power />
                      {t('app.stopAction')}
                    </Button>
                    <Button variant="ghost" size="sm" disabled={stopping} onClick={() => setConfirmStop(false)}>
                      {t('app.cancel')}
                    </Button>
                  </div>
                </div>
              )}
            </div>
          </div>
        </nav>
        <main className="flex min-w-0 flex-col gap-6 px-4 pt-6 pb-24 md:px-8 md:pt-8 md:pb-12">
          <DrainAlert />
          {children}
        </main>
      </div>
      </OfflineContext.Provider>
    </StatusContext.Provider>
  )
}
