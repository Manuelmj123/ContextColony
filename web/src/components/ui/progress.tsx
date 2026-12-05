import { cn } from '@/lib/utils'

export function Progress({ value, className, tone = 'accent', indeterminate }: { value: number; className?: string; tone?: 'accent' | 'success' | 'warning' | 'danger'; indeterminate?: boolean }) {
  const pct = Math.max(0, Math.min(100, value))
  const color = { accent: 'bg-accent', success: 'bg-success', warning: 'bg-warning', danger: 'bg-danger' }[tone]
  return (
    <div className={cn('h-1.5 w-full overflow-hidden rounded-full bg-surface-3', className)} role="progressbar" aria-valuenow={Math.round(pct)} aria-valuemin={0} aria-valuemax={100}>
      <div className={cn('h-full rounded-full transition-[width] duration-500 ease-out', color, indeterminate && 'animate-shimmer')} style={{ width: `${indeterminate ? 100 : pct}%` }} />
    </div>
  )
}

/** Confidence / ratio meter 0..1 with segmented look. */
export function Meter({ value, className, label }: { value: number; className?: string; label?: string }) {
  const pct = Math.max(0, Math.min(1, value || 0))
  const tone = pct >= 0.75 ? 'bg-success' : pct >= 0.5 ? 'bg-warning' : 'bg-danger'
  return (
    <div className={cn('flex items-center gap-1.5', className)} title={label ?? `${Math.round(pct * 100)}%`}>
      <div className="h-1.5 w-14 overflow-hidden rounded-full bg-surface-3">
        <div className={cn('h-full rounded-full', tone)} style={{ width: `${pct * 100}%` }} />
      </div>
      <span className="font-mono text-[11px] text-muted tabular-nums">{Math.round(pct * 100)}%</span>
    </div>
  )
}
