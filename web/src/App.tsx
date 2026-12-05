import { lazy, Suspense, useEffect, type ReactNode } from 'react'
import { Navigate, Route, Routes, useLocation } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { setupApi } from '@/api/auth'
import { setUnauthorizedHandler } from '@/api/client'
import { qk } from '@/api/keys'
import { setErrorNotifier } from '@/lib/query'
import { useMe, WorkspaceProvider } from '@/lib/session'
import { RealtimeProvider } from '@/lib/realtime'
import { useWorkspace } from '@/lib/session'
import { useToast } from '@/components/ui'
import { AppShell } from '@/components/layout/AppShell'
import { Splash, NoWorkspace } from '@/pages/Splash'

const LoginPage = lazy(() => import('@/pages/Login'))
const OnboardingPage = lazy(() => import('@/pages/onboarding/Onboarding'))
const OverviewPage = lazy(() => import('@/pages/Overview'))
const RepositoriesPage = lazy(() => import('@/pages/repositories/Repositories'))
const RepositoryDetailPage = lazy(() => import('@/pages/repositories/RepositoryDetail'))
const GraphPage = lazy(() => import('@/pages/graph/GraphPage'))
const KnowledgePage = lazy(() => import('@/pages/knowledge/Knowledge'))
const LearningPage = lazy(() => import('@/pages/Learning'))
const AgentsPage = lazy(() => import('@/pages/agents/Agents'))
const PlaygroundPage = lazy(() => import('@/pages/Playground'))
const SettingsPage = lazy(() => import('@/pages/settings/Settings'))
const NotFoundPage = lazy(() => import('@/pages/NotFound'))

export function App() {
  const qc = useQueryClient()
  const { toast } = useToast()

  useEffect(() => {
    // Any 401 (expired cookie) drops the session; the gate then redirects to /login.
    setUnauthorizedHandler(() => qc.setQueryData(qk.me, null))
    setErrorNotifier((title, description) => toast({ title, description, variant: 'error' }))
    return () => {
      setUnauthorizedHandler(null)
      setErrorNotifier(null)
    }
  }, [qc, toast])

  return (
    <Suspense fallback={<Splash />}>
      <Routes>
        <Route path="/login" element={<LoginPage />} />
        <Route path="/welcome" element={<OnboardingPage />} />
        <Route element={<AuthedLayout />}>
          <Route index element={<OverviewPage />} />
          <Route path="repositories" element={<RepositoriesPage />} />
          <Route path="repositories/:id" element={<RepositoryDetailPage />} />
          <Route path="graph" element={<GraphPage />} />
          <Route path="knowledge" element={<KnowledgePage />} />
          <Route path="learning" element={<LearningPage />} />
          <Route path="agents" element={<AgentsPage />} />
          <Route path="playground" element={<PlaygroundPage />} />
          <Route path="settings" element={<SettingsPage />} />
          <Route path="settings/:tab" element={<SettingsPage />} />
          <Route path="*" element={<NotFoundPage />} />
        </Route>
      </Routes>
    </Suspense>
  )
}

/** Resolves setup + session state and renders the authenticated shell. */
export function AuthGate({ children }: { children: ReactNode }) {
  const location = useLocation()
  const setup = useQuery({ queryKey: qk.setupStatus, queryFn: setupApi.status, staleTime: 5 * 60_000 })
  const me = useMe()

  if (setup.isPending || me.isPending) return <Splash />
  if (setup.data?.needsSetup) return <Navigate to="/welcome" replace />
  if (me.isError) return <Splash error={me.error} onRetry={() => void me.refetch()} />
  if (!me.data) {
    const next = location.pathname + location.search
    return <Navigate to={next && next !== '/' ? `/login?next=${encodeURIComponent(next)}` : '/login'} replace />
  }
  return (
    <WorkspaceProvider me={me.data} fallback={<NoWorkspace />}>
      <WorkspaceRealtime>{children}</WorkspaceRealtime>
    </WorkspaceProvider>
  )
}

function WorkspaceRealtime({ children }: { children: ReactNode }) {
  const { workspaceId } = useWorkspace()
  return <RealtimeProvider workspaceId={workspaceId}>{children}</RealtimeProvider>
}

function AuthedLayout() {
  return (
    <AuthGate>
      <AppShell />
    </AuthGate>
  )
}
