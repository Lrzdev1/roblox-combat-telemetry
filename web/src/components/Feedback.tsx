import { RefreshCw } from 'lucide-react'
import type { ReactNode } from 'react'
import { Button } from '@/components/ui/button'
import { useI18n } from '@/lib/i18n'
import { invalidateData } from '@/lib/usePoll'
import { cn } from '@/lib/utils'

interface PageHeaderProps {
  title: string
  /** The screen's finding, in one sentence about the data. */
  subtitle?: ReactNode
  /** A status pill beside the title (health, demo). */
  pill?: ReactNode
  /** Right side of the title row: real actions only. */
  actions?: ReactNode
  /** The selector row under the title, on a full-width 1px rule. */
  controls?: ReactNode
  /** Quiet line under the subtitle (data source, demo notice). */
  meta?: ReactNode
}

export function PageHeader({ title, subtitle, pill, actions, controls, meta }: PageHeaderProps) {
  return (
    <header className="flex flex-col gap-5">
      <div className="flex flex-wrap items-start justify-between gap-x-6 gap-y-3">
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-3">
            <h1 className="text-[24px] leading-8 font-bold tracking-[-0.015em] md:text-[26px]">{title}</h1>
            {pill}
          </div>
          {subtitle && <p className="mt-1.5 max-w-[88ch] text-sm leading-[22px] text-soft">{subtitle}</p>}
          {meta && <div className="mt-1 flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted">{meta}</div>}
        </div>
        {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
      </div>
      {controls}
    </header>
  )
}

/** Section heading outside the panels: 20/400 in the muted grey. */
export function SectionTitle({ children, className }: { children: ReactNode; className?: string }) {
  return <h2 className={cn('text-xl leading-7 font-normal text-muted', className)}>{children}</h2>
}

/** Loading keeps the block's frame: flat bars at the size the content will take. */
export function Loading({ rows = 3, className }: { rows?: number; className?: string }) {
  const { t } = useI18n()
  return (
    <div role="status" aria-label={t('common.loading')} className={cn('flex flex-col gap-3 py-2', className)}>
      {Array.from({ length: rows }, (_, index) => (
        <span key={index} className="h-4 rounded-sm bg-raised" style={{ width: `${92 - index * 17}%` }} />
      ))}
    </div>
  )
}

/** Errors stay inside the block that failed: one sentence and a retry. */
export function ErrorState({ error }: { error: Error }) {
  const { t } = useI18n()
  return (
    <div role="alert" className="flex flex-wrap items-center gap-x-3 gap-y-1 py-2 text-[13px]">
      <span className="size-1.5 rounded-full bg-negative" aria-hidden />
      <span className="text-soft">{t('common.error')}</span>
      <span className="fig min-w-0 truncate text-xs text-muted">{error.message}</span>
      <Button size="sm" variant="ghost" onClick={invalidateData}>
        <RefreshCw />
        {t('common.retry')}
      </Button>
    </div>
  )
}

export function Notice({ tone, children }: { tone: 'success' | 'error'; children: ReactNode }) {
  return (
    <p role={tone === 'error' ? 'alert' : 'status'} className="flex items-start gap-2 text-[13px] text-soft">
      <span
        aria-hidden
        className={cn('mt-[7px] size-1.5 shrink-0 rounded-full', tone === 'success' ? 'bg-positive' : 'bg-negative')}
      />
      <span className="min-w-0 break-words">{children}</span>
    </p>
  )
}

/** An empty block keeps its frame and says so in one sentence. */
export function Empty({ children }: { children: ReactNode }) {
  return <p className="rounded-md border border-dashed border-control px-4 py-3 text-[13px] text-muted">{children}</p>
}
