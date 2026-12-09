import { Link } from '@/components/Link'
import { Notice } from '@/components/Feedback'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card } from '@/components/ui/card'
import { api } from '@/lib/api'
import { useI18n, type TranslationKey } from '@/lib/i18n'
import type { EventType } from '@/lib/types'
import { useAction } from '@/lib/useAction'

/** Quiet line under the title while demo data is loaded, with its one action. */
export function DemoNotice() {
  const { t } = useI18n()
  const { busy, error, run } = useAction()
  return (
    <span className="inline-flex flex-wrap items-center gap-2">
      <span className="size-1.5 rounded-full bg-warning" aria-hidden />
      <span>{t('demo.banner')}</span>
      <button type="button" disabled={busy} onClick={() => void run(api.removeDemo)} className="text-soft underline-offset-4 hover:text-ink hover:underline">
        {t('demo.remove')}
      </button>
      {error && <Notice tone="error">{error}</Notice>}
    </span>
  )
}

/** First run: the three ways to get data, where the data will appear. */
export function EmptyStart() {
  const { t } = useI18n()
  const { busy, error, run } = useAction()
  const ways: Array<{ title: TranslationKey; text: TranslationKey; action: 'demo' | 'setup' }> = [
    { title: 'empty.demoTitle', text: 'empty.demoText', action: 'demo' },
    { title: 'empty.studioTitle', text: 'empty.studioText', action: 'setup' },
    { title: 'empty.liveTitle', text: 'empty.liveText', action: 'setup' },
  ]
  return (
    <Card className="px-5 py-5">
      <h2 className="text-[15px] font-semibold">{t('empty.title')}</h2>
      <p className="mt-1 text-[13px] text-soft">{t('empty.description')}</p>
      <div className="mt-4 grid gap-6 md:grid-cols-3">
        {ways.map((way) => (
          <div key={way.title} className="flex flex-col items-start gap-2">
            <span className="text-[13px] font-semibold text-ink">{t(way.title)}</span>
            <span className="text-[13px] text-muted">{t(way.text)}</span>
            {way.action === 'demo' ? (
              <Button size="sm" variant="primary" disabled={busy} onClick={() => void run(() => api.loadDemo(24))}>
                {t('demo.load')}
              </Button>
            ) : (
              <Link to="/setup" className="text-[13px] text-soft underline-offset-4 hover:text-ink hover:underline">
                {t('empty.setupLink')}
              </Link>
            )}
          </div>
        ))}
      </div>
      {error && <div className="mt-3"><Notice tone="error">{error}</Notice></div>}
    </Card>
  )
}

const TYPE_VARIANT: Record<EventType, 'danger' | 'neutral' | 'warning' | 'success'> = {
  HIT_ATTEMPT: 'neutral',
  HIT_CONFIRMED: 'neutral',
  HIT_REJECTED: 'danger',
  PARRY_SUCCESS: 'success',
  PARRY_FAIL: 'warning',
}

/** One status mark per row: rejected is the only red. */
export function EventTypeBadge({ type }: { type: EventType }) {
  const { t } = useI18n()
  return <Badge variant={TYPE_VARIANT[type]}>{t(`event.${type}` as TranslationKey)}</Badge>
}
