import { cva, type VariantProps } from 'class-variance-authority'
import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** Status pill: a hue on a dark tint of itself, never white on a saturated fill. */
const badgeVariants = cva(
  'inline-flex flex-none items-center gap-1.5 rounded-full px-2 font-sans text-xs leading-5 font-medium tracking-normal whitespace-nowrap',
  {
    variants: {
      variant: {
        neutral: 'bg-pill-neutral-bg text-pill-neutral-ink',
        accent: 'bg-pill-neutral-bg text-ink',
        danger: 'bg-pill-negative-bg text-pill-negative-ink',
        warning: 'bg-pill-warning-bg text-pill-warning-ink',
        success: 'bg-pill-positive-bg text-pill-positive-ink',
      },
    },
    defaultVariants: { variant: 'neutral' },
  },
)

export type BadgeProps = ComponentProps<'span'> & VariantProps<typeof badgeVariants>

export function Badge({ className, variant, ...props }: BadgeProps) {
  return <span className={cn(badgeVariants({ variant }), className)} {...props} />
}
