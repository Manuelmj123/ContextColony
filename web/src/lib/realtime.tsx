import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { useQueryClient, type QueryClient } from '@tanstack/react-query'
import type { ColonyEvent, JobDto } from '@/api/types'
import type { WsArea } from '@/api/keys'

export type RealtimeStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected'

interface RealtimeCtx {
  status: RealtimeStatus
  lastEventAt: number | null
  recent: ColonyEvent[]
}

const Ctx = createContext<RealtimeCtx>({ status: 'disconnected', lastEventAt: null, recent: [] })

/** Which query areas each event type makes stale. */
const INVALIDATIONS: Record<string, WsArea[]> = {
  'job.updated': ['jobs', 'repositories', 'repository', 'stats'],
  'repository.updated': ['repositories', 'repository', 'stats', 'graph', 'relationships', 'overview'],
  'knowledge.changed': ['knowledge', 'learning', 'stats', 'overview'],
  'conflict.changed': ['conflicts', 'learning', 'knowledge', 'stats'],
  'agent.activity': ['agents', 'agent-activity', 'tool-usage', 'stats'],
  'stats.changed': ['stats', 'learning'],
}

function isJob(p: unknown): p is JobDto {
  return !!p && typeof p === 'object' && 'id' in p && 'status' in p && 'kind' in p && 'progress' in p
}

/** Patch job rows in cached job lists immediately (smooth progress bars) before refetch. */
function patchJob(qc: QueryClient, ws: string, job: JobDto) {
  qc.setQueriesData<JobDto[]>({ queryKey: ['ws', ws, 'jobs'] }, (old) =>
    Array.isArray(old) ? (old.some((j) => j.id === job.id) ? old.map((j) => (j.id === job.id ? { ...j, ...job } : j)) : old) : old,
  )
}

export function RealtimeProvider({ workspaceId, children }: { workspaceId: string; children: ReactNode }) {
  const qc = useQueryClient()
  const [status, setStatus] = useState<RealtimeStatus>('connecting')
  const [lastEventAt, setLastEventAt] = useState<number | null>(null)
  const [recent, setRecent] = useState<ColonyEvent[]>([])
  const connRef = useRef<HubConnection | null>(null)
  const wsRef = useRef(workspaceId)
  const pending = useRef(new Set<WsArea>())
  const timer = useRef<number | null>(null)

  // Connection lifecycle (one connection per mounted shell).
  useEffect(() => {
    const conn = new HubConnectionBuilder()
      .withUrl('/hubs/events', { withCredentials: true })
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (ctx) => Math.min(30_000, 1000 * 2 ** Math.min(ctx.previousRetryCount, 5)) })
      .configureLogging(LogLevel.None) // connection state is surfaced in the UI (LiveIndicator)
      .build()
    connRef.current = conn

    const flush = () => {
      timer.current = null
      const ws = wsRef.current
      const areas = [...pending.current]
      pending.current.clear()
      for (const a of areas) void qc.invalidateQueries({ queryKey: ['ws', ws, a] })
    }

    conn.on('event', (evt: ColonyEvent) => {
      if (evt.workspaceId && evt.workspaceId !== wsRef.current) return
      setLastEventAt(Date.now())
      setRecent((r) => [evt, ...r].slice(0, 30))
      if (evt.type === 'job.updated' && isJob(evt.payload)) patchJob(qc, wsRef.current, evt.payload)
      for (const a of INVALIDATIONS[evt.type] ?? ['stats']) pending.current.add(a)
      // Coalesce bursts (job progress) into one refetch per area.
      if (timer.current === null) timer.current = window.setTimeout(flush, 600)
    })

    const join = () => conn.invoke('JoinWorkspace', wsRef.current).catch(() => undefined)
    conn.onreconnecting(() => setStatus('reconnecting'))
    conn.onreconnected(() => {
      setStatus('connected')
      void join()
      // We may have missed events while offline.
      void qc.invalidateQueries({ queryKey: ['ws', wsRef.current] })
    })
    conn.onclose(() => setStatus('disconnected'))

    let cancelled = false
    let retry: number | null = null
    const start = async (attempt = 0) => {
      if (cancelled) return
      setStatus(attempt === 0 ? 'connecting' : 'reconnecting')
      try {
        await conn.start()
        if (cancelled) {
          void conn.stop()
          return
        }
        setStatus('connected')
        await join()
      } catch {
        if (cancelled) return
        setStatus('disconnected')
        retry = window.setTimeout(() => void start(attempt + 1), Math.min(30_000, 2000 * 2 ** Math.min(attempt, 4)))
      }
    }
    void start()

    return () => {
      cancelled = true
      if (retry) window.clearTimeout(retry)
      if (timer.current) window.clearTimeout(timer.current)
      connRef.current = null
      void conn.stop()
    }
  }, [qc])

  // Workspace switches: join the new group.
  useEffect(() => {
    const previous = wsRef.current
    wsRef.current = workspaceId
    const conn = connRef.current
    if (conn && conn.state === HubConnectionState.Connected && previous !== workspaceId) {
      void conn.invoke('LeaveWorkspace', previous).catch(() => undefined)
      void conn.invoke('JoinWorkspace', workspaceId).catch(() => undefined)
    }
  }, [workspaceId])

  const value = useMemo(() => ({ status, lastEventAt, recent }), [status, lastEventAt, recent])
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>
}

export function useRealtime() {
  return useContext(Ctx)
}
