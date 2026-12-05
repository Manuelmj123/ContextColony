import { useMemo, useState } from 'react'
import { useNavigate, useParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Activity, Brain, KeyRound, Lock, Plus, ScrollText, Server, Settings as SettingsIcon, ShieldAlert, Trash2, Users } from 'lucide-react'
import { workspacesApi } from '@/api/workspaces'
import { credentialsApi, settingsApi } from '@/api/settings'
import { systemApi } from '@/api/auth'
import { qk } from '@/api/keys'
import {
  CREDENTIAL_KINDS, REVIEW_POLICIES, WORKSPACE_ROLES, type AiSettings, type CredentialKind, type MemberDto, type WorkspaceDto, type WorkspaceRole, type WorkspaceSettings,
} from '@/api/types'
import { useWorkspace } from '@/lib/session'
import {
  Badge, Button, Card, CardHeader, ConfirmDialog, Dialog, EmptyState, ErrorState, Field, Input, Select, SecretField, SkeletonRows, Switch, Table, Tabs, TBody, TD, TH, THead, TR, Textarea, useToast,
} from '@/components/ui'
import { PageHeader, Stat } from '@/components/domain'
import { BarChartView, type SeriesDef } from '@/components/charts'
import { AiSettingsEditor, NewCredentialDialog } from '@/features/ai-settings'
import { fmtCompact, fmtDateTime, fmtNumber, fmtRelative, fmtUsd, humanize } from '@/lib/utils'

type Tab = 'workspace' | 'members' | 'ai' | 'credentials' | 'audit' | 'system'

export default function Settings() {
  const { tab: raw } = useParams()
  const tab = (raw as Tab) || 'workspace'
  const navigate = useNavigate()
  const { can } = useWorkspace()
  const items = [
    { value: 'workspace' as const, label: 'Workspace', icon: <SettingsIcon className="size-3.5" /> },
    { value: 'members' as const, label: 'Members', icon: <Users className="size-3.5" /> },
    ...(can.systemAdmin ? [
      { value: 'ai' as const, label: 'AI providers', icon: <Brain className="size-3.5" /> },
      { value: 'credentials' as const, label: 'Credentials', icon: <KeyRound className="size-3.5" /> },
    ] : []),
    ...(can.review ? [{ value: 'audit' as const, label: 'Audit log', icon: <ScrollText className="size-3.5" /> }] : []),
    { value: 'system' as const, label: 'System', icon: <Server className="size-3.5" /> },
  ]
  return (
    <>
      <PageHeader icon={<SettingsIcon />} title="Settings" description="Workspace policies, team, AI providers, credentials and system information." />
      <Tabs className="mb-6" items={items} value={tab} onChange={(t) => navigate(t === 'workspace' ? '/settings' : `/settings/${t}`)} />
      {tab === 'workspace' && <WorkspaceTab />}
      {tab === 'members' && <MembersTab />}
      {tab === 'ai' && (can.systemAdmin ? <AiTab /> : <AdminOnly />)}
      {tab === 'credentials' && (can.systemAdmin ? <CredentialsTab /> : <AdminOnly />)}
      {tab === 'audit' && (can.review ? <AuditTab /> : <AdminOnly />)}
      {tab === 'system' && <SystemTab />}
    </>
  )
}

function AdminOnly() {
  return <Card><EmptyState icon={<Lock />} title="Administrators only" description="Ask an administrator for access to this section." /></Card>
}

// ---------------------------------------------------------------- workspace

function WorkspaceTab() {
  const { workspace } = useWorkspace()
  if (!workspace) return <SkeletonRows rows={6} />
  return <WorkspaceForm key={workspace.id} ws={workspace} />
}

function WorkspaceForm({ ws }: { ws: WorkspaceDto }) {
  const { can } = useWorkspace()
  const qc = useQueryClient()
  const navigate = useNavigate()
  const { toast } = useToast()
  const [name, setName] = useState(ws.name)
  const [description, setDescription] = useState(ws.description ?? '')
  const [s, setS] = useState<WorkspaceSettings>(ws.settings)
  const [confirmDelete, setConfirmDelete] = useState(false)
  const [deleteName, setDeleteName] = useState('')
  const set = <K extends keyof WorkspaceSettings>(k: K, v: WorkspaceSettings[K]) => setS((x) => ({ ...x, [k]: v }))
  const save = useMutation({
    mutationFn: () => workspacesApi.update(ws.id, { name: name.trim(), description: description.trim() || null, settings: s }),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: qk.workspaces }); void qc.invalidateQueries({ queryKey: qk.me }); toast({ title: 'Workspace settings saved', variant: 'success' }) },
  })
  const del = useMutation({
    mutationFn: () => workspacesApi.remove(ws.id),
    onSuccess: async () => {
      await qc.invalidateQueries({ queryKey: qk.workspaces })
      await qc.invalidateQueries({ queryKey: qk.me })
      toast({ title: `Workspace “${ws.name}” deleted`, variant: 'success' })
      navigate('/')
    },
  })
  const readOnly = !can.admin
  return (
    <div className="grid gap-4 lg:grid-cols-3">
      <div className="space-y-4 lg:col-span-2">
        <Card>
          <CardHeader title="General" />
          <div className="grid gap-4 p-4 sm:grid-cols-2">
            <Field label="Name"><Input disabled={readOnly} value={name} onChange={(e) => setName(e.target.value)} /></Field>
            <Field label="Slug" hint="Derived from the name."><Input disabled value={ws.slug} className="font-mono" /></Field>
            <Field className="sm:col-span-2" label="Description"><Textarea disabled={readOnly} rows={2} value={description} onChange={(e) => setDescription(e.target.value)} /></Field>
          </div>
        </Card>
        <Card>
          <CardHeader title="Learning policy" description="How agent contributions become trusted knowledge." />
          <div className="grid gap-4 p-4 sm:grid-cols-2">
            <Field label="Review policy" hint={
              s.reviewPolicy === 'ManualReview' ? 'Every contribution waits for a human reviewer.'
                : s.reviewPolicy === 'AutoAcceptWithEvidence' ? 'Auto-accept when evidence references real indexed files.'
                  : 'Auto-accept from agents with the Review scope; others wait for review.'
            }>
              <Select disabled={readOnly} value={s.reviewPolicy} onChange={(e) => set('reviewPolicy', e.target.value as WorkspaceSettings['reviewPolicy'])}>
                {REVIEW_POLICIES.map((p) => <option key={p} value={p}>{humanize(p)}</option>)}
              </Select>
            </Field>
            <Field label={`Auto-accept minimum confidence · ${Math.round(s.autoAcceptMinConfidence * 100)}%`}>
              <input type="range" disabled={readOnly} min={0} max={1} step={0.05} value={s.autoAcceptMinConfidence} onChange={(e) => set('autoAcceptMinConfidence', Number(e.target.value))} className="mt-2 w-full accent-[var(--accent)]" />
            </Field>
            <Field label="Consolidation interval (minutes)" hint="Dedupe, contradiction detection, re-verification and ranking.">
              <Input disabled={readOnly} type="number" min={5} value={s.consolidationIntervalMinutes} onChange={(e) => set('consolidationIntervalMinutes', Number(e.target.value) || 5)} />
            </Field>
            <Field label="Default context token budget" hint="Max tokens returned by get_task_context and similar tools.">
              <Input disabled={readOnly} type="number" min={500} step={500} value={s.defaultContextTokenBudget} onChange={(e) => set('defaultContextTokenBudget', Number(e.target.value) || 500)} />
            </Field>
          </div>
        </Card>
        <Card>
          <CardHeader title="Retention" />
          <div className="grid gap-4 p-4 sm:grid-cols-2">
            <Field label="Telemetry retention (days)" hint="Tool invocations & usage. 0 = keep forever."><Input disabled={readOnly} type="number" min={0} value={s.telemetryRetentionDays} onChange={(e) => set('telemetryRetentionDays', Number(e.target.value) || 0)} /></Field>
            <Field label="Rejected knowledge retention (days)" hint="Rejected/merged entries are purged after this. 0 = forever."><Input disabled={readOnly} type="number" min={0} value={s.rejectedKnowledgeRetentionDays} onChange={(e) => set('rejectedKnowledgeRetentionDays', Number(e.target.value) || 0)} /></Field>
          </div>
        </Card>
        <Card className={s.allowSourceToExternalProviders ? 'border-warning/50' : undefined}>
          <CardHeader title="Privacy" icon={<ShieldAlert className="size-4" />} />
          <div className="space-y-3 p-4">
            <Switch
              disabled={readOnly}
              checked={s.allowSourceToExternalProviders}
              onChange={(v) => set('allowSourceToExternalProviders', v)}
              label="Allow source code to be sent to external AI providers"
              description="Off by default. When off, anything containing source code is embedded/summarized only with local providers (built-in or Ollama); external providers receive only non-code text."
            />
            {s.allowSourceToExternalProviders && (
              <div className="rounded-lg border border-warning/40 bg-warning-soft px-3 py-2 text-xs text-warning">
                Source code from every repository in this workspace may be transmitted to the configured external providers (OpenAI, Azure OpenAI, Anthropic, Gemini, OpenAI-compatible). Make sure this complies with your organization's data policies and the providers' terms.
              </div>
            )}
          </div>
        </Card>
        {!readOnly && (
          <div className="flex justify-end">
            <Button variant="primary" loading={save.isPending} disabled={!name.trim()} onClick={() => save.mutate()}>Save workspace settings</Button>
          </div>
        )}
      </div>
      <div className="space-y-4">
        <Card className="p-4 text-[13px]">
          <div className="text-xs text-muted">Your role</div>
          <div className="mt-1 font-medium">{ws.role}</div>
          <div className="mt-3 text-xs text-muted">Created</div>
          <div className="mt-1">{fmtDateTime(ws.createdAt)}</div>
        </Card>
        {can.admin && (
          <Card className="border-danger/30">
            <CardHeader title="Danger zone" />
            <div className="p-4">
              <p className="mb-3 text-xs text-muted">Deleting a workspace removes its repositories' index, knowledge, agents and history.</p>
              <Button variant="danger" icon={<Trash2 className="size-3.5" />} onClick={() => setConfirmDelete(true)}>Delete workspace</Button>
            </div>
          </Card>
        )}
      </div>
      <ConfirmDialog
        open={confirmDelete}
        onClose={() => { setConfirmDelete(false); setDeleteName('') }}
        onConfirm={() => del.mutate()}
        loading={del.isPending}
        danger
        title={`Delete ${ws.name}?`}
        description="This permanently deletes everything in the workspace. This cannot be undone."
        confirmLabel="Delete workspace"
        confirmDisabled={deleteName !== ws.name}
      >
        <Field className="mt-4" label={<>Type <span className="font-mono">{ws.name}</span> to confirm</>}><Input value={deleteName} onChange={(e) => setDeleteName(e.target.value)} /></Field>
      </ConfirmDialog>
    </div>
  )
}

// ---------------------------------------------------------------- members

function MembersTab() {
  const { workspaceId, can, me } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  const [adding, setAdding] = useState(false)
  const [removing, setRemoving] = useState<MemberDto | null>(null)
  const members = useQuery({ queryKey: qk.area(workspaceId, 'members'), queryFn: () => workspacesApi.members(workspaceId) })
  const invalidate = () => void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'members') })
  const role = useMutation({
    mutationFn: ({ userId, r }: { userId: string; r: WorkspaceRole }) => workspacesApi.updateMember(workspaceId, userId, r),
    onSuccess: () => { invalidate(); toast({ title: 'Role updated', variant: 'success' }) },
  })
  const remove = useMutation({
    mutationFn: (userId: string) => workspacesApi.removeMember(workspaceId, userId),
    onSuccess: () => { invalidate(); setRemoving(null); toast({ title: 'Member removed', variant: 'success' }) },
  })
  return (
    <Card>
      <CardHeader title="Members" description="Viewer: read · Contributor: write knowledge · Maintainer: review & manage repositories · Admin: everything" actions={can.admin && <Button variant="primary" size="sm" icon={<Plus className="size-3.5" />} onClick={() => setAdding(true)}>Add member</Button>} />
      {members.isPending ? <div className="p-4"><SkeletonRows rows={4} /></div> : members.isError ? <ErrorState error={members.error} onRetry={() => void members.refetch()} /> : members.data.length === 0 ? (
        <EmptyState compact icon={<Users />} title="No members" />
      ) : (
        <Table>
          <THead><TR><TH>Member</TH><TH className="w-48">Role</TH><TH className="w-12" /></TR></THead>
          <TBody>
            {members.data.map((m) => (
              <TR key={m.userId}>
                <TD>
                  <div className="font-medium">{m.displayName || m.email}{m.userId === me.user.id && <span className="ml-1.5 text-xs text-muted">(you)</span>}</div>
                  <div className="text-xs text-muted">{m.email}</div>
                </TD>
                <TD>
                  {can.admin && m.userId !== me.user.id ? (
                    <Select value={m.role} onChange={(e) => role.mutate({ userId: m.userId, r: e.target.value as WorkspaceRole })} aria-label={`Role of ${m.email}`}>
                      {WORKSPACE_ROLES.map((r) => <option key={r} value={r}>{r}</option>)}
                    </Select>
                  ) : <Badge tone={m.role === 'Admin' ? 'accent' : 'neutral'}>{m.role}</Badge>}
                </TD>
                <TD>
                  {can.admin && m.userId !== me.user.id && <Button variant="ghost" size="icon-sm" aria-label={`Remove ${m.email}`} onClick={() => setRemoving(m)}><Trash2 className="size-3.5" /></Button>}
                </TD>
              </TR>
            ))}
          </TBody>
        </Table>
      )}
      <AddMemberDialog open={adding} onClose={() => setAdding(false)} />
      <ConfirmDialog open={!!removing} onClose={() => setRemoving(null)} onConfirm={() => removing && remove.mutate(removing.userId)} loading={remove.isPending} danger title={`Remove ${removing?.email}?`} description="They lose access to this workspace. Their user account is kept." confirmLabel="Remove" />
    </Card>
  )
}

function AddMemberDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const { workspaceId } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  const [email, setEmail] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [password, setPassword] = useState('')
  const [role, setRole] = useState<WorkspaceRole>('Contributor')
  const m = useMutation({
    mutationFn: () => workspacesApi.addMember(workspaceId, { email: email.trim(), displayName: displayName.trim() || null, password: password || null, role }),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'members') })
      toast({ title: `${email} added`, variant: 'success' })
      setEmail(''); setDisplayName(''); setPassword('')
      onClose()
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      title="Add member"
      description="Adds an existing user, or creates a new account when a password is provided."
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant="primary" loading={m.isPending} disabled={!email.trim() || (password.length > 0 && password.length < 8)} onClick={() => m.mutate()}>Add member</Button></>}
    >
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label="Email"><Input data-autofocus type="email" value={email} onChange={(e) => setEmail(e.target.value)} /></Field>
        <Field label="Role">
          <Select value={role} onChange={(e) => setRole(e.target.value as WorkspaceRole)}>{WORKSPACE_ROLES.map((r) => <option key={r} value={r}>{r}</option>)}</Select>
        </Field>
        <Field label="Display name" hint="For new accounts."><Input value={displayName} onChange={(e) => setDisplayName(e.target.value)} /></Field>
        <Field label="Initial password" hint="For new accounts (min. 8 characters)." error={password.length > 0 && password.length < 8 ? 'Too short' : undefined}><Input type="password" autoComplete="new-password" value={password} onChange={(e) => setPassword(e.target.value)} /></Field>
      </div>
    </Dialog>
  )
}

// ---------------------------------------------------------------- AI

function AiTab() {
  const qc = useQueryClient()
  const { toast } = useToast()
  const ai = useQuery({ queryKey: qk.aiSettings, queryFn: settingsApi.getAi })
  const [draft, setDraft] = useState<AiSettings | null>(null)
  const save = useMutation({
    mutationFn: (s: AiSettings) => settingsApi.saveAi(s),
    onSuccess: (s) => { qc.setQueryData(qk.aiSettings, s); setDraft(null); toast({ title: 'AI settings saved', variant: 'success' }) },
  })
  const value = draft ?? ai.data
  return (
    <div className="space-y-6">
      <AiUsage />
      {ai.isPending ? <SkeletonRows rows={5} /> : ai.isError ? <Card><ErrorState error={ai.error} onRetry={() => void ai.refetch()} /></Card> : value && (
        <>
          <div className="rounded-lg border border-border bg-surface-2 px-4 py-3 text-xs text-muted">
            Changing the embedding provider or model triggers re-embedding (backfill) — similarity search only compares vectors of the same model. External providers never receive source code unless a workspace explicitly allows it.
          </div>
          <AiSettingsEditor value={value} onChange={setDraft} canManageCredentials />
          <div className="sticky bottom-4 flex justify-end gap-2">
            {draft && <Button variant="ghost" onClick={() => setDraft(null)}>Discard</Button>}
            <Button variant="primary" loading={save.isPending} disabled={!draft} onClick={() => draft && save.mutate(draft)}>Save AI settings</Button>
          </div>
        </>
      )}
    </div>
  )
}

function AiUsage() {
  const [days, setDays] = useState(30)
  const usage = useQuery({ queryKey: qk.aiUsage(days), queryFn: () => settingsApi.aiUsage(days) })
  const series: SeriesDef[] = useMemo(() => {
    const byOp = new Map<string, { day: string; value: number }[]>()
    for (const d of usage.data?.daily ?? []) {
      const arr = byOp.get(d.operation) ?? []
      arr.push({ day: d.day, value: d.inputTokens + d.outputTokens })
      byOp.set(d.operation, arr)
    }
    const order = ['Embedding', 'Summarization', 'Extraction', 'Rerank']
    return [...byOp.entries()].sort((a, b) => order.indexOf(a[0]) - order.indexOf(b[0])).map(([op, points]) => ({ key: op, name: op, points }))
  }, [usage.data])
  const u = usage.data
  return (
    <div className="space-y-4">
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-4">
        <Stat label="Cost this month" icon={<Activity />} value={u ? fmtUsd(u.monthToDateCostUsd) : '—'} sub={u ? `of ${fmtUsd(u.monthlyBudgetUsd, 0)} budget` : undefined} tone={u && u.monthlyBudgetUsd > 0 && u.monthToDateCostUsd / u.monthlyBudgetUsd > 0.9 ? 'danger' : undefined} />
        <Stat label="Input tokens (month)" value={u ? fmtCompact(u.monthInputTokens) : '—'} />
        <Stat label="Output tokens (month)" value={u ? fmtCompact(u.monthOutputTokens) : '—'} />
        <Stat label="Cache hits" value={u ? fmtNumber(u.cacheHits) : '—'} sub="requests served from cache" />
      </div>
      <Card>
        <CardHeader
          title="Token usage by operation"
          description="Tokens per day (input + output)"
          actions={<Select className="w-28" value={days} onChange={(e) => setDays(Number(e.target.value))} aria-label="Range"><option value={7}>7 days</option><option value={30}>30 days</option><option value={90}>90 days</option></Select>}
        />
        <div className="p-3 pt-4">
          {usage.isPending ? <SkeletonRows rows={3} /> : usage.isError ? <ErrorState error={usage.error} /> : series.length === 0 ? (
            <div className="flex h-[200px] items-center justify-center text-xs text-muted">No AI usage recorded in this period.</div>
          ) : <BarChartView series={series} height={220} />}
        </div>
      </Card>
    </div>
  )
}

// ---------------------------------------------------------------- credentials

function CredentialsTab() {
  const qc = useQueryClient()
  const { toast } = useToast()
  const [kind, setKind] = useState<CredentialKind | null>(null)
  const [deleting, setDeleting] = useState<string | null>(null)
  const creds = useQuery({ queryKey: qk.credentials, queryFn: credentialsApi.list })
  const del = useMutation({
    mutationFn: (id: string) => credentialsApi.remove(id),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: qk.credentials }); setDeleting(null); toast({ title: 'Credential deleted', variant: 'success' }) },
  })
  return (
    <Card>
      <CardHeader
        title="Credentials"
        description="Encrypted secrets for git hosts and AI providers. Values are write-only."
        actions={
          <div className="flex gap-2">
            {CREDENTIAL_KINDS.filter((k) => k !== 'WebhookSecret').map((k) => (
              <Button key={k} size="sm" icon={<Plus className="size-3.5" />} onClick={() => setKind(k)}>{k === 'GitToken' ? 'Git token' : 'AI API key'}</Button>
            ))}
          </div>
        }
      />
      {creds.isPending ? <div className="p-4"><SkeletonRows rows={3} /></div> : creds.isError ? <ErrorState error={creds.error} onRetry={() => void creds.refetch()} /> : creds.data.length === 0 ? (
        <EmptyState compact icon={<KeyRound />} title="No stored credentials" description="Add a git token for private repositories or an API key for an AI provider." />
      ) : (
        <Table>
          <THead><TR><TH>Name</TH><TH>Kind</TH><TH>Value</TH><TH>Scope</TH><TH>Created</TH><TH className="w-12" /></TR></THead>
          <TBody>
            {creds.data.map((c) => (
              <TR key={c.id}>
                <TD className="font-medium">{c.name}</TD>
                <TD><Badge tone="outline">{humanize(c.kind)}</Badge></TD>
                <TD className="font-mono text-xs text-muted">{c.hint}</TD>
                <TD className="text-xs text-muted">{c.workspaceId ? 'Workspace' : 'Global'}</TD>
                <TD className="text-xs text-muted">{fmtRelative(c.createdAt)}</TD>
                <TD><Button variant="ghost" size="icon-sm" aria-label={`Delete ${c.name}`} onClick={() => setDeleting(c.id)}><Trash2 className="size-3.5" /></Button></TD>
              </TR>
            ))}
          </TBody>
        </Table>
      )}
      {kind && <NewCredentialDialog open kind={kind} onClose={() => setKind(null)} />}
      <ConfirmDialog open={!!deleting} onClose={() => setDeleting(null)} onConfirm={() => deleting && del.mutate(deleting)} loading={del.isPending} danger title="Delete credential?" description="Repositories or AI providers using it will fail to authenticate until reconfigured." confirmLabel="Delete" />
    </Card>
  )
}

// ---------------------------------------------------------------- audit

function AuditTab() {
  const { workspaceId } = useWorkspace()
  const [limit, setLimit] = useState(100)
  const audit = useQuery({ queryKey: [...qk.area(workspaceId, 'audit'), limit], queryFn: () => workspacesApi.audit(workspaceId, limit) })
  return (
    <Card>
      <CardHeader title="Audit log" description="Security-relevant actions by users, agents and the system." actions={<Select className="w-28" value={limit} onChange={(e) => setLimit(Number(e.target.value))} aria-label="Limit"><option value={100}>100</option><option value={250}>250</option><option value={500}>500</option></Select>} />
      {audit.isPending ? <div className="p-4"><SkeletonRows rows={6} /></div> : audit.isError ? <ErrorState error={audit.error} onRetry={() => void audit.refetch()} /> : audit.data.length === 0 ? (
        <EmptyState compact icon={<ScrollText />} title="No audit entries yet" />
      ) : (
        <Table>
          <THead><TR><TH>When</TH><TH>Actor</TH><TH>Action</TH><TH>Target</TH><TH>Details</TH></TR></THead>
          <TBody>
            {audit.data.map((a) => (
              <TR key={a.id}>
                <TD className="text-xs whitespace-nowrap text-muted" title={fmtDateTime(a.createdAt)}>{fmtRelative(a.createdAt)}</TD>
                <TD className="text-xs"><span className="font-medium">{a.actor}</span> <span className="text-subtle">({humanize(String(a.actorType))})</span></TD>
                <TD><code className="font-mono text-xs">{a.action}</code></TD>
                <TD className="text-xs text-muted">{a.targetType}{a.targetId && <span className="ml-1 font-mono text-[11px] text-subtle">{a.targetId.slice(0, 8)}</span>}</TD>
                <TD className="max-w-[360px] truncate font-mono text-[11px] text-muted" title={typeof a.details === 'string' ? a.details : JSON.stringify(a.details)}>
                  {a.details == null ? '' : typeof a.details === 'string' ? a.details : JSON.stringify(a.details)}
                </TD>
              </TR>
            ))}
          </TBody>
        </Table>
      )}
    </Card>
  )
}

// ---------------------------------------------------------------- system

function SystemTab() {
  const info = useQuery({ queryKey: qk.systemInfo, queryFn: systemApi.info })
  const health = useQuery({
    queryKey: ['health-ready'],
    queryFn: async () => {
      const res = await fetch('/health/ready', { credentials: 'include' })
      return { ok: res.ok, status: res.status }
    },
    refetchInterval: 30_000,
  })
  if (info.isPending) return <SkeletonRows rows={5} />
  if (info.isError) return <Card><ErrorState error={info.error} onRetry={() => void info.refetch()} /></Card>
  const i = info.data
  return (
    <div className="grid gap-4 lg:grid-cols-2">
      <Card>
        <CardHeader title="Instance" />
        <dl className="divide-y divide-border text-[13px]">
          {[
            ['Version', <span className="font-mono">{i.version}</span>],
            ['Public URL', <span className="font-mono">{i.publicUrl}</span>],
            ['Background workers', i.workersEnabled ? <Badge tone="success" dot>enabled in API</Badge> : <Badge tone="neutral">separate worker process</Badge>],
            ['Database', health.isPending ? '…' : health.data?.ok ? <Badge tone="success" dot>ready</Badge> : <Badge tone="danger" dot>unavailable ({health.data?.status ?? 'error'})</Badge>],
          ].map(([k, v], idx) => (
            <div key={idx} className="grid grid-cols-[160px_1fr] gap-3 px-4 py-2.5"><dt className="text-muted">{k}</dt><dd className="min-w-0 truncate">{v}</dd></div>
          ))}
        </dl>
      </Card>
      <Card>
        <CardHeader title="MCP endpoints" description="How agents connect" />
        <div className="space-y-3 p-4">
          <div><div className="mb-1 text-xs text-muted">Streamable HTTP</div><SecretField value={i.mcpUrl} /></div>
          <div><div className="mb-1 text-xs text-muted">stdio command</div><SecretField value={i.stdioCommand} /></div>
          <p className="text-xs text-muted">Create a per-agent key in Agents to get ready-to-paste Claude Code and Codex CLI commands.</p>
        </div>
      </Card>
    </div>
  )
}
