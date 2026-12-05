import { api } from './client'
import type {
  ConflictDto, ConflictReportRequest, ConflictStatus, EditKnowledgeRequest, GapDto, JobDto, KnowledgeDetailDto,
  KnowledgeFeedbackRequest, KnowledgeListParams, KnowledgeSummaryDto, LearningStatsDto, LearningTimelineItemDto,
  PagedResult, ProposeKnowledgeRequest, ProposeKnowledgeResult, ResolveConflictRequest, ReviewRequest,
} from './types'

const w = (ws: string) => `/workspaces/${ws}`

export const knowledgeApi = {
  list: (ws: string, p: KnowledgeListParams) =>
    api.get<PagedResult<KnowledgeSummaryDto>>(`${w(ws)}/knowledge`, {
      query: p.query,
      types: p.types,
      statuses: p.statuses,
      repositoryId: p.repositoryId,
      page: p.page ?? 1,
      pageSize: p.pageSize ?? 25,
    }),
  get: (ws: string, id: string) => api.get<KnowledgeDetailDto>(`${w(ws)}/knowledge/${id}`),
  create: (ws: string, body: ProposeKnowledgeRequest) => api.post<ProposeKnowledgeResult>(`${w(ws)}/knowledge`, body),
  edit: (ws: string, id: string, body: EditKnowledgeRequest) => api.put<KnowledgeSummaryDto>(`${w(ws)}/knowledge/${id}`, body),
  review: (ws: string, id: string, body: ReviewRequest) => api.post<KnowledgeSummaryDto>(`${w(ws)}/knowledge/${id}/review`, body),
  feedback: (ws: string, id: string, body: KnowledgeFeedbackRequest) => api.post<void>(`${w(ws)}/knowledge/${id}/feedback`, body),
}

export const learningApi = {
  stats: (ws: string, days = 30) => api.get<LearningStatsDto>(`${w(ws)}/learning/stats`, { days }),
  timeline: (ws: string, limit = 100) => api.get<LearningTimelineItemDto[]>(`${w(ws)}/learning/timeline`, { limit }),
  reviewQueue: (ws: string) => api.get<KnowledgeSummaryDto[]>(`${w(ws)}/learning/review-queue`),
  consolidate: (ws: string) => api.post<JobDto>(`${w(ws)}/learning/consolidate`),
  conflicts: (ws: string, status?: ConflictStatus) => api.get<ConflictDto[]>(`${w(ws)}/conflicts`, { status }),
  reportConflict: (ws: string, body: ConflictReportRequest) => api.post<ConflictDto>(`${w(ws)}/conflicts`, body),
  resolveConflict: (ws: string, id: string, body: ResolveConflictRequest) =>
    api.post<ConflictDto>(`${w(ws)}/conflicts/${id}/resolve`, body),
  gaps: (ws: string) => api.get<GapDto[]>(`${w(ws)}/gaps`),
}
