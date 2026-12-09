import type { ComponentProps } from 'react'
import { withGlobalFilters } from '@/lib/filters'
import { navigate, useLocation } from '@/lib/router'

type LinkProps = Omit<ComponentProps<'a'>, 'href'> & { to: string }

/** In-app link: pushes history and keeps the global filters. */
export function Link({ to, onClick, ...props }: LinkProps) {
  const { params } = useLocation()
  const href = withGlobalFilters(to, params)
  return (
    <a
      href={href}
      onClick={(event) => {
        onClick?.(event)
        if (event.defaultPrevented || event.button !== 0) return
        if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return
        event.preventDefault()
        navigate(href)
      }}
      {...props}
    />
  )
}
