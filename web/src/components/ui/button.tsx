import { cva, type VariantProps } from 'class-variance-authority'
import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** Pill controls. One inverted primary per screen; the rest are outlined or plain text. */
export const buttonVariants = cva(
  'inline-flex items-center justify-center gap-2 rounded-full border font-medium whitespace-nowrap transition-colors disabled:pointer-events-none disabled:text-muted disabled:border-line [&_svg]:size-3.5 [&_svg]:shrink-0',
  {
    variants: {
      variant: {
        primary: 'border-ink bg-ink text-surface hover:bg-soft hover:border-soft',
        secondary: 'border-control bg-transparent text-ink hover:border-muted hover:bg-raised',
        ghost: 'border-transparent text-soft hover:text-ink hover:bg-raised',
        danger: 'border-negative/40 bg-transparent text-pill-negative-ink hover:bg-pill-negative-bg',
      },
      size: {
        sm: 'h-7 px-3 text-xs',
        md: 'h-[34px] px-4 text-[13px]',
      },
    },
    defaultVariants: { variant: 'secondary', size: 'md' },
  },
)

export type ButtonProps = ComponentProps<'button'> & VariantProps<typeof buttonVariants>

export function Button({ className, variant, size, type = 'button', ...props }: ButtonProps) {
  return <button type={type} className={cn(buttonVariants({ variant, size }), className)} {...props} />
}
