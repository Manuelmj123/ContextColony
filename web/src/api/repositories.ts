import { api } from './client'
import type {
  CreateRepositoryRequest, JobDto, JobStatus, PagedResult, RepositoryContextDto, RepositoryDetailDto,
  RepositorySummaryDto, SourceFileDto, SymbolKind, SymbolRowDto, UpdateRepositoryRequest, WebhookSecretDto,
} from './types'

const base = (ws: string) => `/workspaces/${ws}/repositories`

export const repositoriesApi = {
  list: (ws: string) => api.get<RepositorySummaryDto[]>(base(ws)),
  create: (ws: string, body: CreateRepositoryRequest) => api.post<RepositorySummaryDto>(base(ws), body),
  get: (ws: string, id: string) => api.get<RepositoryDetailDto>(`${base(ws)}/${id}`),
  update: (ws: string, id: string, body: UpdateRepositoryRequest) => api.put<RepositorySummaryDto>(`${base(ws)}/${id}`, body),
  remove: (ws: string, id: string) => api.del(`${base(ws)}/${id}`),
  sync: (ws: string, id: string) => api.post<JobDto>(`${base(ws)}/${id}/sync`),
  reindex: (ws: string, id: string) => api.post<JobDto>(`${base(ws)}/${id}/reindex`),
  webhookSecret: (ws: string, id: string) => api.post<WebhookSecretDto>(`${base(ws)}/${id}/webhook-secret`),
  files: (ws: string, id: string, q: { search?: string; page?: number; pageSize?: number }) =>
    api.get<PagedResult<SourceFileDto>>(`${base(ws)}/${id}/files`, q),
  symbols: (ws: string, id: string, q: { search?: string; kind?: SymbolKind | ''; page?: number; pageSize?: number }) =>
    api.get<PagedResult<SymbolRowDto>>(`${base(ws)}/${id}/symbols`, q),
  context: (ws: string, id: string) => api.get<RepositoryContextDto>(`${base(ws)}/${id}/context`),
}

export const jobsApi = {
  list: (ws: string, q: { status?: JobStatus; repositoryId?: string; limit?: number } = {}) =>
    api.get<JobDto[]>(`/workspaces/${ws}/jobs`, q),
  cancel: (ws: string, id: string) => api.post<void>(`/workspaces/${ws}/jobs/${id}/cancel`),
}
