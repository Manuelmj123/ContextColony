import { api } from './client'
import type { GraphDto, GraphQueryParams, ImpactDto, ImpactRequest, RelationshipDto } from './types'

export const graphApi = {
  graph: (ws: string, q: GraphQueryParams) =>
    api.get<GraphDto>(`/workspaces/${ws}/graph`, {
      repositoryIds: q.repositoryIds,
      kinds: q.kinds,
      search: q.search,
      repositoryLevelOnly: q.repositoryLevelOnly ? 'true' : 'false',
    }),
  relationships: (ws: string) => api.get<RelationshipDto[]>(`/workspaces/${ws}/relationships`),
  impact: (ws: string, body: ImpactRequest) => api.post<ImpactDto>(`/workspaces/${ws}/impact`, body),
}
