/** TanStack Query keys. Everything workspace-scoped starts with ['ws', wsId, area] so realtime
 * events can invalidate whole areas with a prefix match. */
export const qk = {
  setupStatus: ['setup-status'] as const,
  me: ['me'] as const,
  systemInfo: ['system-info'] as const,
  aiSettings: ['ai-settings'] as const,
  aiUsage: (days: number) => ['ai-usage', days] as const,
  credentials: ['credentials'] as const,
  users: ['users'] as const,
  workspaces: ['workspaces'] as const,
  area: (ws: string, area: WsArea) => ['ws', ws, area] as const,
}

export type WsArea =
  | 'stats' | 'overview' | 'repositories' | 'repository' | 'jobs' | 'graph' | 'relationships'
  | 'knowledge' | 'learning' | 'conflicts' | 'gaps' | 'agents' | 'agent-activity' | 'tool-usage'
  | 'members' | 'audit' | 'search'
