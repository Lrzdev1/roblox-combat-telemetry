import { AlertTriangle, Check, Copy } from 'lucide-react'
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { Button, type ButtonProps } from '@/components/ui/button'
import { copyText } from '@/lib/clipboard'
import { useI18n } from '@/lib/i18n'

type CopyButtonProps = Omit<ButtonProps, 'onClick' | 'children'> & {
  getText: () => string | Promise<string>
  label?: string
  icon?: ReactNode
}

export function CopyButton({ getText, label, icon, ...props }: CopyButtonProps) {
  const { t } = useI18n()
  const [state, setState] = useState<'ready' | 'copied' | 'failed'>('ready')
  const timer = useRef<number | undefined>(undefined)

  useEffect(() => () => window.clearTimeout(timer.current), [])

  const copy = async () => {
    let ok = false
    try {
      ok = await copyText(await getText())
    } catch {
      ok = false
    }
    setState(ok ? 'copied' : 'failed')
    window.clearTimeout(timer.current)
    timer.current = window.setTimeout(() => setState('ready'), 2000)
  }

  return (
    <Button {...props} onClick={() => void copy()}>
      {state === 'copied' ? (
        <Check className="text-positive" />
      ) : state === 'failed' ? (
        <AlertTriangle className="text-negative" />
      ) : (
        (icon ?? <Copy />)
      )}
      <span aria-live="polite">
        {state === 'copied' ? t('common.copied') : state === 'failed' ? t('common.copyFailed') : (label ?? t('common.copy'))}
      </span>
    </Button>
  )
}
