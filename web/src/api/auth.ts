import { api, request } from './client'
import type { LoginRequest, MeDto, SetupRequest, SetupStatus, SystemInfo } from './types'

export const setupApi = {
  status: () => api.get<SetupStatus>('/setup/status'),
  setup: (body: SetupRequest) => api.post<MeDto>('/setup', body),
}

export const authApi = {
  login: (body: LoginRequest) => request<MeDto>('POST', '/auth/login', { body, silent401: true }),
  logout: () => api.post<void>('/auth/logout'),
  /** Session probe: resolves null when anonymous (401) instead of throwing. */
  me: async (): Promise<MeDto | null> => {
    try {
      return await request<MeDto>('GET', '/auth/me', { silent401: true })
    } catch (e) {
      if ((e as { status?: number }).status === 401) return null
      throw e
    }
  },
}

export const systemApi = {
  info: () => api.get<SystemInfo>('/system/info'),
}
