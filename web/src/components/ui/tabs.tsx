import { useRef, type KeyboardEvent, type ReactNode } from 'react'
import { cn } from '@/lib/utils'

export interface TabItem<T extends string> {
  value: T
  label: ReactNode
  icon?: ReactNode
  count?: number
}

/** Accessible tab list (arrow-key navigation). The caller renders the active panel. */
export function Tabs<T extends string>({
  items, value, onChange, className, variant = 'underline',
}: { items: TabItem<T>[]; value: T; onChange: (v: T) => void; className?: string; variant?: 'underline' | 'pill' }) {
  const refs = useRef<(HTMLButtonElement | null)[]>([])
  const onKey = (e: KeyboardEvent, i: number) => {
    let next = -1
    if (e.key === 'ArrowRight') next = (i + 1) % items.length
    if (e.key === 'ArrowLeft') next = (i - 1 + items.length) % items.length
    if (e.key === 'Home') next = 0
    if (e.key === 'End') next = items.length - 1
    if (next >= 0) {
      e.preventDefault()
      refs.current[next]?.focus()
      onChange(items[next].value)
    }
  }
  return (
    <div
      role="tablist"
      className={cn(
        'flex items-center overflow-x-auto overflow-y-hidden',
        variant === 'underline' ? 'gap-1 border-b border-border' : 'gap-1 rounded-lg bg-surface-2 p-0.5',
        className,
      )}
    >
      {items.map((t, i) => {
        const active = t.value === value
        return (
          <button
            key={t.value}
            ref={(el) => { refs.current[i] = el }}
            role="tab"
            type="button"
            aria-selected={active}
            tabIndex={active ? 0 : -1}
            onClick={() => onChange(t.value)}
            onKeyDown={(e) => onKey(e, i)}
            className={cn(
              'inline-flex shrink-0 items-center gap-1.5 text-[13px] font-medium whitespace-nowrap transition-colors',
              variant === 'underline'
                ? cn('-mb-px border-b-2 px-2.5 py-2', active ? 'border-accent text-fg' : 'border-transparent text-muted hover:text-fg')
                : cn('rounded-md px-2.5 py-1', active ? 'bg-surface text-fg shadow-card' : 'text-muted hover:text-fg'),
            )}
          >
            {t.icon}
            {t.label}
            {t.count !== undefined && (
              <span className="rounded bg-surface-3 px-1 text-[10.5px] text-muted tabular-nums">{t.count}</span>
            )}
          </button>
        )
      })}
    </div>
  )
}
