import { useId, useState, type ReactNode } from 'react'
import { cn } from '@/lib/utils'

/** Lightweight CSS-positioned tooltip; shows on hover and keyboard focus. */
export function Tooltip({ content, children, side = 'top', className }: { content: ReactNode; children: ReactNode; side?: 'top' | 'bottom' | 'right'; className?: string }) {
  const [open, setOpen] = useState(false)
  const id = useId()
  if (!content) return <>{children}</>
  return (
    <span
      className={cn('relative inline-flex', className)}
      onMouseEnter={() => setOpen(true)}
      onMouseLeave={() => setOpen(false)}
      onFocus={() => setOpen(true)}
      onBlur={() => setOpen(false)}
      aria-describedby={open ? id : undefined}
    >
      {children}
      {open && (
        <span
          role="tooltip"
          id={id}
          className={cn(
            'pointer-events-none absolute z-50 w-max max-w-72 animate-fade-in rounded-md bg-fg px-2 py-1 text-[11.5px] leading-snug font-medium text-bg shadow-pop',
            side === 'top' && 'bottom-full left-1/2 mb-1.5 -translate-x-1/2',
            side === 'bottom' && 'top-full left-1/2 mt-1.5 -translate-x-1/2',
            side === 'right' && 'top-1/2 left-full ml-2 -translate-y-1/2',
          )}
        >
          {content}
        </span>
      )}
    </span>
  )
}
