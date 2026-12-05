import { useState, type ReactNode } from 'react'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient, keepPreviousData } from '@tanstack/react-query'
import {
  AlertTriangle, ArrowLeft, ArrowRight, Boxes, Database, FileCode2, FolderGit2, GitBranch, KeyRound, Network, Package, Play, Plug, RefreshCw, Search, Settings2, ShieldAlert, Trash2, Webhook, Workflow,
} from 'lucide-react'
import { jobsApi, repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import { SYMBOL_KINDS, type IndexingPolicy, type RepositoryDetailDto, type SymbolKind, type WebhookSecretDto } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import {
  Badge, Button, Card, CardHeader, CodeBlock, ConfirmDialog, Dialog, EmptyState, ErrorState, Field, Input, Pagination, SecretField, Select, Skeleton, SkeletonRows, Table, Tabs, TBody, TD, TH, THead, TR, useToast,
} from '@/components/ui'
import { JobRow, LanguagesBar, PageHeader, RepoStatusBadge } from '@/components/domain'
import { PolicyEditor } from '@/features/repository-form'
import { useDebounced } from '@/lib/hooks'
import { fmtBytes, fmtNumber, fmtRelative, humanize, shortSha } from '@/lib/utils'

type Tab = 'summary' | 'code' | 'relationships' | 'jobs' | 'settings'

export default function RepositoryDetail() {
  const { id = '' } = useParams()
  const { workspaceId, can } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const tab = (params.get('tab') as Tab) || 'summary'
  const setTab = (t: Tab) => setParams(t === 'summary' ? {} : { tab: t }, { replace: true })
  const qc = useQueryClient()
  const { toast } = useToast()
  const detail = useQuery({ queryKey: [...qk.area(workspaceId, 'repository'), id], queryFn: () => repositoriesApi.get(workspaceId, id) })

  const sync = useMutation({
    mutationFn: () => repositoriesApi.sync(workspaceId, id),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['ws', workspaceId] }); toast({ title: 'Incremental sync queued', variant: 'success' }) },
  })

  if (detail.isPending) return <div className="space-y-4"><Skeleton className="h-14 w-1/2" /><SkeletonRows rows={6} /></div>
  if (detail.isError) return <Card><ErrorState error={detail.error} onRetry={() => void detail.refetch()} /></Card>
  const d = detail.data
  const r = d.repository
  const busy = r.status === 'Syncing' || r.status === 'Indexing'

  return (
    <>
      <Link to="/repositories" className="mb-3 inline-flex items-center gap-1 text-xs text-muted hover:text-fg"><ArrowLeft className="size-3.5" /> Repositories</Link>
      <PageHeader
        icon={<FolderGit2 />}
        title={<span className="flex items-center gap-2.5">{r.name} <RepoStatusBadge status={r.status} /></span>}
        description={
          <span className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <Badge tone="outline">{humanize(r.provider)}</Badge>
            <span className="font-mono">{r.source}</span>
            <span className="inline-flex items-center gap-1"><GitBranch className="size-3" />{r.branch || 'default'}{r.lastIndexedCommit && <> @ <span className="font-mono">{shortSha(r.lastIndexedCommit)}</span></>}</span>
            <span>indexed {fmtRelative(r.lastIndexedAt)}</span>
          </span>
        }
        actions={
          <>
            <Link to={`/graph?repositoryId=${r.id}`}><Button icon={<Network className="size-3.5" />}>View in graph</Button></Link>
            {can.contribute && <Button variant="primary" icon={<RefreshCw className={busy ? 'size-3.5 animate-spin' : 'size-3.5'} />} loading={sync.isPending} onClick={() => sync.mutate()}>Sync now</Button>}
          </>
        }
      />
      {r.lastError && (
        <div className="mb-4 flex items-start gap-2 rounded-lg border border-danger/30 bg-danger-soft px-3 py-2.5 text-[13px] text-danger">
          <AlertTriangle className="mt-0.5 size-4 shrink-0" /><span className="break-words">{r.lastError}</span>
        </div>
      )}
      <Tabs
        className="mb-5"
        value={tab}
        onChange={setTab}
        items={[
          { value: 'summary', label: 'Summary' },
          { value: 'code', label: 'Files & symbols', count: r.fileCount },
          { value: 'relationships', label: 'Relationships', count: d.relationships.length },
          { value: 'jobs', label: 'Jobs' },
          ...(can.review ? [{ value: 'settings' as const, label: 'Settings' }] : []),
        ]}
      />
      {tab === 'summary' && <SummaryTab d={d} />}
      {tab === 'code' && <CodeTab repoId={id} />}
      {tab === 'relationships' && <RelationshipsTab d={d} />}
      {tab === 'jobs' && <JobsTab repoId={id} />}
      {tab === 'settings' && can.review && <SettingsTab d={d} />}
    </>
  )
}

function ListBlock({ title, icon, items, mono, empty = 'None detected' }: { title: string; icon: ReactNode; items: string[]; mono?: boolean; empty?: string }) {
  return (
    <Card>
      <CardHeader title={title} icon={icon} actions={<span className="text-xs text-subtle tabular-nums">{items.length}</span>} />
      {items.length === 0 ? <div className="px-4 py-4 text-xs text-subtle">{empty}</div> : (
        <ul className="max-h-56 space-y-1 overflow-y-auto px-4 py-3">
          {items.map((x) => <li key={x} className={mono ? 'truncate font-mono text-xs text-fg' : 'truncate text-[13px]'} title={x}>{x}</li>)}
        </ul>
      )}
    </Card>
  )
}

function SummaryTab({ d }: { d: RepositoryDetailDto }) {
  const p = d.profile
  const r = d.repository
  return (
    <div className="space-y-4">
      <div className="grid gap-4 lg:grid-cols-3">
        <Card className="lg:col-span-2">
          <CardHeader title="Profile" description="Auto-discovered from code, manifests and docs" />
          <div className="space-y-4 p-4">
            <div>
              <div className="text-xs font-medium text-muted">Purpose</div>
              <p className="mt-1 text-[13.5px]">{p.purpose ?? r.purpose ?? <span className="text-subtle">Not determined yet.</span>}</p>
            </div>
            {(p.summary ?? r.summary) && (
              <div>
                <div className="text-xs font-medium text-muted">Summary</div>
                <p className="mt-1 text-[13px] whitespace-pre-line text-fg">{p.summary ?? r.summary}</p>
              </div>
            )}
            <div className="flex flex-wrap gap-6">
              <div><div className="text-xs text-muted">Architecture</div><div className="mt-0.5 text-[13px] font-medium">{p.architectureStyle ?? '—'}</div></div>
              <div><div className="text-xs text-muted">Endpoints</div><div className="mt-0.5 text-[13px] font-medium tabular-nums">{fmtNumber(p.endpointCount)}</div></div>
              <div><div className="text-xs text-muted">Files</div><div className="mt-0.5 text-[13px] font-medium tabular-nums">{fmtNumber(r.fileCount)}</div></div>
              <div><div className="text-xs text-muted">Symbols</div><div className="mt-0.5 text-[13px] font-medium tabular-nums">{fmtNumber(r.symbolCount)}</div></div>
              <div><div className="text-xs text-muted">Dockerfile</div><div className="mt-0.5 text-[13px] font-medium">{p.hasDockerfile ? 'Yes' : 'No'}</div></div>
            </div>
            <div>
              <div className="mb-1.5 text-xs font-medium text-muted">Languages</div>
              <LanguagesBar languages={Object.keys(p.languages ?? {}).length ? p.languages : r.languages} showLegend max={8} />
            </div>
            {(p.frameworks.length > 0 || r.frameworks.length > 0) && (
              <div>
                <div className="mb-1.5 text-xs font-medium text-muted">Frameworks</div>
                <div className="flex flex-wrap gap-1.5">{(p.frameworks.length ? p.frameworks : r.frameworks).map((f) => <Badge key={f} tone="accent">{f}</Badge>)}</div>
              </div>
            )}
          </div>
        </Card>
        <Card>
          <CardHeader title="README" icon={<FileCode2 className="size-4" />} />
          <div className="max-h-80 space-y-1.5 overflow-y-auto p-4 text-[13px] text-muted">
            {p.readme.length ? p.readme.map((l, i) => <p key={i}>{l}</p>) : <span className="text-subtle">No README found.</span>}
          </div>
        </Card>
      </div>
      <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
        <ListBlock title="Entry points" icon={<Play className="size-4" />} items={p.entryPoints} mono />
        <ListBlock title="Configuration files" icon={<Settings2 className="size-4" />} items={p.configFiles} mono />
        <ListBlock title="Databases" icon={<Database className="size-4" />} items={p.databases} />
        <ListBlock title="External integrations" icon={<Plug className="size-4" />} items={p.externalIntegrations} />
        <ListBlock title="Package dependencies" icon={<Package className="size-4" />} items={p.packages} mono />
        <ListBlock title="Packages provided" icon={<Boxes className="size-4" />} items={p.providesPackages} mono empty="This repository doesn't publish packages." />
      </div>
    </div>
  )
}

function CodeTab({ repoId }: { repoId: string }) {
  const [mode, setMode] = useState<'files' | 'symbols'>('files')
  return (
    <div className="space-y-3">
      <Tabs variant="pill" className="w-fit" value={mode} onChange={setMode} items={[{ value: 'files', label: 'Files' }, { value: 'symbols', label: 'Symbols' }]} />
      {mode === 'files' ? <FilesTable repoId={repoId} /> : <SymbolsTable repoId={repoId} />}
    </div>
  )
}

function FilesTable({ repoId }: { repoId: string }) {
  const { workspaceId } = useWorkspace()
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const q = useDebounced(search)
  const files = useQuery({
    queryKey: [...qk.area(workspaceId, 'repository'), repoId, 'files', q, page],
    queryFn: () => repositoriesApi.files(workspaceId, repoId, { search: q || undefined, page, pageSize: 50 }),
    placeholderData: keepPreviousData,
  })
  return (
    <Card>
      <div className="border-b border-border p-3">
        <Input icon={<Search className="size-3.5" />} className="max-w-sm" placeholder="Search paths…" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1) }} />
      </div>
      {files.isPending ? <div className="p-4"><SkeletonRows rows={8} /></div> : files.isError ? <ErrorState error={files.error} onRetry={() => void files.refetch()} /> : files.data.items.length === 0 ? (
        <EmptyState compact icon={<FileCode2 />} title={q ? 'No matching files' : 'No files indexed yet'} description={q ? undefined : 'Files appear once indexing completes.'} />
      ) : (
        <>
          <Table>
            <THead><TR><TH>Path</TH><TH>Language</TH><TH className="text-right">Lines</TH><TH className="text-right">Size</TH><TH>Commit</TH><TH>Indexed</TH></TR></THead>
            <TBody>
              {files.data.items.map((f) => (
                <TR key={f.id}>
                  <TD className="max-w-[480px]">
                    <div className="flex items-center gap-1.5">
                      <span className="truncate font-mono text-xs" title={f.path}>{f.path}</span>
                      {f.secretsRedacted && <Badge tone="warning" title="Secrets were redacted before storage"><ShieldAlert className="size-3" />redacted</Badge>}
                    </div>
                  </TD>
                  <TD className="text-xs text-muted">{f.language}</TD>
                  <TD className="text-right text-xs tabular-nums">{fmtNumber(f.lineCount)}</TD>
                  <TD className="text-right text-xs text-muted tabular-nums">{fmtBytes(f.sizeBytes)}</TD>
                  <TD className="font-mono text-xs text-muted">{shortSha(f.commitSha)}</TD>
                  <TD className="text-xs whitespace-nowrap text-muted">{fmtRelative(f.indexedAt)}</TD>
                </TR>
              ))}
            </TBody>
          </Table>
          <Pagination page={files.data.page} pageSize={files.data.pageSize} total={files.data.total} onPage={setPage} />
        </>
      )}
    </Card>
  )
}

function SymbolsTable({ repoId }: { repoId: string }) {
  const { workspaceId } = useWorkspace()
  const [search, setSearch] = useState('')
  const [kind, setKind] = useState<SymbolKind | ''>('')
  const [page, setPage] = useState(1)
  const q = useDebounced(search)
  const symbols = useQuery({
    queryKey: [...qk.area(workspaceId, 'repository'), repoId, 'symbols', q, kind, page],
    queryFn: () => repositoriesApi.symbols(workspaceId, repoId, { search: q || undefined, kind, page, pageSize: 50 }),
    placeholderData: keepPreviousData,
  })
  return (
    <Card>
      <div className="flex flex-wrap gap-2 border-b border-border p-3">
        <Input icon={<Search className="size-3.5" />} className="w-full max-w-sm" placeholder="Search symbols…" value={search} onChange={(e) => { setSearch(e.target.value); setPage(1) }} />
        <Select className="w-48" value={kind} onChange={(e) => { setKind(e.target.value as SymbolKind | ''); setPage(1) }} aria-label="Symbol kind">
          <option value="">All kinds</option>
          {SYMBOL_KINDS.map((k) => <option key={k} value={k}>{humanize(k)}</option>)}
        </Select>
      </div>
      {symbols.isPending ? <div className="p-4"><SkeletonRows rows={8} /></div> : symbols.isError ? <ErrorState error={symbols.error} onRetry={() => void symbols.refetch()} /> : symbols.data.items.length === 0 ? (
        <EmptyState compact icon={<Workflow />} title="No symbols found" />
      ) : (
        <>
          <Table>
            <THead><TR><TH>Symbol</TH><TH>Kind</TH><TH>Location</TH></TR></THead>
            <TBody>
              {symbols.data.items.map((s) => (
                <TR key={s.id}>
                  <TD className="max-w-[520px]">
                    <div className="truncate font-mono text-xs font-medium text-fg" title={s.fullyQualifiedName}>{s.name}</div>
                    {s.signature && <div className="truncate font-mono text-[11px] text-muted" title={s.signature}>{s.signature}</div>}
                  </TD>
                  <TD><Badge tone="outline">{humanize(s.kind)}</Badge></TD>
                  <TD className="font-mono text-xs text-muted">{s.filePath}:{s.startLine}{s.endLine > s.startLine ? `-${s.endLine}` : ''}</TD>
                </TR>
              ))}
            </TBody>
          </Table>
          <Pagination page={symbols.data.page} pageSize={symbols.data.pageSize} total={symbols.data.total} onPage={setPage} />
        </>
      )}
    </Card>
  )
}

function RelationshipsTab({ d }: { d: RepositoryDetailDto }) {
  const id = d.repository.id
  if (d.relationships.length === 0) {
    return <Card><EmptyState icon={<Network />} title="No cross-repository relationships yet" description="Relationships are discovered when repositories call each other's endpoints, share tables or topics, or depend on each other's packages." /></Card>
  }
  return (
    <Card>
      <Table>
        <THead><TR><TH>Direction</TH><TH>Repository</TH><TH>Kind</TH><TH>Via</TH><TH>Confidence</TH><TH>Evidence</TH></TR></THead>
        <TBody>
          {d.relationships.map((rel, i) => {
            const outgoing = rel.sourceRepositoryId === id
            const otherId = outgoing ? rel.targetRepositoryId : rel.sourceRepositoryId
            const otherName = outgoing ? rel.targetRepositoryName : rel.sourceRepositoryName
            return (
              <TR key={i}>
                <TD><Badge tone={outgoing ? 'accent' : 'info'}>{outgoing ? <>depends on <ArrowRight className="size-3" /></> : 'used by'}</Badge></TD>
                <TD><Link className="font-medium hover:underline" to={`/repositories/${otherId}`}>{otherName}</Link></TD>
                <TD className="text-xs">{humanize(rel.kind)}</TD>
                <TD className="max-w-[260px] truncate font-mono text-xs text-muted" title={rel.via}>{rel.via}</TD>
                <TD className="text-xs tabular-nums">{Math.round(rel.confidence * 100)}%</TD>
                <TD className="max-w-[320px] text-xs text-muted">
                  {rel.evidence.slice(0, 2).map((e) => <div key={e} className="truncate font-mono" title={e}>{e}</div>)}
                  {rel.evidence.length > 2 && <div className="text-subtle">+{rel.evidence.length - 2} more</div>}
                </TD>
              </TR>
            )
          })}
        </TBody>
      </Table>
    </Card>
  )
}

function JobsTab({ repoId }: { repoId: string }) {
  const { workspaceId, can } = useWorkspace()
  const qc = useQueryClient()
  const jobs = useQuery({ queryKey: [...qk.area(workspaceId, 'jobs'), 'repo', repoId], queryFn: () => jobsApi.list(workspaceId, { repositoryId: repoId, limit: 50 }) })
  const cancel = useMutation({ mutationFn: (id: string) => jobsApi.cancel(workspaceId, id), onSuccess: () => void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'jobs') }) })
  if (jobs.isPending) return <SkeletonRows rows={5} />
  if (jobs.isError) return <Card><ErrorState error={jobs.error} onRetry={() => void jobs.refetch()} /></Card>
  if (jobs.data.length === 0) return <Card><EmptyState compact title="No jobs yet" /></Card>
  return (
    <Card className="divide-y divide-border">
      {jobs.data.map((j) => (
        <JobRow
          key={j.id}
          job={j}
          showRepo={false}
          action={can.contribute && (j.status === 'Queued' || j.status === 'Running') ? (
            <Button size="xs" variant="ghost" loading={cancel.isPending && cancel.variables === j.id} onClick={() => cancel.mutate(j.id)}>Cancel</Button>
          ) : undefined}
        />
      ))}
    </Card>
  )
}

function SettingsTab({ d }: { d: RepositoryDetailDto }) {
  const r = d.repository
  const { workspaceId, can } = useWorkspace()
  const qc = useQueryClient()
  const navigate = useNavigate()
  const { toast } = useToast()
  const [branch, setBranch] = useState(r.branch)
  const [policy, setPolicy] = useState<IndexingPolicy>(d.policy)
  const [token, setToken] = useState('')
  const [secret, setSecret] = useState<WebhookSecretDto | null>(null)
  const [confirm, setConfirm] = useState<'reindex' | 'delete' | null>(null)
  const [deleteName, setDeleteName] = useState('')
  const invalidate = () => void qc.invalidateQueries({ queryKey: ['ws', workspaceId] })

  const save = useMutation({
    mutationFn: () => repositoriesApi.update(workspaceId, r.id, { branch: branch.trim() || null, policy, token: token || null }),
    onSuccess: () => { invalidate(); setToken(''); toast({ title: 'Repository settings saved', variant: 'success' }) },
  })
  const webhook = useMutation({ mutationFn: () => repositoriesApi.webhookSecret(workspaceId, r.id), onSuccess: (s) => { setSecret(s); invalidate() } })
  const reindex = useMutation({
    mutationFn: () => repositoriesApi.reindex(workspaceId, r.id),
    onSuccess: () => { invalidate(); setConfirm(null); toast({ title: 'Full re-index queued', variant: 'success' }) },
  })
  const del = useMutation({
    mutationFn: () => repositoriesApi.remove(workspaceId, r.id),
    onSuccess: () => { invalidate(); toast({ title: `${r.name} removed`, variant: 'success' }); navigate('/repositories') },
  })

  const webhookPath = r.provider === 'GitHub' ? 'github' : r.provider === 'AzureDevOps' ? 'azure-devops' : 'generic'
  return (
    <div className="grid gap-4 lg:grid-cols-3">
      <div className="space-y-4 lg:col-span-2">
        <Card>
          <CardHeader title="Source" description={`${humanize(r.provider)} · ${r.source}`} />
          <div className="grid gap-4 p-4 sm:grid-cols-2">
            <Field label="Branch" hint="Changing the branch triggers a full re-index."><Input value={branch} onChange={(e) => setBranch(e.target.value)} placeholder="main" /></Field>
            {r.provider !== 'Local' && (
              <Field label="Replace access token" hint="Leave empty to keep the stored token."><Input type="password" autoComplete="off" value={token} onChange={(e) => setToken(e.target.value)} /></Field>
            )}
          </div>
        </Card>
        <Card>
          <CardHeader title="Indexing policy" />
          <div className="p-4"><PolicyEditor value={policy} onChange={setPolicy} /></div>
          <div className="flex justify-end border-t border-border px-4 py-3">
            <Button variant="primary" loading={save.isPending} onClick={() => save.mutate()}>Save changes</Button>
          </div>
        </Card>
      </div>
      <div className="space-y-4">
        <Card>
          <CardHeader title="Webhook" icon={<Webhook className="size-4" />} description="Trigger an incremental sync on push." />
          <div className="space-y-3 p-4 text-[13px]">
            {d.webhookUrl && <div><div className="mb-1 text-xs text-muted">Payload URL</div><SecretField value={d.webhookUrl} /></div>}
            <p className="text-xs text-muted">
              {d.hasWebhookSecret ? 'A secret is configured. Generating a new one invalidates the old secret.' : 'No secret configured yet.'}{' '}
              {webhookPath === 'github' ? 'GitHub signs payloads with X-Hub-Signature-256.' : webhookPath === 'azure-devops' ? 'Azure DevOps: use the secret as basic-auth password or ?secret=.' : 'Send the secret in the X-Colony-Secret header.'}
            </p>
            <Button icon={<KeyRound className="size-3.5" />} loading={webhook.isPending} onClick={() => webhook.mutate()}>{d.hasWebhookSecret ? 'Rotate secret' : 'Generate secret'}</Button>
          </div>
        </Card>
        <Card className="border-danger/30">
          <CardHeader title="Danger zone" />
          <div className="space-y-3 p-4">
            <div className="flex items-center justify-between gap-3">
              <div><div className="text-[13px] font-medium">Full re-index</div><div className="text-xs text-muted">Re-parse every file and rebuild embeddings.</div></div>
              <Button onClick={() => setConfirm('reindex')}>Re-index</Button>
            </div>
            {can.review && (
              <div className="flex items-center justify-between gap-3 border-t border-border pt-3">
                <div><div className="text-[13px] font-medium">Delete repository</div><div className="text-xs text-muted">Removes indexed code, graph nodes and repo-scoped knowledge.</div></div>
                <Button variant="danger" icon={<Trash2 className="size-3.5" />} onClick={() => setConfirm('delete')}>Delete</Button>
              </div>
            )}
          </div>
        </Card>
      </div>

      <Dialog open={!!secret} onClose={() => setSecret(null)} title="Webhook secret generated" description="Copy the secret now — it will not be shown again." footer={<Button variant="primary" onClick={() => setSecret(null)}>Done</Button>}>
        {secret && (
          <div className="space-y-3">
            <div><div className="mb-1 text-xs font-medium">Payload URL</div><SecretField value={secret.url} /></div>
            <div><div className="mb-1 text-xs font-medium">Secret</div><SecretField value={secret.secret} /></div>
            {webhookPath === 'generic' && <CodeBlock wrap code={`curl -X POST -H "X-Colony-Secret: ${secret.secret}" ${secret.url}`} />}
          </div>
        )}
      </Dialog>
      <ConfirmDialog open={confirm === 'reindex'} onClose={() => setConfirm(null)} onConfirm={() => reindex.mutate()} loading={reindex.isPending} title="Run a full re-index?" description={`All files in ${r.name} will be re-parsed and re-embedded. Existing knowledge stays available while it runs.`} confirmLabel="Re-index" />
      <ConfirmDialog
        open={confirm === 'delete'}
        onClose={() => { setConfirm(null); setDeleteName('') }}
        onConfirm={() => deleteName === r.name && del.mutate()}
        loading={del.isPending}
        danger
        title={`Delete ${r.name}?`}
        description="This permanently removes the repository's index, graph contribution and repository-scoped knowledge. This cannot be undone."
        confirmLabel="Delete repository"
        confirmDisabled={deleteName !== r.name}
      >
        <Field className="mt-4" label={<>Type <span className="font-mono">{r.name}</span> to confirm</>}>
          <Input value={deleteName} onChange={(e) => setDeleteName(e.target.value)} />
        </Field>
      </ConfirmDialog>
    </div>
  )
}
