import { createContext, useCallback, useContext, useMemo, useRef, useState, type ReactNode } from 'react'
import { AlertCircle, CheckCircle2, Info, X } from 'lucide-react'
import { cn } from '@/lib/utils'

export type ToastVariant = 'success' | 'error' | 'info'
export interface ToastInput {
  title: ReactNode
  description?: ReactNode
  variant?: ToastVariant
  durationMs?: number
}
interface ToastItem extends ToastInput {
  id: number
}

interface ToastCtx {
  toast: (t: ToastInput) => void
}

const Ctx = createContext<ToastCtx | null>(null)

export function ToastProvider({ children }: { children: ReactNode }) {
  const [items, setItems] = useState<ToastItem[]>([])
  const seq = useRef(0)

  const dismiss = useCallback((id: number) => setItems((xs) => xs.filter((x) => x.id !== id)), [])

  const toast = useCallback(
    (t: ToastInput) => {
      const id = ++seq.current
      setItems((xs) => [...xs.slice(-4), { ...t, id }])
      const ms = t.durationMs ?? (t.variant === 'error' ? 7000 : 4000)
      window.setTimeout(() => dismiss(id), ms)
    },
    [dismiss],
  )

  const value = useMemo(() => ({ toast }), [toast])

  return (
    <Ctx.Provider value={value}>
      {children}
      <div className="pointer-events-none fixed right-4 bottom-4 z-[100] flex w-[360px] max-w-[calc(100vw-2rem)] flex-col gap-2" aria-live="polite" role="status">
        {items.map((t) => (
          <div key={t.id} className="pointer-events-auto flex animate-pop-in items-start gap-2.5 rounded-xl border border-border bg-surface p-3 shadow-pop">
            {t.variant === 'error' ? (
              <AlertCircle className="mt-0.5 size-4 shrink-0 text-danger" />
            ) : t.variant === 'success' ? (
              <CheckCircle2 className="mt-0.5 size-4 shrink-0 text-success" />
            ) : (
              <Info className="mt-0.5 size-4 shrink-0 text-info" />
            )}
            <div className="min-w-0 flex-1">
              <div className="text-[13px] font-medium text-fg">{t.title}</div>
              {t.description && <div className={cn('mt-0.5 text-xs break-words text-muted')}>{t.description}</div>}
            </div>
            <button type="button" className="rounded p-0.5 text-subtle hover:text-fg" onClick={() => dismiss(t.id)} aria-label="Dismiss">
              <X className="size-3.5" />
            </button>
          </div>
        ))}
      </div>
    </Ctx.Provider>
  )
}

export function useToast() {
  const v = useContext(Ctx)
  if (!v) throw new Error('useToast must be used within ToastProvider')
  return v
}
