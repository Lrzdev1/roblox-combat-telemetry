import { Check, ChevronDown } from 'lucide-react'
import { useEffect, useId, useRef, useState } from 'react'
import { cn } from '@/lib/utils'

export interface SelectOption {
  value: string
  label: string
}

export interface SelectProps {
  value: string
  onChange: (value: string) => void
  options: ReadonlyArray<SelectOption>
  ariaLabel?: string
  align?: 'left' | 'right'
  className?: string
  disabled?: boolean
}

/** Custom dark dropdown replacing the native OS popup; matches the pill inputs and raised surface tokens. */
export function Select({ value, onChange, options, ariaLabel, align = 'left', className, disabled }: SelectProps) {
  const [open, setOpen] = useState(false)
  const [highlighted, setHighlighted] = useState(-1)
  const rootRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const listboxId = useId()

  const selectedIndex = Math.max(
    0,
    options.findIndex((option) => option.value === value),
  )
  const selected = options[selectedIndex]

  useEffect(() => {
    if (!open) return
    const onPointerDown = (event: PointerEvent) => {
      if (rootRef.current && !rootRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }
    document.addEventListener('pointerdown', onPointerDown)
    return () => document.removeEventListener('pointerdown', onPointerDown)
  }, [open])

  const openMenu = (index = selectedIndex) => {
    if (disabled || options.length === 0) return
    setHighlighted(index)
    setOpen(true)
  }

  const pick = (next: string) => {
    onChange(next)
    setOpen(false)
    triggerRef.current?.focus()
  }

  const onKeyDown = (event: React.KeyboardEvent) => {
    if (disabled || options.length === 0) return
    if (!open) {
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp' || event.key === 'Enter' || event.key === ' ') {
        event.preventDefault()
        openMenu(selectedIndex)
      }
      return
    }

    switch (event.key) {
      case 'Escape':
        event.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
        break
      case 'ArrowDown':
        event.preventDefault()
        setHighlighted((prev) => (prev + 1) % options.length)
        break
      case 'ArrowUp':
        event.preventDefault()
        setHighlighted((prev) => (prev <= 0 ? options.length - 1 : prev - 1))
        break
      case 'Home':
        event.preventDefault()
        setHighlighted(0)
        break
      case 'End':
        event.preventDefault()
        setHighlighted(options.length - 1)
        break
      case 'Enter':
      case ' ':
        event.preventDefault()
        if (highlighted >= 0 && highlighted < options.length) {
          pick(options[highlighted].value)
        }
        break
      case 'Tab':
        setOpen(false)
        break
    }
  }

  return (
    <div ref={rootRef} className="relative inline-block" onKeyDown={onKeyDown}>
      <button
        ref={triggerRef}
        type="button"
        role="combobox"
        aria-label={ariaLabel}
        aria-expanded={open}
        aria-haspopup="listbox"
        aria-controls={open ? listboxId : undefined}
        disabled={disabled}
        onClick={(event) => {
          event.stopPropagation()
          if (open) setOpen(false)
          else openMenu(selectedIndex)
        }}
        className={cn(
          'inline-flex h-[34px] min-w-[128px] items-center justify-between gap-2.5 rounded-full border border-control bg-surface px-3.5 text-[13px] text-ink outline-none transition-colors hover:border-muted hover:bg-raised/40 focus-visible:border-accent disabled:pointer-events-none disabled:opacity-50',
          open && 'border-muted bg-raised/60',
          className,
        )}
      >
        <span className="truncate">{selected?.label ?? ''}</span>
        <ChevronDown
          className={cn('size-3.5 shrink-0 text-muted transition-transform duration-150', open && 'rotate-180 text-ink')}
          aria-hidden
        />
      </button>

      {open && (
        <ul
          id={listboxId}
          role="listbox"
          className={cn(
            'absolute top-full z-50 mt-1.5 max-h-64 min-w-full w-max max-w-[260px] overflow-y-auto rounded-lg border border-control bg-raised p-1 shadow-[0_12px_32px_rgba(0,0,0,0.55)]',
            align === 'right' ? 'right-0' : 'left-0',
          )}
        >
          {options.map((option, index) => {
            const isSelected = option.value === value
            const isActive = index === highlighted
            return (
              <li key={option.value} role="option" aria-selected={isSelected}>
                <button
                  type="button"
                  onMouseEnter={() => setHighlighted(index)}
                  onClick={(event) => {
                    event.stopPropagation()
                    pick(option.value)
                  }}
                  className={cn(
                    'flex w-full items-center justify-between gap-3 rounded-md px-2.5 py-1.5 text-left text-[13px] transition-colors',
                    isActive ? 'bg-ground text-ink' : isSelected ? 'text-ink' : 'text-soft',
                    isSelected && 'font-medium',
                  )}
                >
                  <span className="truncate">{option.label}</span>
                  <Check className={cn('size-3.5 shrink-0', isSelected ? 'text-ink opacity-100' : 'opacity-0')} aria-hidden />
                </button>
              </li>
            )
          })}
        </ul>
      )}
    </div>
  )
}
