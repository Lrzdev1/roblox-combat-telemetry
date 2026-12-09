import { cn } from '@/lib/utils'

interface SwitchProps {
  checked: boolean
  onCheckedChange: (checked: boolean) => void
  label: string
  disabled?: boolean
}

/** On is white on dark (inverted), never the accent: the accent is only a selection line. */
export function Switch({ checked, onCheckedChange, label, disabled }: SwitchProps) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={checked}
      disabled={disabled}
      onClick={() => onCheckedChange(!checked)}
      className="inline-flex h-[34px] items-center gap-2.5 rounded-full text-[13px] text-soft hover:text-ink disabled:pointer-events-none disabled:opacity-50"
    >
      <span
        className={cn(
          'relative inline-block h-4 w-7 shrink-0 rounded-full border transition-colors',
          checked ? 'border-ink bg-ink' : 'border-control bg-raised',
        )}
      >
        <span
          className={cn(
            'absolute top-[1px] left-[1px] size-3 rounded-full transition-transform',
            checked ? 'translate-x-3 bg-surface' : 'bg-muted',
          )}
        />
      </span>
      {label}
    </button>
  )
}
