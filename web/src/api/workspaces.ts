import { api } from './client'
import type {
  AddMemberRequest, AuditEntryDto, CreateWorkspaceRequest, MemberDto, OverviewStatsDto, SystemOverviewDto,
  UpdateWorkspaceRequest, WorkspaceDto, WorkspaceRole,
} from './types'

const ws = (id: string) => `/workspaces/${id}`

export const workspacesApi = {
  list: () => api.get<WorkspaceDto[]>('/workspaces'),
  create: (body: CreateWorkspaceRequest) => api.post<WorkspaceDto>('/workspaces', body),
  update: (id: string, body: UpdateWorkspaceRequest) => api.put<WorkspaceDto>(ws(id), body),
  remove: (id: string) => api.del(ws(id)),

  members: (id: string) => api.get<MemberDto[]>(`${ws(id)}/members`),
  addMember: (id: string, body: AddMemberRequest) => api.post<MemberDto>(`${ws(id)}/members`, body),
  updateMember: (id: string, userId: string, role: WorkspaceRole) => api.put<void>(`${ws(id)}/members/${userId}`, { role }),
  removeMember: (id: string, userId: string) => api.del(`${ws(id)}/members/${userId}`),

  audit: (id: string, limit = 100) => api.get<AuditEntryDto[]>(`${ws(id)}/audit`, { limit }),

  stats: (id: string) => api.get<OverviewStatsDto>(`${ws(id)}/stats`),
  overview: (id: string) => api.get<SystemOverviewDto>(`${ws(id)}/overview`),
}
