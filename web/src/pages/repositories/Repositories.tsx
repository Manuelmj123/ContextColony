import { useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { FolderGit2, GitBranch, Plus, RefreshCw, Search } from 'lucide-react'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import { useWorkspace } from '@/lib/session'
import { Badge, Button, Card, EmptyState, ErrorState, Input, SkeletonRows, Table, TBody, TD, TH, THead, TR, Tooltip, useToast } from '@/components/ui'
import { LanguagesBar, PageHeader, RepoStatusBadge } from '@/components/domain'
import { AddRepositoryDialog, DemoEcosystemCard } from '@/features/repository-form'
import { fmtNumber, fmtRelative, humanize, shortSha } from '@/lib/utils'

export default function Repositories() {
  const { workspaceId, can } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const addOpen = params.get('add') === '1'
  const setAddOpen = (v: boolean) => setParams(v ? { add: '1' } : {}, { replace: true })
  const [filter, setFilter] = useState('')
  const navigate = useNavigate()
  const qc = useQueryClient()
  const { toast } = useToast()
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const sync = useMutation({
    mutationFn: (id: string) => repositoriesApi.sync(workspaceId, id),
    onSuccess: (job) => {
      void qc.invalidateQueries({ queryKey: ['ws', workspaceId] })
      toast({ title: 'Sync queued', description: job.repositoryName ?? undefined, variant: 'success' })
    },
  })

  const list = (repos.data ?? []).filter((r) => !filter || `${r.name} ${r.source} ${r.frameworks.join(' ')}`.toLowerCase().includes(filter.toLowerCase()))

  return (
    <>
      <PageHeader
        icon={<FolderGit2 />}
        title="Repositories"
        description="Register, configure and monitor the repositories that feed your colony."
        actions={can.review && <Button variant="primary" icon={<Plus className="size-3.5" />} onClick={() => setAddOpen(true)}>Add repository</Button>}
      />
      {repos.isPending ? <SkeletonRows rows={6} /> : repos.isError ? (
        <Card><ErrorState error={repos.error} onRetry={() => void repos.refetch()} /></Card>
      ) : repos.data.length === 0 ? (
        <div className="space-y-4">
          <Card>
            <EmptyState
              icon={<FolderGit2 />}
              title="No repositories yet"
              description="Add a local folder, a GitHub or Azure DevOps repository, or any Git URL. ContextColony only reads content — it never executes code from indexed repositories."
              action={can.review && <Button variant="primary" onClick={() => setAddOpen(true)}>Add repository</Button>}
            />
          </Card>
          {can.review && <DemoEcosystemCard />}
        </div>
      ) : (
        <Card>
          <div className="flex items-center gap-3 border-b border-border p-3">
            <Input icon={<Search className="size-3.5" />} className="max-w-xs" placeholder="Filter repositories…" value={filter} onChange={(e) => setFilter(e.target.value)} />
            <span className="ml-auto text-xs text-muted">{repos.data.filter((r) => r.status === 'Ready').length} of {repos.data.length} ready</span>
          </div>
          <Table>
            <THead>
              <TR>
                <TH>Repository</TH>
                <TH>Status</TH>
                <TH className="w-48">Languages</TH>
                <TH className="text-right">Files</TH>
                <TH className="text-right">Symbols</TH>
                <TH>Last indexed</TH>
                <TH className="w-10"><span className="sr-only">Actions</span></TH>
              </TR>
            </THead>
            <TBody>
              {list.map((r) => (
                <TR key={r.id} interactive onClick={() => navigate(`/repositories/${r.id}`)}>
                  <TD className="max-w-[340px]">
                    <Link to={`/repositories/${r.id}`} className="font-medium text-fg hover:underline" onClick={(e) => e.stopPropagation()}>{r.name}</Link>
                    <div className="mt-0.5 flex items-center gap-1.5 text-xs text-muted">
                      <Badge tone="outline" className="h-4 px-1 text-[10px]">{humanize(r.provider)}</Badge>
                      <span className="truncate font-mono" title={r.source}>{r.source}</span>
                    </div>
                    {r.frameworks.length > 0 && <div className="mt-1 truncate text-[11px] text-subtle">{r.frameworks.slice(0, 4).join(' · ')}</div>}
                  </TD>
                  <TD>
                    <Tooltip content={r.lastError}><RepoStatusBadge status={r.status} /></Tooltip>
                  </TD>
                  <TD><LanguagesBar languages={r.languages} showLegend max={2} /></TD>
                  <TD className="text-right tabular-nums">{fmtNumber(r.fileCount)}</TD>
                  <TD className="text-right tabular-nums">{fmtNumber(r.symbolCount)}</TD>
                  <TD className="text-xs whitespace-nowrap text-muted">
                    <div>{fmtRelative(r.lastIndexedAt)}</div>
                    {r.lastIndexedCommit && <div className="flex items-center gap-1 font-mono text-[11px] text-subtle"><GitBranch className="size-3" />{r.branch} @ {shortSha(r.lastIndexedCommit)}</div>}
                  </TD>
                  <TD onClick={(e) => e.stopPropagation()}>
                    {can.contribute && (
                      <Button variant="ghost" size="icon-sm" aria-label={`Sync ${r.name}`} title="Sync now" loading={sync.isPending && sync.variables === r.id} onClick={() => sync.mutate(r.id)}>
                        <RefreshCw className="size-3.5" />
                      </Button>
                    )}
                  </TD>
                </TR>
              ))}
              {list.length === 0 && <TR><TD colSpan={7} className="py-8 text-center text-muted">No repositories match “{filter}”.</TD></TR>}
            </TBody>
          </Table>
        </Card>
      )}
      <AddRepositoryDialog open={addOpen} onClose={() => setAddOpen(false)} onCreated={(r) => navigate(`/repositories/${r.id}`)} />
    </>
  )
}
