import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** Rules and alignment: grey sentence-case headers, no band, no zebra, 42px rows. */
export function Table({ className, ...props }: ComponentProps<'table'>) {
  return (
    <div className="w-full overflow-x-auto">
      <table className={cn('w-full border-collapse text-[13px]', className)} {...props} />
    </div>
  )
}

export function TableHeader(props: ComponentProps<'thead'>) {
  return <thead {...props} />
}

export function TableBody(props: ComponentProps<'tbody'>) {
  return <tbody {...props} />
}

export function TableRow({ className, ...props }: ComponentProps<'tr'>) {
  return <tr className={cn('border-t border-rule transition-colors hover:bg-raised/60', className)} {...props} />
}

export function TableHead({ className, ...props }: ComponentProps<'th'>) {
  return (
    <th
      className={cn('h-[38px] px-3 text-left align-middle text-xs font-normal whitespace-nowrap text-muted first:pl-5 last:pr-5', className)}
      {...props}
    />
  )
}

export function TableCell({ className, ...props }: ComponentProps<'td'>) {
  return <td className={cn('h-[42px] px-3 align-middle whitespace-nowrap first:pl-5 last:pr-5', className)} {...props} />
}
