import { api } from './client'
import type {
  CodeHitDto, CodeSearchBody, KnowledgeHitDto, KnowledgeSearchBody, TaskContextDto, TaskContextRequest,
} from './types'

export const searchApi = {
  code: (ws: string, body: CodeSearchBody) => api.post<CodeHitDto[]>(`/workspaces/${ws}/search/code`, body),
  knowledge: (ws: string, body: KnowledgeSearchBody) => api.post<KnowledgeHitDto[]>(`/workspaces/${ws}/search/knowledge`, body),
  taskContext: (ws: string, body: TaskContextRequest) => api.post<TaskContextDto>(`/workspaces/${ws}/task-context`, body),
}
