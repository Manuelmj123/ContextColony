import { useState } from 'react'
import { Navigate, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowRight } from 'lucide-react'
import { authApi, setupApi } from '@/api/auth'
import { errorMessage } from '@/api/client'
import { qk } from '@/api/keys'
import { useMe } from '@/lib/session'
import { Button, Field, Input } from '@/components/ui'
import { Logo } from '@/components/layout/Logo'
import { Splash } from './Splash'

export default function Login() {
  const [params] = useSearchParams()
  const next = params.get('next') || '/'
  const safeNext = next.startsWith('/') && !next.startsWith('//') ? next : '/'
  const qc = useQueryClient()
  const navigate = useNavigate()
  const setup = useQuery({ queryKey: qk.setupStatus, queryFn: setupApi.status, staleTime: 5 * 60_000 })
  const me = useMe()
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')

  const login = useMutation({
    mutationFn: () => authApi.login({ email: email.trim(), password }),
    meta: { silent: true },
    onSuccess: (data) => {
      qc.setQueryData(qk.me, data)
      navigate(safeNext, { replace: true })
    },
  })

  if (setup.isPending || me.isPending) return <Splash />
  if (setup.data?.needsSetup) return <Navigate to="/welcome" replace />
  if (me.data) return <Navigate to={safeNext} replace />

  return (
    <div className="grid min-h-full lg:grid-cols-2">
      <div className="flex flex-col justify-center px-6 py-12 sm:px-12">
        <div className="mx-auto w-full max-w-sm">
          <Logo className="size-9" />
          <h1 className="mt-6 text-2xl font-semibold tracking-tight">Sign in to ContextColony</h1>
          <p className="mt-1.5 text-[13px] text-muted">Shared, continuously-learning engineering knowledge for your AI coding agents.</p>
          <form
            className="mt-8 space-y-4"
            onSubmit={(e) => {
              e.preventDefault()
              login.mutate()
            }}
          >
            <Field label="Email" htmlFor="email">
              <Input id="email" type="email" autoComplete="username" required autoFocus value={email} onChange={(e) => setEmail(e.target.value)} />
            </Field>
            <Field label="Password" htmlFor="password">
              <Input id="password" type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
            </Field>
            {login.isError && (
              <div role="alert" className="rounded-lg border border-danger/30 bg-danger-soft px-3 py-2 text-[13px] text-danger">
                {(login.error as { status?: number }).status === 401 ? 'Invalid email or password.' : errorMessage(login.error)}
              </div>
            )}
            <Button type="submit" variant="primary" size="lg" className="w-full" loading={login.isPending}>
              Sign in <ArrowRight className="size-4" />
            </Button>
          </form>
          <p className="mt-8 text-xs text-subtle">ContextColony {setup.data?.version ? `v${setup.data.version}` : ''} · self-hosted</p>
        </div>
      </div>
      <div className="relative hidden overflow-hidden border-l border-border bg-surface-2 lg:block">
        <HeroArt />
      </div>
    </div>
  )
}

function HeroArt() {
  const nodes = [
    { x: 120, y: 140, l: 'storefront-web' }, { x: 380, y: 100, l: 'orders-api' }, { x: 300, y: 300, l: 'catalog-service' },
    { x: 520, y: 260, l: 'billing-worker' }, { x: 560, y: 420, l: 'invoices' }, { x: 180, y: 380, l: 'products' }, { x: 470, y: 150, l: 'order-created' },
  ]
  const edges = [[0, 1], [0, 2], [1, 6], [6, 3], [3, 4], [2, 5], [1, 2]]
  return (
    <div className="absolute inset-0 flex flex-col justify-end p-12">
      <svg className="absolute inset-0 h-full w-full opacity-90" viewBox="0 0 700 560" preserveAspectRatio="xMidYMid slice" aria-hidden>
        {edges.map(([a, b], i) => (
          <line key={i} x1={nodes[a].x} y1={nodes[a].y} x2={nodes[b].x} y2={nodes[b].y} stroke="var(--border-strong)" strokeWidth="1.5" strokeDasharray="4 4" />
        ))}
        {nodes.map((n, i) => (
          <g key={i}>
            <circle cx={n.x} cy={n.y} r="7" fill={`var(--series-${(i % 7) + 1})`} />
            <text x={n.x + 12} y={n.y + 4} fontSize="12" fill="var(--muted)" fontFamily="var(--font-mono)">{n.l}</text>
          </g>
        ))}
      </svg>
      <div className="relative max-w-md">
        <p className="text-lg font-medium text-fg">“Every agent starts with what the whole team already knows.”</p>
        <p className="mt-2 text-[13px] text-muted">Cross-repository code intelligence, an architecture graph and a collective memory that improves with every task — served over MCP.</p>
      </div>
    </div>
  )
}
