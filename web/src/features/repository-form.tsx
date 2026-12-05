import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ChevronDown, FolderOpen, GitBranch, Globe, Sparkles } from 'lucide-react'
import { repositoriesApi } from '@/api/repositories'
import { credentialsApi } from '@/api/settings'
import { qk } from '@/api/keys'
import {
  DEFAULT_INDEXING_POLICY, type CreateRepositoryRequest, type IndexingPolicy, type RepositoryProvider, type RepositorySummaryDto,
} from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Button, Dialog, Field, Input, Select, Switch, Tabs, Textarea, useToast } from '@/components/ui'
import { cn, splitList } from '@/lib/utils'

export const DEMO_REPOSITORIES = ['storefront-web', 'orders-api', 'catalog-service', 'billing-worker'] as const

const providerMeta: Record<RepositoryProvider, { label: string; sourceLabel: string; placeholder: string; hint: string }> = {
  Local: {
    label: 'Local path',
    sourceLabel: 'Path',
    placeholder: '/repos/orders-api',
    hint: 'An absolute path inside the container. The host folder mounted at /repos is read-only; plain folders work (git is optional).',
  },
  GitHub: { label: 'GitHub', sourceLabel: 'Repository URL', placeholder: 'https://github.com/acme/orders-api', hint: 'Public or private. Private repos need a token with read access to contents.' },
  AzureDevOps: { label: 'Azure DevOps', sourceLabel: 'Repository URL', placeholder: 'https://dev.azure.com/acme/Shop/_git/orders-api', hint: 'Use a PAT with Code (Read) scope for private projects.' },
  Git: { label: 'Git URL', sourceLabel: 'Clone URL', placeholder: 'https://git.example.com/team/orders-api.git', hint: 'Any HTTPS git remote. Provide a token if the remote requires authentication.' },
}

export function deriveName(source: string): string {
  const s = source.trim().replace(/[/\\]+$/, '').replace(/\.git$/, '')
  const last = s.split(/[/\\]/).pop() ?? ''
  return last.replace(/[^A-Za-z0-9._-]/g, '-')
}

export interface RepositoryFormValue {
  name: string
  nameTouched: boolean
  provider: RepositoryProvider
  source: string
  branch: string
  token: string
  credentialId: string
  policy: IndexingPolicy
}

export const emptyRepositoryForm = (): RepositoryFormValue => ({
  name: '', nameTouched: false, provider: 'Local', source: '', branch: '', token: '', credentialId: '', policy: { ...DEFAULT_INDEXING_POLICY },
})

export function toCreateRequest(v: RepositoryFormValue): CreateRepositoryRequest {
  return {
    name: v.name.trim() || deriveName(v.source),
    provider: v.provider,
    source: v.source.trim(),
    branch: v.branch.trim() || null,
    token: v.provider !== 'Local' && v.token ? v.token : null,
    credentialId: v.provider !== 'Local' && v.credentialId ? v.credentialId : null,
    policy: v.policy,
  }
}

/** Indexing policy editor (shared by add dialog and repository settings). */
export function PolicyEditor({ value, onChange }: { value: IndexingPolicy; onChange: (p: IndexingPolicy) => void }) {
  const set = <K extends keyof IndexingPolicy>(k: K, v: IndexingPolicy[K]) => onChange({ ...value, [k]: v })
  return (
    <div className="space-y-4">
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label="Include globs" hint="One per line. Empty = all supported files.">
          <Textarea rows={4} className="font-mono text-xs" value={value.includeGlobs.join('\n')} onChange={(e) => set('includeGlobs', splitList(e.target.value))} placeholder="src/**" />
        </Field>
        <Field label="Exclude globs" hint="One per line.">
          <Textarea rows={4} className="font-mono text-xs" value={value.excludeGlobs.join('\n')} onChange={(e) => set('excludeGlobs', splitList(e.target.value))} />
        </Field>
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label="Max file size (KB)">
          <Input type="number" min={1} value={value.maxFileSizeKb} onChange={(e) => set('maxFileSizeKb', Number(e.target.value) || 1)} />
        </Field>
        <Field label="Sync interval (minutes)" hint={value.autoSync ? 'Polls for new commits/changes.' : 'Auto sync is off.'}>
          <Input type="number" min={1} disabled={!value.autoSync} value={value.syncIntervalMinutes} onChange={(e) => set('syncIntervalMinutes', Number(e.target.value) || 1)} />
        </Field>
      </div>
      <div className="space-y-3 rounded-lg border border-border p-3">
        <Switch checked={value.autoSync} onChange={(v) => set('autoSync', v)} label="Auto sync" description="Periodically detect changes and incrementally re-index." />
        <Switch checked={value.secretDetection} onChange={(v) => set('secretDetection', v)} label="Secret detection" description="Redact credentials and keys before anything is stored or embedded." />
        <Switch checked={value.aiSummaries} onChange={(v) => set('aiSummaries', v)} label="AI summaries" description="Summarize files and symbols with the configured LLM (only if a summarization provider is set and allowed)." />
      </div>
    </div>
  )
}

export function RepositoryForm({ value, onChange, compact }: { value: RepositoryFormValue; onChange: (v: RepositoryFormValue) => void; compact?: boolean }) {
  const { can } = useWorkspace()
  const [advanced, setAdvanced] = useState(false)
  const credentials = useQuery({ queryKey: qk.credentials, queryFn: credentialsApi.list, enabled: can.systemAdmin && value.provider !== 'Local', retry: false })
  const meta = providerMeta[value.provider]
  const set = (patch: Partial<RepositoryFormValue>) => onChange({ ...value, ...patch })
  const gitCreds = (credentials.data ?? []).filter((c) => c.kind === 'GitToken')

  return (
    <div className="space-y-4">
      <Tabs
        variant="pill"
        value={value.provider}
        onChange={(p) => set({ provider: p })}
        items={[
          { value: 'Local', label: 'Local', icon: <FolderOpen className="size-3.5" /> },
          { value: 'GitHub', label: 'GitHub', icon: <GitBranch className="size-3.5" /> },
          { value: 'AzureDevOps', label: 'Azure DevOps', icon: <Globe className="size-3.5" /> },
          { value: 'Git', label: 'Git URL', icon: <GitBranch className="size-3.5" /> },
        ]}
      />
      <Field label={meta.sourceLabel} hint={meta.hint}>
        <Input
          data-autofocus
          className="font-mono"
          value={value.source}
          placeholder={meta.placeholder}
          onChange={(e) => set({ source: e.target.value, name: value.nameTouched ? value.name : deriveName(e.target.value) })}
        />
      </Field>
      <div className={cn('grid gap-4', !compact && 'sm:grid-cols-2')}>
        <Field label="Name" hint="Used by agents to refer to this repository.">
          <Input value={value.name} onChange={(e) => set({ name: e.target.value, nameTouched: true })} placeholder="orders-api" />
        </Field>
        <Field label="Branch" hint="Leave empty for the default branch.">
          <Input value={value.branch} onChange={(e) => set({ branch: e.target.value })} placeholder="main" />
        </Field>
      </div>
      {value.provider !== 'Local' && (
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Access token" hint="Stored encrypted. Optional for public repositories.">
            <Input type="password" autoComplete="off" value={value.token} onChange={(e) => set({ token: e.target.value, credentialId: '' })} placeholder="ghp_… / PAT" />
          </Field>
          {can.systemAdmin && gitCreds.length > 0 && (
            <Field label="…or a stored credential">
              <Select value={value.credentialId} onChange={(e) => set({ credentialId: e.target.value, token: '' })}>
                <option value="">None</option>
                {gitCreds.map((c) => <option key={c.id} value={c.id}>{c.name} ({c.hint})</option>)}
              </Select>
            </Field>
          )}
        </div>
      )}
      <div className="rounded-lg border border-border">
        <button type="button" className="flex w-full items-center justify-between px-3 py-2.5 text-left text-[13px] font-medium text-fg" onClick={() => setAdvanced((a) => !a)} aria-expanded={advanced}>
          Indexing policy
          <span className="flex items-center gap-2 text-xs font-normal text-muted">
            {value.policy.autoSync ? `auto sync every ${value.policy.syncIntervalMinutes} min` : 'manual sync'} · max {value.policy.maxFileSizeKb} KB
            <ChevronDown className={cn('size-4 transition-transform', advanced && 'rotate-180')} />
          </span>
        </button>
        {advanced && <div className="border-t border-border p-3"><PolicyEditor value={value.policy} onChange={(policy) => set({ policy })} /></div>}
      </div>
    </div>
  )
}

export function AddRepositoryDialog({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated?: (r: RepositorySummaryDto) => void }) {
  const { workspaceId } = useWorkspace()
  const [form, setForm] = useState(emptyRepositoryForm)
  const qc = useQueryClient()
  const { toast } = useToast()
  const create = useMutation({
    mutationFn: () => repositoriesApi.create(workspaceId, toCreateRequest(form)),
    onSuccess: (repo) => {
      void qc.invalidateQueries({ queryKey: ['ws', workspaceId] })
      toast({ title: `Registered ${repo.name}`, description: 'A full index job has been queued.', variant: 'success' })
      setForm(emptyRepositoryForm())
      onClose()
      onCreated?.(repo)
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      size="lg"
      title="Add repository"
      description="ContextColony reads repository content only — it never runs build scripts, package managers or hooks."
      footer={
        <>
          <Button variant="ghost" onClick={onClose}>Cancel</Button>
          <Button variant="primary" loading={create.isPending} disabled={!form.source.trim()} onClick={() => create.mutate()}>Add & index</Button>
        </>
      }
    >
      <RepositoryForm value={form} onChange={setForm} />
    </Dialog>
  )
}

/** Registers the bundled example ecosystem (skips names that already exist). */
export function useAddDemoEcosystem() {
  const { workspaceId } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  return useMutation({
    mutationFn: async () => {
      const existing = new Set((await repositoriesApi.list(workspaceId)).map((r) => r.name.toLowerCase()))
      const created: RepositorySummaryDto[] = []
      for (const name of DEMO_REPOSITORIES) {
        if (existing.has(name)) continue
        created.push(await repositoriesApi.create(workspaceId, { name, provider: 'Local', source: `/repos/${name}`, policy: DEFAULT_INDEXING_POLICY }))
      }
      return created
    },
    onSuccess: (created) => {
      void qc.invalidateQueries({ queryKey: ['ws', workspaceId] })
      toast({
        title: created.length ? `Added ${created.length} demo repositories` : 'Demo ecosystem already registered',
        description: created.length ? 'Indexing has started — watch progress live.' : undefined,
        variant: 'success',
      })
    },
    onError: () => void qc.invalidateQueries({ queryKey: ['ws', workspaceId, 'repositories'] }),
  })
}

export function DemoEcosystemCard({ onAdded }: { onAdded?: () => void }) {
  const demo = useAddDemoEcosystem()
  return (
    <div className="flex flex-col gap-3 rounded-xl border border-dashed border-border-strong bg-surface-2/50 p-4 sm:flex-row sm:items-center">
      <div className="flex size-9 shrink-0 items-center justify-center rounded-lg bg-accent-soft text-accent"><Sparkles className="size-4" /></div>
      <div className="min-w-0 flex-1">
        <div className="text-[13px] font-medium">Try the bundled demo ecosystem</div>
        <div className="mt-0.5 text-xs text-muted">
          Four small polyglot services ({DEMO_REPOSITORIES.map((n) => `/repos/${n}`).join(', ')}) that call each other over HTTP, share a database and a message topic.
        </div>
      </div>
      <Button variant="primary" loading={demo.isPending} onClick={() => demo.mutate(undefined, { onSuccess: () => onAdded?.() })}>Add demo ecosystem</Button>
    </div>
  )
}
