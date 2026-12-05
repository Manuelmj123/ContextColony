import { useState, type ChangeEvent, type ReactNode } from 'react'
import { Link, Navigate, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, ArrowRight, Bot, Brain, Check, Cpu, FolderGit2, Gauge, ShieldCheck, UserRound } from 'lucide-react'
import { setupApi } from '@/api/auth'
import { settingsApi } from '@/api/settings'
import { repositoriesApi, jobsApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import type { AiSettings, CreateAgentResult } from '@/api/types'
import { useMe, useWorkspace, WorkspaceProvider } from '@/lib/session'
import { RealtimeProvider, useRealtime } from '@/lib/realtime'
import { Button, Card, ErrorState, Field, Input, SkeletonRows, useToast, EmptyState } from '@/components/ui'
import { Logo } from '@/components/layout/Logo'
import { JobRow, LanguagesBar, RepoStatusBadge } from '@/components/domain'
import { AiSettingsEditor } from '@/features/ai-settings'
import { DemoEcosystemCard, RepositoryForm, emptyRepositoryForm, toCreateRequest } from '@/features/repository-form'
import { AgentSetupLoader, CreateAgentDialog } from '@/features/agent-setup'
import { cn, fmtNumber } from '@/lib/utils'
import { Splash, NoWorkspace } from '../Splash'

const STEPS = [
  { n: 1, title: 'Admin account', sub: 'Create the first admin & workspace', icon: UserRound },
  { n: 2, title: 'AI provider', sub: 'Works offline by default', icon: Brain },
  { n: 3, title: 'Repositories', sub: 'Register code to index', icon: FolderGit2 },
  { n: 4, title: 'Indexing', sub: 'Watch knowledge being built', icon: Gauge },
  { n: 5, title: 'Connect an agent', sub: 'Claude Code or Codex CLI', icon: Bot },
]

export default function Onboarding() {
  const setup = useQuery({ queryKey: qk.setupStatus, queryFn: setupApi.status, staleTime: 5 * 60_000 })
  const me = useMe()
  const [params, setParams] = useSearchParams()
  const step = Math.min(5, Math.max(2, Number(params.get('step')) || 2))
  const goto = (n: number) => setParams({ step: String(n) }, { replace: false })

  if (setup.isPending) return <Splash />
  if (setup.isError) return <Splash error={setup.error} onRetry={() => void setup.refetch()} />
  if (setup.data.needsSetup) {
    return (
      <Frame step={1} version={setup.data.version}>
        <AccountStep onDone={() => goto(2)} />
      </Frame>
    )
  }
  if (me.isPending) return <Splash />
  if (!me.data) return <Navigate to="/login?next=%2Fwelcome" replace />

  return (
    <WorkspaceProvider me={me.data} fallback={<NoWorkspace />}>
      <RealtimeBridge>
        <Frame step={step} version={setup.data.version} onStep={goto}>
          {step === 2 && <AiStep onNext={() => goto(3)} />}
          {step === 3 && <ReposStep onNext={() => goto(4)} onBack={() => goto(2)} />}
          {step === 4 && <IndexingStep onNext={() => goto(5)} onBack={() => goto(3)} />}
          {step === 5 && <AgentStep onBack={() => goto(4)} />}
        </Frame>
      </RealtimeBridge>
    </WorkspaceProvider>
  )
}

function RealtimeBridge({ children }: { children: ReactNode }) {
  const { workspaceId } = useWorkspace()
  return <RealtimeProvider workspaceId={workspaceId}>{children}</RealtimeProvider>
}

function Frame({ step, children, version, onStep }: { step: number; children: ReactNode; version?: string; onStep?: (n: number) => void }) {
  return (
    <div className="min-h-full bg-bg">
      <div className="mx-auto grid max-w-6xl gap-8 px-4 py-8 sm:px-8 lg:grid-cols-[260px_1fr] lg:py-14">
        <aside>
          <div className="flex items-center gap-2.5">
            <Logo className="size-8" />
            <div>
              <div className="text-[15px] font-semibold tracking-tight">ContextColony</div>
              <div className="text-xs text-muted">First-run setup{version ? ` · v${version}` : ''}</div>
            </div>
          </div>
          <ol className="mt-8 flex gap-2 overflow-x-auto lg:flex-col lg:gap-1">
            {STEPS.map((s) => {
              const done = s.n < step
              const active = s.n === step
              const clickable = !!onStep && s.n >= 2 && s.n !== step
              return (
                <li key={s.n} className="shrink-0">
                  <button
                    type="button"
                    disabled={!clickable}
                    onClick={() => onStep?.(s.n)}
                    className={cn('flex w-full items-center gap-3 rounded-lg px-2.5 py-2 text-left transition-colors', active ? 'bg-surface shadow-card ring-1 ring-border' : clickable && 'hover:bg-surface-2')}
                  >
                    <span className={cn('flex size-7 shrink-0 items-center justify-center rounded-full border text-xs font-semibold', done ? 'border-success bg-success text-white' : active ? 'border-accent bg-accent-soft text-accent' : 'border-border text-subtle')}>
                      {done ? <Check className="size-3.5" /> : s.n}
                    </span>
                    <span className="hidden min-w-0 lg:block">
                      <span className={cn('block text-[13px] font-medium', active ? 'text-fg' : 'text-muted')}>{s.title}</span>
                      <span className="block text-xs text-subtle">{s.sub}</span>
                    </span>
                  </button>
                </li>
              )
            })}
          </ol>
          {step >= 2 && (
            <Link to="/" className="mt-6 hidden text-xs text-muted underline-offset-2 hover:text-fg hover:underline lg:block">Skip setup and go to the dashboard →</Link>
          )}
        </aside>
        <main className="min-w-0">{children}</main>
      </div>
    </div>
  )
}

function StepHeader({ title, description }: { title: string; description: ReactNode }) {
  return (
    <div className="mb-6">
      <h1 className="text-2xl font-semibold tracking-tight">{title}</h1>
      <p className="mt-1.5 max-w-2xl text-[13.5px] text-muted">{description}</p>
    </div>
  )
}

function Footer({ onBack, children }: { onBack?: () => void; children: ReactNode }) {
  return (
    <div className="mt-8 flex items-center justify-between gap-3 border-t border-border pt-5">
      {onBack ? <Button variant="ghost" icon={<ArrowLeft className="size-4" />} onClick={onBack}>Back</Button> : <span />}
      <div className="flex items-center gap-2">{children}</div>
    </div>
  )
}

// ---------------------------------------------------------------- step 1

function AccountStep({ onDone }: { onDone: () => void }) {
  const qc = useQueryClient()
  const [form, setForm] = useState({ displayName: '', email: '', password: '', confirm: '', workspaceName: 'Engineering' })
  const set = (k: keyof typeof form) => (e: ChangeEvent<HTMLInputElement>) => setForm((f) => ({ ...f, [k]: e.target.value }))
  const mismatch = form.confirm.length > 0 && form.password !== form.confirm
  const tooShort = form.password.length > 0 && form.password.length < 8
  const m = useMutation({
    mutationFn: () => setupApi.setup({ email: form.email.trim(), password: form.password, displayName: form.displayName.trim(), workspaceName: form.workspaceName.trim() }),
    onSuccess: (me) => {
      qc.setQueryData(qk.me, me)
      qc.setQueryData(qk.setupStatus, (s: { needsSetup: boolean; version: string } | undefined) => ({ version: s?.version ?? '', needsSetup: false }))
      void qc.invalidateQueries({ queryKey: qk.workspaces })
      onDone()
    },
  })
  const valid = form.displayName.trim() && form.email.trim() && form.password.length >= 8 && !mismatch && form.workspaceName.trim()
  return (
    <>
      <StepHeader title="Welcome to ContextColony" description="Create the administrator account and your first workspace. Everything runs on your infrastructure — no data leaves it unless you configure an external AI provider." />
      <Card className="p-6">
        <form className="grid gap-4 sm:grid-cols-2" onSubmit={(e) => { e.preventDefault(); if (valid) m.mutate() }}>
          <Field label="Your name"><Input autoFocus value={form.displayName} onChange={set('displayName')} autoComplete="name" /></Field>
          <Field label="Email"><Input type="email" value={form.email} onChange={set('email')} autoComplete="username" /></Field>
          <Field label="Password" error={tooShort ? 'At least 8 characters.' : undefined}><Input type="password" value={form.password} onChange={set('password')} autoComplete="new-password" /></Field>
          <Field label="Confirm password" error={mismatch ? 'Passwords do not match.' : undefined}><Input type="password" value={form.confirm} onChange={set('confirm')} autoComplete="new-password" /></Field>
          <Field className="sm:col-span-2" label="Workspace name" hint="A workspace groups repositories, knowledge, agents and members — e.g. a team or product.">
            <Input value={form.workspaceName} onChange={set('workspaceName')} />
          </Field>
          <div className="flex justify-end sm:col-span-2">
            <Button type="submit" variant="primary" size="lg" loading={m.isPending} disabled={!valid}>Create account <ArrowRight className="size-4" /></Button>
          </div>
        </form>
      </Card>
    </>
  )
}

// ---------------------------------------------------------------- step 2

function AiStep({ onNext }: { onNext: () => void }) {
  const { can } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  const ai = useQuery({ queryKey: qk.aiSettings, queryFn: settingsApi.getAi, enabled: can.systemAdmin })
  const [draft, setDraft] = useState<AiSettings | null>(null)
  const value = draft ?? ai.data ?? null
  const save = useMutation({
    mutationFn: (s: AiSettings) => settingsApi.saveAi(s),
    onSuccess: (s) => {
      qc.setQueryData(qk.aiSettings, s)
      toast({ title: 'AI settings saved', variant: 'success' })
      onNext()
    },
  })
  return (
    <>
      <StepHeader
        title="Choose how ContextColony thinks"
        description={<>The default <strong className="text-fg">built-in embedding model</strong> runs locally and works fully offline with no API keys — semantic search, impact analysis and learning all work out of the box. LLM providers are optional and only add richer summaries and extraction.</>}
      />
      <div className="mb-4 grid gap-3 sm:grid-cols-3">
        {[
          { icon: <Cpu className="size-4" />, t: 'Offline by default', d: 'Built-in 384-dim embeddings, no network calls.' },
          { icon: <ShieldCheck className="size-4" />, t: 'Privacy first', d: 'Source code is never sent to external providers unless a workspace opts in.' },
          { icon: <Brain className="size-4" />, t: 'Bring your own', d: 'Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini or any OpenAI-compatible API.' },
        ].map((x) => (
          <div key={x.t} className="rounded-xl border border-border bg-surface p-3.5">
            <div className="flex items-center gap-2 text-[13px] font-medium"><span className="text-accent">{x.icon}</span>{x.t}</div>
            <p className="mt-1 text-xs text-muted">{x.d}</p>
          </div>
        ))}
      </div>
      {!can.systemAdmin ? (
        <Card><EmptyState compact title="Only administrators can change AI providers" description="The platform will use the configured defaults." /></Card>
      ) : ai.isPending ? (
        <SkeletonRows rows={4} />
      ) : ai.isError ? (
        <Card><ErrorState error={ai.error} onRetry={() => void ai.refetch()} /></Card>
      ) : value ? (
        <AiSettingsEditor value={value} onChange={setDraft} canManageCredentials={can.systemAdmin} showLimits={false} />
      ) : null}
      <Footer>
        <Button variant="ghost" onClick={onNext}>Keep defaults</Button>
        <Button variant="primary" loading={save.isPending} disabled={!draft} onClick={() => draft && save.mutate(draft)}>
          Save & continue <ArrowRight className="size-4" />
        </Button>
      </Footer>
    </>
  )
}

// ---------------------------------------------------------------- step 3

function ReposStep({ onNext, onBack }: { onNext: () => void; onBack: () => void }) {
  const { workspaceId } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const [form, setForm] = useState(emptyRepositoryForm)
  const create = useMutation({
    mutationFn: () => repositoriesApi.create(workspaceId, toCreateRequest(form)),
    onSuccess: (r) => {
      void qc.invalidateQueries({ queryKey: ['ws', workspaceId] })
      toast({ title: `Registered ${r.name}`, variant: 'success' })
      setForm(emptyRepositoryForm())
    },
  })
  const count = repos.data?.length ?? 0
  return (
    <>
      <StepHeader title="Register repositories" description="ContextColony indexes code structure, APIs, data access, messaging and dependencies across all registered repositories to build a cross-repository knowledge graph. Repository content is only read — never executed." />
      <div className="space-y-4">
        <DemoEcosystemCard />
        <Card className="p-5">
          <h3 className="mb-4 text-[13px] font-semibold">Add a repository</h3>
          <RepositoryForm value={form} onChange={setForm} />
          <div className="mt-4 flex justify-end">
            <Button variant="secondary" loading={create.isPending} disabled={!form.source.trim()} onClick={() => create.mutate()}>Add repository</Button>
          </div>
        </Card>
        {count > 0 && (
          <Card>
            <div className="border-b border-border px-4 py-2.5 text-xs font-medium text-muted">Registered ({count})</div>
            <ul className="divide-y divide-border">
              {repos.data!.map((r) => (
                <li key={r.id} className="flex items-center gap-3 px-4 py-2.5">
                  <FolderGit2 className="size-4 text-subtle" />
                  <span className="text-[13px] font-medium">{r.name}</span>
                  <span className="truncate font-mono text-xs text-muted">{r.source}</span>
                  <span className="ml-auto"><RepoStatusBadge status={r.status} /></span>
                </li>
              ))}
            </ul>
          </Card>
        )}
      </div>
      <Footer onBack={onBack}>
        {count === 0 && <Button variant="ghost" onClick={onNext}>Skip for now</Button>}
        <Button variant="primary" disabled={count === 0} onClick={onNext}>Continue <ArrowRight className="size-4" /></Button>
      </Footer>
    </>
  )
}

// ---------------------------------------------------------------- step 4

function IndexingStep({ onNext, onBack }: { onNext: () => void; onBack: () => void }) {
  const { workspaceId } = useWorkspace()
  const { status } = useRealtime()
  const live = status === 'connected'
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId), refetchInterval: live ? false : 4000 })
  const jobs = useQuery({ queryKey: [...qk.area(workspaceId, 'jobs'), 'onboarding'], queryFn: () => jobsApi.list(workspaceId, { limit: 20 }), refetchInterval: live ? false : 3000 })
  const list = repos.data ?? []
  const ready = list.filter((r) => r.status === 'Ready').length
  const activeJobs = (jobs.data ?? []).filter((j) => j.status === 'Running' || j.status === 'Queued')
  return (
    <>
      <StepHeader title="Building collective knowledge" description="Indexing parses every file, extracts symbols, endpoints, tables and messages, links repositories together and computes embeddings. Progress streams live — you can continue while it runs." />
      <div className="mb-4 flex items-center gap-2 text-xs text-muted">
        <span className={cn('size-2 rounded-full', live ? 'bg-success' : 'bg-warning')} />
        {live ? 'Live updates connected' : 'Live updates unavailable — polling'}
        <span className="ml-auto tabular-nums">{ready} / {list.length} repositories ready</span>
      </div>
      {repos.isPending ? <SkeletonRows rows={4} /> : list.length === 0 ? (
        <Card><EmptyState compact icon={<FolderGit2 />} title="No repositories yet" description="Go back and register at least one repository." action={<Button onClick={onBack}>Add repositories</Button>} /></Card>
      ) : (
        <div className="space-y-4">
          <Card>
            <ul className="divide-y divide-border">
              {list.map((r) => (
                <li key={r.id} className="grid grid-cols-[1fr_auto] items-center gap-3 px-4 py-3 sm:grid-cols-[minmax(0,1.3fr)_minmax(0,1fr)_auto]">
                  <div className="min-w-0">
                    <div className="text-[13px] font-medium">{r.name}</div>
                    <div className="truncate text-xs text-muted">{r.lastError ? <span className="text-danger">{r.lastError}</span> : `${fmtNumber(r.fileCount)} files · ${fmtNumber(r.symbolCount)} symbols`}</div>
                  </div>
                  <div className="hidden sm:block"><LanguagesBar languages={r.languages} /></div>
                  <RepoStatusBadge status={r.status} />
                </li>
              ))}
            </ul>
          </Card>
          {activeJobs.length > 0 && (
            <Card>
              <div className="border-b border-border px-4 py-2.5 text-xs font-medium text-muted">Active jobs</div>
              <div className="divide-y divide-border">{activeJobs.map((j) => <JobRow key={j.id} job={j} />)}</div>
            </Card>
          )}
        </div>
      )}
      <Footer onBack={onBack}>
        <Button variant="primary" onClick={onNext}>{ready === list.length && list.length > 0 ? 'Continue' : 'Continue while indexing'} <ArrowRight className="size-4" /></Button>
      </Footer>
    </>
  )
}

// ---------------------------------------------------------------- step 5

function AgentStep({ onBack }: { onBack: () => void }) {
  const [open, setOpen] = useState(false)
  const [created, setCreated] = useState<CreateAgentResult | null>(null)
  const navigate = useNavigate()
  return (
    <>
      <StepHeader title="Connect your first coding agent" description="Agents talk to ContextColony over MCP. Each agent gets a scoped API key; it retrieves task context before working and contributes what it learned afterwards." />
      {created ? (
        <Card className="p-5">
          <div className="mb-3 flex items-center gap-2 text-[13px] font-medium"><Check className="size-4 text-success" /> Agent “{created.agent.name}” is ready</div>
          <AgentSetupLoader agentId={created.agent.id} apiKey={created.apiKey} />
        </Card>
      ) : (
        <Card>
          <EmptyState
            icon={<Bot />}
            title="Create an agent key"
            description="Generates an API key and ready-to-paste setup commands for Claude Code (HTTP or stdio) and Codex CLI."
            action={<Button variant="primary" onClick={() => setOpen(true)}>Create agent</Button>}
          />
        </Card>
      )}
      <CreateAgentDialog open={open} onClose={() => setOpen(false)} onCreated={setCreated} />
      <Footer onBack={onBack}>
        <Button variant="primary" onClick={() => navigate('/')}>Open dashboard <ArrowRight className="size-4" /></Button>
      </Footer>
    </>
  )
}
