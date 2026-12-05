import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import {
  Activity, AlertTriangle, ArrowRight, BookOpen, Bot, Boxes, CircleDollarSign, Clock, Code2, FileCode2, FolderGit2, GitMerge, Inbox, LayoutDashboard, Network, Search,
} from 'lucide-react'
import { workspacesApi } from '@/api/workspaces'
import { qk } from '@/api/keys'
import type { OverviewStatsDto } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Badge, Button, Card, CardHeader, EmptyState, ErrorState, Progress, Skeleton } from '@/components/ui'
import { JobRow, PageHeader, RepoStatusBadge, Stat } from '@/components/domain'
import { AreaChartView, BarChartView } from '@/components/charts'
import { DemoEcosystemCard } from '@/features/repository-form'
import { cn, fmtCompact, fmtNumber, fmtRelative, fmtUsd } from '@/lib/utils'

export default function Overview() {
  const { workspaceId, workspace } = useWorkspace()
  const stats = useQuery({ queryKey: qk.area(workspaceId, 'stats'), queryFn: () => workspacesApi.stats(workspaceId), refetchInterval: 60_000 })

  return (
    <>
      <PageHeader
        icon={<LayoutDashboard />}
        title={workspace?.name ?? 'Overview'}
        description="What your colony knows, how fresh it is, and how agents are using it."
        actions={
          <>
            <Link to="/playground"><Button icon={<Search className="size-3.5" />}>Try a query</Button></Link>
            <Link to="/repositories?add=1"><Button variant="primary" icon={<FolderGit2 className="size-3.5" />}>Add repository</Button></Link>
          </>
        }
      />
      {stats.isPending ? <OverviewSkeleton /> : stats.isError ? (
        <Card><ErrorState error={stats.error} onRetry={() => void stats.refetch()} /></Card>
      ) : stats.data.repositories === 0 ? (
        <GettingStarted />
      ) : (
        <OverviewBody s={stats.data} />
      )}
    </>
  )
}

function OverviewSkeleton() {
  return (
    <div className="space-y-4">
      <div className="grid grid-cols-2 gap-3 md:grid-cols-4 xl:grid-cols-6">{Array.from({ length: 12 }, (_, i) => <Skeleton key={i} className="h-[92px] rounded-xl" />)}</div>
      <div className="grid gap-4 lg:grid-cols-3"><Skeleton className="h-72 rounded-xl lg:col-span-2" /><Skeleton className="h-72 rounded-xl" /></div>
    </div>
  )
}

function GettingStarted() {
  return (
    <div className="space-y-4">
      <Card>
        <EmptyState
          icon={<Boxes />}
          title="Your colony is empty"
          description="Register repositories to start building cross-repository knowledge. Indexing runs in the background and this dashboard fills in live."
          action={
            <>
              <Link to="/repositories?add=1"><Button variant="primary">Add repository</Button></Link>
              <Link to="/welcome?step=2"><Button>Open setup guide</Button></Link>
            </>
          }
        />
      </Card>
      <DemoEcosystemCard />
    </div>
  )
}

function OverviewBody({ s }: { s: OverviewStatsDto }) {
  const budgetRatio = s.aiBudgetUsd > 0 ? s.aiCostMonthUsd / s.aiBudgetUsd : 0
  return (
    <div className="space-y-4">
      <div className="grid grid-cols-2 gap-3 md:grid-cols-4 xl:grid-cols-6">
        <Stat label="Repositories" icon={<FolderGit2 />} value={fmtNumber(s.repositories)} sub={`${s.readyRepositories} ready`} />
        <Stat label="Agents" icon={<Bot />} value={fmtNumber(s.agents)} sub={`${s.activeAgents24h} active in 24h`} />
        <Stat label="Files indexed" icon={<FileCode2 />} value={fmtCompact(s.files)} sub={`${fmtCompact(s.symbols)} symbols`} />
        <Stat label="Knowledge entries" icon={<BookOpen />} value={fmtNumber(s.knowledgeEntries)} sub={`${fmtNumber(s.knowledgeByStatus?.Active ?? 0)} active`} />
        <Stat label="Cross-repo links" icon={<Network />} value={fmtNumber(s.crossRepoRelationships)} sub={`${fmtCompact(s.graphNodes)} nodes · ${fmtCompact(s.graphEdges)} edges`} />
        <Stat label="Open conflicts" icon={<GitMerge />} value={fmtNumber(s.openConflicts)} tone={s.openConflicts > 0 ? 'warning' : undefined} sub={<Link className="hover:text-fg" to="/learning">Resolve in Learning →</Link>} />
        <Stat label="Pending review" icon={<Inbox />} value={fmtNumber(s.pendingReview)} tone={s.pendingReview > 0 ? 'warning' : undefined} sub="proposed & needs review" />
        <Stat label="Retrievals (24h)" icon={<Activity />} value={fmtNumber(s.retrievals24h)} sub={`${fmtNumber(s.retrievals7d)} in 7 days`} />
        <Stat label="Tokens served (7d)" icon={<Code2 />} value={fmtCompact(s.tokensServed7d)} sub="context delivered to agents" />
        <div className="col-span-2 rounded-xl border border-border bg-surface p-4 shadow-card md:col-span-2 xl:col-span-3">
          <div className="flex items-center justify-between text-xs text-muted">
            <span>AI cost this month</span><CircleDollarSign className="size-3.5 text-subtle" />
          </div>
          <div className="mt-1.5 flex items-baseline gap-2">
            <span className="text-[22px] leading-none font-semibold tracking-tight tabular-nums">{fmtUsd(s.aiCostMonthUsd)}</span>
            <span className="text-xs text-muted">of {fmtUsd(s.aiBudgetUsd, 0)} budget</span>
          </div>
          <Progress className="mt-3" value={budgetRatio * 100} tone={budgetRatio > 0.9 ? 'danger' : budgetRatio > 0.7 ? 'warning' : 'accent'} />
          <div className="mt-1.5 text-xs text-muted">{s.aiCostMonthUsd === 0 ? 'Running on local models — no provider spend.' : `${Math.round(budgetRatio * 100)}% used`}</div>
        </div>
      </div>

      <div className="grid gap-4 lg:grid-cols-3">
        <Card className="lg:col-span-2">
          <CardHeader title="Knowledge growth" description="Active knowledge entries, last 30 days" />
          <div className="p-3 pt-4">
            {s.knowledgeGrowth.length ? <AreaChartView series={[{ key: 'v', name: 'Active entries', points: s.knowledgeGrowth }]} height={240} /> : <EmptyChart />}
          </div>
        </Card>
        <Card>
          <CardHeader title="Indexing health" description="Freshness per repository" actions={<Link to="/repositories" className="text-xs text-muted hover:text-fg">All →</Link>} />
          <ul className="max-h-[284px] divide-y divide-border overflow-y-auto">
            {s.indexingHealth.length === 0 && <li className="px-4 py-6 text-center text-xs text-muted">No repositories</li>}
            {s.indexingHealth.map((h) => {
              const stale = h.freshnessHours !== null && h.freshnessHours > 24
              return (
                <li key={h.repositoryId}>
                  <Link to={`/repositories/${h.repositoryId}`} className="flex items-center gap-3 px-4 py-2.5 hover:bg-surface-2">
                    <div className="min-w-0 flex-1">
                      <div className="truncate text-[13px] font-medium">{h.name}</div>
                      <div className={cn('flex items-center gap-1 truncate text-xs', h.lastError ? 'text-danger' : stale ? 'text-warning' : 'text-muted')} title={h.lastError ?? undefined}>
                        {h.lastError ? <AlertTriangle className="size-3 shrink-0" /> : <Clock className="size-3 shrink-0" />}
                        {h.lastError ?? `indexed ${fmtRelative(h.lastIndexedAt)}`}
                      </div>
                    </div>
                    <RepoStatusBadge status={h.status} />
                  </Link>
                </li>
              )
            })}
          </ul>
        </Card>
      </div>

      <div className="grid gap-4 lg:grid-cols-2">
        <Card>
          <CardHeader title="Knowledge contributions" description="Agent + human contributions per day" />
          <div className="p-3 pt-4">{s.contributions.length ? <BarChartView series={[{ key: 'v', name: 'Contributions', points: s.contributions }]} height={200} /> : <EmptyChart />}</div>
        </Card>
        <Card>
          <CardHeader title="Retrieval activity" description="MCP tool invocations per day" />
          <div className="p-3 pt-4">{s.retrievalActivity.length ? <AreaChartView series={[{ key: 'v', name: 'Invocations', points: s.retrievalActivity }]} height={200} /> : <EmptyChart />}</div>
        </Card>
      </div>

      <Card>
        <CardHeader title="Recent jobs" description="Indexing, consolidation and re-evaluation" actions={<Badge tone="outline">{s.recentJobs.filter((j) => j.status === 'Running').length} running</Badge>} />
        {s.recentJobs.length === 0 ? (
          <EmptyState compact title="No jobs yet" description="Jobs appear when repositories are registered, synced or knowledge is consolidated." />
        ) : (
          <div className="divide-y divide-border">
            {s.recentJobs.map((j) => (
              <JobRow key={j.id} job={j} action={j.repositoryId ? <Link to={`/repositories/${j.repositoryId}`} aria-label="Open repository" className="text-subtle hover:text-fg"><ArrowRight className="size-4" /></Link> : undefined} />
            ))}
          </div>
        )}
      </Card>
    </div>
  )
}

function EmptyChart() {
  return <div className="flex h-[200px] items-center justify-center text-xs text-muted">No data yet</div>
}
