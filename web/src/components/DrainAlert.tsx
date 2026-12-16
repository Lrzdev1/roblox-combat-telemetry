import { AlertTriangle, KeyRound } from 'lucide-react'
import { useContext, useEffect, useState } from 'react'
import { Link } from '@/components/Link'
import { Button } from '@/components/ui/button'
import { api } from '@/lib/api'
import { useI18n } from '@/lib/i18n'
import { useLocation } from '@/lib/router'
import { OfflineContext, StatusContext } from '@/lib/status'
import { cn } from '@/lib/utils'

/** Transient trouble only becomes a banner once it has lasted this long; the drainer retries on its own. */
const STALLED_AFTER_MS = 3 * 60_000

/**
 * Global banner for a drainer that cannot reach Roblox. A rejected API key (401/403, which includes Roblox's
 * 60-day inactivity expiry) always shows; throttling or network trouble shows only when it persists.
 */
export function DrainAlert() {
  return (
    <>
      <ActiveProfileAlert />
      <OtherProfilesAlert />
    </>
  )
}

function ActiveProfileAlert() {
  const { t } = useI18n()
  const { pathname } = useLocation()
  const status = useContext(StatusContext)
  const offline = useContext(OfflineContext)
  const drainer = status?.drainer
  const failing = Boolean(status?.configured && !offline && drainer && (drainer.state === 'error' || drainer.state === 'backoff'))
  const kind = failing ? (drainer?.errorKind ?? 'unexpected') : null
  const [failingSince, setFailingSince] = useState<number | null>(null)

  useEffect(() => {
    setFailingSince((current) => (kind === null ? null : (current ?? Date.now())))
  }, [kind])

  if (!kind || !drainer) return null
  const error = drainer.lastError ?? ''

  if (kind === 'auth') {
    return (
      <Banner tone="negative" icon={<KeyRound className="mt-0.5 size-4 shrink-0" strokeWidth={1.6} />} title={t('alert.auth.title')}>
        <p>{t('alert.auth.body')}</p>
        {error && <p className="text-muted">{t('alert.auth.detail', { error })}</p>}
        {pathname !== '/setup' && (
          <Link to="/setup" className="w-fit font-medium text-ink underline underline-offset-4 hover:text-soft">
            {t('alert.auth.action')}
          </Link>
        )}
      </Banner>
    )
  }

  if (failingSince === null || Date.now() - failingSince < STALLED_AFTER_MS) return null
  return (
    <Banner tone="warning" icon={<AlertTriangle className="mt-0.5 size-4 shrink-0" strokeWidth={1.6} />} title={t('alert.stalled.title')}>
      <p>{t('alert.stalled.body', { error: error || '-' })}</p>
    </Banner>
  )
}

function Banner({ tone, icon, title, children }: { tone: 'negative' | 'warning'; icon: React.ReactNode; title: string; children: React.ReactNode }) {
  return (
    <div
      role="alert"
      className={cn(
        'flex gap-3 rounded-md border px-4 py-3 text-[13px] leading-5',
        tone === 'negative'
          ? 'border-negative/40 bg-pill-negative-bg text-pill-negative-ink'
          : 'border-warning/40 bg-pill-warning-bg text-pill-warning-ink',
      )}
    >
      {icon}
      <div className="flex min-w-0 flex-col gap-1.5">
        <p className="font-semibold">{title}</p>
        {children}
      </div>
    </div>
  )
}

/** A profile that is not on screen has no page of its own to show its failure, so it is named here. */
function OtherProfilesAlert() {
  const { t } = useI18n()
  const issues = useContext(StatusContext)?.profileIssues ?? []
  const [switching, setSwitching] = useState(false)
  if (issues.length === 0) return null

  const open = async (id: string) => {
    setSwitching(true)
    try {
      await api.activateProfile(id)
      window.location.assign('/setup')
    } catch {
      setSwitching(false)
    }
  }

  return (
    <Banner tone="negative" icon={<KeyRound className="mt-0.5 size-4 shrink-0" strokeWidth={1.6} />} title={t('alert.profiles.title')}>
      <p>{t('alert.profiles.body', { names: issues.map((issue) => issue.name).join(', ') })}</p>
      <div className="flex flex-wrap gap-2">
        {issues.map((issue) => (
          <Button key={issue.id} size="sm" disabled={switching} onClick={() => void open(issue.id)}>
            {t('alert.profiles.action', { name: issue.name })}
          </Button>
        ))}
      </div>
    </Banner>
  )
}
