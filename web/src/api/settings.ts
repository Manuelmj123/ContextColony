import { api } from './client'
import type {
  AiSettings, AiTestRequest, AiTestResult, AiUsageSummary, CreateCredentialRequest, CredentialDto, UserDto,
} from './types'

export const settingsApi = {
  getAi: () => api.get<AiSettings>('/settings/ai'),
  saveAi: (s: AiSettings) => api.put<AiSettings>('/settings/ai', s),
  testAi: (body: AiTestRequest) => api.post<AiTestResult>('/settings/ai/test', body),
  aiUsage: (days = 30) => api.get<AiUsageSummary>('/settings/ai/usage', { days }),
}

export const credentialsApi = {
  list: () => api.get<CredentialDto[]>('/credentials'),
  create: (body: CreateCredentialRequest) => api.post<CredentialDto>('/credentials', body),
  remove: (id: string) => api.del(`/credentials/${id}`),
}

export const usersApi = {
  list: () => api.get<UserDto[]>('/users'),
}
