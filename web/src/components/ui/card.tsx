import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** A panel: one tone darker than the ground, 1px edge, 6px radius, no shadow. */
export function Card({ className, ...props }: ComponentProps<'section'>) {
  return <section className={cn('rounded-md border bg-surface', className)} {...props} />
}

export function CardHeader({ className, ...props }: ComponentProps<'div'>) {
  return <div className={cn('flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 px-5 pt-4', className)} {...props} />
}

export function CardTitle({ className, ...props }: ComponentProps<'h2'>) {
  return <h2 className={cn('text-[15px] leading-6 font-semibold text-ink', className)} {...props} />
}

export function CardDescription({ className, ...props }: ComponentProps<'p'>) {
  return <p className={cn('text-[13px] text-muted', className)} {...props} />
}

export function CardContent({ className, ...props }: ComponentProps<'div'>) {
  return <div className={cn('px-5 pt-3 pb-5', className)} {...props} />
}
