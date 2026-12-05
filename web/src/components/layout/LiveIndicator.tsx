import { useRealtime } from '@/lib/realtime'
import { Popover } from '@/components/ui'
import { cn, fmtRelative } from '@/lib/utils'

const label: Record<string, string> = {
  connected: 'Live',
  connecting: 'Connecting',
  reconnecting: 'Reconnecting',
  disconnected: 'Offline',
}

export function LiveIndicator() {
  const { status, recent, lastEventAt } = useRealtime()
  const fresh = lastEventAt !== null && recent.length > 0
  return (
    <Popover
      align="end"
      className="w-80"
      trigger={({ toggle }) => (
        <button
          type="button"
          onClick={toggle}
          className="inline-flex h-8 items-center gap-2 rounded-lg border border-border bg-surface px-2.5 text-xs font-medium text-muted transition-colors hover:text-fg"
          aria-label={`Realtime: ${label[status]}`}
        >
          <span className="relative flex size-2">
            {status === 'connected' && <span key={lastEventAt ?? 0} className="absolute inline-flex size-full animate-ping rounded-full bg-success opacity-60" style={{ animationIterationCount: fresh ? 2 : 0 }} />}
            <span className={cn('relative inline-flex size-2 rounded-full', status === 'connected' ? 'bg-success' : status === 'disconnected' ? 'bg-danger' : 'bg-warning')} />
          </span>
          {label[status]}
        </button>
      )}
    >
      {() => (
        <div className="p-1">
          <div className="px-2 pt-1 pb-2 text-xs text-muted">
            Realtime updates via SignalR · <span className="text-fg">{label[status]}</span>
          </div>
          {recent.length === 0 ? (
            <div className="px-2 pb-2 text-xs text-subtle">No events received yet. Indexing jobs, knowledge changes and agent activity appear here as they happen.</div>
          ) : (
            <ul className="max-h-72 space-y-0.5 overflow-y-auto">
              {recent.map((e, i) => (
                <li key={`${e.at}-${i}`} className="flex items-center justify-between gap-2 rounded-md px-2 py-1 text-xs hover:bg-surface-2">
                  <code className="font-mono text-[11.5px] text-fg">{e.type}</code>
                  <span className="text-subtle">{fmtRelative(e.at)}</span>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </Popover>
  )
}
