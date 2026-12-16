import { useContext, useState } from 'react'
import { api } from '@/lib/api'
import { useI18n } from '@/lib/i18n'
import { StatusContext } from '@/lib/status'
import { usePoll } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

/** Switches between profiles; only shown once there is more than one. */
export function ProfileBar() {
  const { t } = useI18n()
  const status = useContext(StatusContext)
  const many = (status?.profile?.count ?? 1) > 1
  const { data } = usePoll((signal) => (many ? api.profiles(signal) : Promise.resolve(undefined)), 15000, `profiles:${many}`)
  const [switching, setSwitching] = useState(false)

  if (!many || !data) return null

  const view = async (id: string) => {
    setSwitching(true)
    try {
      await api.activateProfile(id)
      window.location.reload()
    } catch {
      setSwitching(false)
    }
  }

  return (
    <div role="group" aria-label={t('profile.label')} className="flex min-w-0 items-center gap-4 border-b border-line">
      <span className="shrink-0 text-xs text-muted">{t('profile.label')}</span>
      <div className="flex min-w-0 items-center gap-4 overflow-x-auto pb-px [scrollbar-width:none] [&::-webkit-scrollbar]:hidden">
        {data.items.map((profile) => (
          <button
            key={profile.id}
            type="button"
            aria-pressed={profile.active}
            disabled={switching}
            onClick={() => !profile.active && void view(profile.id)}
            className={cn(
              'relative flex h-9 shrink-0 items-center gap-1.5 text-[13px] whitespace-nowrap transition-colors',
              profile.active ? 'text-ink' : 'text-muted hover:text-soft',
            )}
          >
            {profile.name}
            {profile.errorKind === 'auth' && (
              <span aria-label={t('profile.issue')} title={t('profile.issue')} className="size-1.5 rounded-full bg-negative" />
            )}
            {profile.active && <span aria-hidden className="absolute inset-x-0 -bottom-px h-px bg-accent" />}
          </button>
        ))}
      </div>
      {switching && <span className="shrink-0 text-xs text-muted">{t('profile.switching')}</span>}
    </div>
  )
}
