import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

export function Input({ className, ...props }: ComponentProps<'input'>) {
  return (
    <input
      className={cn(
        'h-[34px] w-full rounded-full border border-control bg-surface px-3.5 text-[13px] text-ink outline-none placeholder:text-muted focus-visible:border-accent disabled:text-muted',
        className,
      )}
      {...props}
    />
  )
}
