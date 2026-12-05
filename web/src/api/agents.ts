import { api } from './client'
import type {
  AgentDto, AgentSetupDto, CreateAgentRequest, CreateAgentResult, ToolInvocationDto, ToolUsageDto, UpdateAgentRequest,
} from './types'

const base = (ws: string) => `/workspaces/${ws}/agents`

export const agentsApi = {
  list: (ws: string) => api.get<AgentDto[]>(base(ws)),
  create: (ws: string, body: CreateAgentRequest) => api.post<CreateAgentResult>(base(ws), body),
  update: (ws: string, id: string, body: UpdateAgentRequest) => api.put<AgentDto>(`${base(ws)}/${id}`, body),
  revoke: (ws: string, id: string) => api.del(`${base(ws)}/${id}`),
  activity: (ws: string, q: { agentId?: string; limit?: number } = {}) =>
    api.get<ToolInvocationDto[]>(`${base(ws)}/activity`, { agentId: q.agentId, limit: q.limit ?? 100 }),
  toolUsage: (ws: string, days = 7) => api.get<ToolUsageDto[]>(`${base(ws)}/tool-usage`, { days }),
  setup: (ws: string, id: string) => api.get<AgentSetupDto>(`${base(ws)}/${id}/setup`),
}
