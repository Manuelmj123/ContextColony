import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { authApi } from '@/api/auth'
import { workspacesApi } from '@/api/workspaces'
import { qk } from '@/api/keys'
import type { MeDto, WorkspaceDto, WorkspaceRole } from '@/api/types'

const WS_KEY = 'cc.workspace'

export function useMe() {
  return useQuery({ queryKey: qk.me, queryFn: authApi.me, staleTime: 60_000, retry: false })
}

const roleRank: Record<WorkspaceRole, number> = { Viewer: 0, Contributor: 1, Maintainer: 2, Admin: 3 }

export interface Permissions {
  contribute: boolean
  review: boolean
  admin: boolean
  /** System-wide admin (settings, credentials, users). */
  systemAdmin: boolean
}

interface WorkspaceCtx {
  me: MeDto
  workspaceId: string
  workspace: WorkspaceDto | undefined
  workspaces: WorkspaceDto[]
  role: WorkspaceRole
  can: Permissions
  setWorkspaceId: (id: string) => void
}

const Ctx = createContext<WorkspaceCtx | null>(null)

function readStoredWorkspace(): string | null {
  try {
    return localStorage.getItem(WS_KEY)
  } catch {
    return null
  }
}

export function WorkspaceProvider({ me, children, fallback }: { me: MeDto; children: ReactNode; fallback: ReactNode }) {
  const qc = useQueryClient()
  const { data: workspaces } = useQuery({ queryKey: qk.workspaces, queryFn: workspacesApi.list, staleTime: 30_000 })
  const [selected, setSelected] = useState<string | null>(readStoredWorkspace)

  const list: WorkspaceDto[] = useMemo(() => workspaces ?? [], [workspaces])
  const known = list.length ? list.map((w) => w.id) : me.workspaces.map((w) => w.id)
  const workspaceId = selected && known.includes(selected) ? selected : known[0]

  const setWorkspaceId = useCallback(
    (id: string) => {
      setSelected(id)
      try {
        localStorage.setItem(WS_KEY, id)
      } catch {
        /* ignore */
      }
      void qc.invalidateQueries({ queryKey: ['ws', id] })
    },
    [qc],
  )

  const value = useMemo<WorkspaceCtx | null>(() => {
    if (!workspaceId) return null
    const workspace = list.find((w) => w.id === workspaceId)
    const role: WorkspaceRole = workspace?.role ?? me.workspaces.find((w) => w.id === workspaceId)?.role ?? 'Viewer'
    const rank = me.user.isAdmin ? 3 : roleRank[role] ?? 0
    return {
      me,
      workspaceId,
      workspace,
      workspaces: list,
      role,
      can: { contribute: rank >= 1, review: rank >= 2, admin: rank >= 3, systemAdmin: me.user.isAdmin },
      setWorkspaceId,
    }
  }, [workspaceId, list, me, setWorkspaceId])

  if (!value) return <>{fallback}</>
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>
}

export function useWorkspace() {
  const v = useContext(Ctx)
  if (!v) throw new Error('useWorkspace must be used within WorkspaceProvider')
  return v
}

/** Shortcut for the current workspace id. */
export function useWs() {
  return useWorkspace().workspaceId
}
