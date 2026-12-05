import { useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Archive, Bot, Check, CheckCircle2, CircleHelp, GitMerge, GraduationCap, Inbox, Loader2, Sparkles, ThumbsUp, X, Zap,
} from 'lucide-react'
import { jobsApi } from '@/api/repositories'
import { knowledgeApi, learningApi } from '@/api/knowledge'
import { qk } from '@/api/keys'
import type { ConflictDto, ConsolidationResultDto, JobDto, KnowledgeSummaryDto, ResolveConflictAction } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import {
  Badge, Button, Card, CardHeader, Dialog, EmptyState, ErrorState, Field, Progress, SkeletonRows, Tabs, Textarea, useToast,
} from '@/components/ui'
import { JobStatusBadge, KnowledgeStatusBadge, OriginBadge, PageHeader, Stat } from '@/components/domain'
import { AreaChartView, BarChartView } from '@/components/charts'
import { KnowledgeSheet } from '@/features/knowledge-sheet'
import { ReviewDialog, useInvalidateKnowledge } from '@/features/knowledge-dialogs'
import { stripMarkdown } from '@/lib/diff'
import { cn, fmtNumber, fmtPercent, fmtRelative, humanize } from '@/lib/utils'

type Tab = 'review' | 'conflicts' | 'gaps' | 'outdated' | 'timeline'

export default function Learning() {
  const { workspaceId } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const tab = (params.get('tab') as Tab) || 'review'
  const entry = params.get('entry')
  const set = (patch: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(patch)) {
      if (v) next.set(k, v)
      else next.delete(k)
    }
    setParams(next, { replace: true })
  }
  const stats = useQuery({ queryKey: [...qk.area(workspaceId, 'learning'), 'stats'], queryFn: () => learningApi.stats(workspaceId, 30) })
  const s = stats.data

  return (
    <>
      <PageHeader icon={<GraduationCap />} title="Learning center" description="What the colony has learned, what needs a human, and how well knowledge is serving agents." actions={<ConsolidateButton />} />
      {stats.isError ? <Card className="mb-4"><ErrorState error={stats.error} onRetry={() => void stats.refetch()} /></Card> : (
        <div className="mb-4 grid grid-cols-2 gap-3 md:grid-cols-4 xl:grid-cols-8">
          <Stat label="Pending review" icon={<Inbox />} value={s ? fmtNumber(s.proposedPending) : '—'} tone={s && s.proposedPending > 0 ? 'warning' : undefined} />
          <Stat label="Active entries" icon={<Sparkles />} value={s ? fmtNumber(s.activeEntries) : '—'} />
          <Stat label="Verified" icon={<CheckCircle2 />} value={s ? fmtNumber(s.verified) : '—'} />
          <Stat label="Outdated" icon={<Archive />} value={s ? fmtNumber(s.outdated) : '—'} />
          <Stat label="Open conflicts" icon={<GitMerge />} value={s ? fmtNumber(s.openConflicts) : '—'} sub={s ? `${s.resolvedConflicts} resolved` : undefined} tone={s && s.openConflicts > 0 ? 'warning' : undefined} />
          <Stat label="Knowledge gaps" icon={<CircleHelp />} value={s ? fmtNumber(s.openGaps) : '—'} />
          <Stat label="Agent contributions" icon={<Bot />} value={s ? fmtNumber(s.agentContributions30d) : '—'} sub="last 30 days" />
          <Stat label="Helpful ratio" icon={<ThumbsUp />} value={s ? fmtPercent(s.helpfulRatio30d) : '—'} sub={s ? `${fmtNumber(s.retrievals30d)} retrievals (30d)` : undefined} />
        </div>
      )}
      <div className="mb-6 grid gap-4 lg:grid-cols-2">
        <Card>
          <CardHeader title="Knowledge growth" description="Active entries over the last 30 days" />
          <div className="p-3 pt-4">{s && s.knowledgeGrowth.length ? <AreaChartView series={[{ key: 'v', name: 'Active entries', points: s.knowledgeGrowth }]} height={200} /> : <ChartEmpty loading={stats.isPending} />}</div>
        </Card>
        <Card>
          <CardHeader title="Feedback effectiveness" description="Helpful vs. not helpful feedback per day" />
          <div className="p-3 pt-4">
            {s && (s.feedbackHelpful.length || s.feedbackUnhelpful.length) ? (
              <BarChartView series={[{ key: 'helpful', name: 'Helpful', points: s.feedbackHelpful }, { key: 'unhelpful', name: 'Not helpful', points: s.feedbackUnhelpful }]} height={200} />
            ) : <ChartEmpty loading={stats.isPending} />}
          </div>
        </Card>
      </div>
      <Tabs
        className="mb-4"
        value={tab}
        onChange={(t) => set({ tab: t === 'review' ? null : t })}
        items={[
          { value: 'review', label: 'Review queue', count: s?.proposedPending },
          { value: 'conflicts', label: 'Conflicts', count: s?.openConflicts },
          { value: 'gaps', label: 'Knowledge gaps', count: s?.openGaps },
          { value: 'outdated', label: 'Outdated' },
          { value: 'timeline', label: 'Timeline' },
        ]}
      />
      {tab === 'review' && <ReviewQueue onOpen={(id) => set({ entry: id })} />}
      {tab === 'conflicts' && <Conflicts onOpen={(id) => set({ entry: id })} />}
      {tab === 'gaps' && <Gaps />}
      {tab === 'outdated' && <Outdated onOpen={(id) => set({ entry: id })} />}
      {tab === 'timeline' && <Timeline onOpen={(id) => set({ entry: id })} />}
      <KnowledgeSheet entryId={entry} onClose={() => set({ entry: null })} onOpen={(id) => set({ entry: id })} />
    </>
  )
}

function ChartEmpty({ loading }: { loading: boolean }) {
  return <div className="flex h-[200px] items-center justify-center text-xs text-muted">{loading ? <Loader2 className="size-4 animate-spin" /> : 'No data yet'}</div>
}

// ---------------------------------------------------------------- consolidation

function isConsolidation(x: unknown): x is ConsolidationResultDto {
  return !!x && typeof x === 'object' && 'duplicatesMerged' in x
}

function ConsolidateButton() {
  const { workspaceId, can } = useWorkspace()
  const qc = useQueryClient()
  const [jobId, setJobId] = useState<string | null>(null)
  const [open, setOpen] = useState(false)
  const run = useMutation({
    mutationFn: () => learningApi.consolidate(workspaceId),
    onSuccess: (job) => {
      setJobId(job.id)
      setOpen(true)
      qc.setQueryData<JobDto[]>([...qk.area(workspaceId, 'jobs'), 'consolidation'], [job])
    },
  })
  const jobs = useQuery({
    queryKey: [...qk.area(workspaceId, 'jobs'), 'consolidation'],
    queryFn: () => jobsApi.list(workspaceId, { limit: 50 }),
    enabled: !!jobId,
    refetchInterval: (q) => {
      const j = q.state.data?.find((x) => x.id === jobId)
      return j && (j.status === 'Running' || j.status === 'Queued') ? 1500 : false
    },
  })
  const job = jobs.data?.find((j) => j.id === jobId)
  const done = job && !(job.status === 'Running' || job.status === 'Queued')
  if (!can.review) return null
  return (
    <>
      <Button variant="primary" icon={<Zap className="size-3.5" />} loading={run.isPending} onClick={() => run.mutate()}>Run consolidation</Button>
      <Dialog open={open} onClose={() => setOpen(false)} title="Knowledge consolidation" description="Merges duplicates, detects contradictions, re-verifies evidence, updates ranking and finds knowledge gaps." footer={<Button variant="primary" onClick={() => setOpen(false)}>{done ? 'Done' : 'Run in background'}</Button>}>
        {!job ? <SkeletonRows rows={2} /> : (
          <div className="space-y-4">
            <div className="flex items-center gap-2"><JobStatusBadge status={job.status} /><span className="text-xs text-muted">{job.message}</span></div>
            {!done && <Progress value={job.progress} indeterminate={job.status === 'Queued'} />}
            {job.error && <p className="rounded-lg bg-danger-soft px-3 py-2 text-xs text-danger">{job.error}</p>}
            {done && job.stats && (
              isConsolidation(job.stats) ? (
                <>
                  <div className="grid grid-cols-3 gap-2">
                    {([
                      ['Duplicates merged', job.stats.duplicatesMerged], ['Conflicts detected', job.stats.conflictsDetected], ['Marked outdated', job.stats.markedOutdated],
                      ['Re-verified', job.stats.reverified], ['Rank updated', job.stats.rankUpdated], ['Gaps detected', job.stats.gapsDetected],
                    ] as const).map(([l, v]) => (
                      <div key={l} className="rounded-lg border border-border p-2.5">
                        <div className="text-[11px] text-muted">{l}</div>
                        <div className="text-lg font-semibold tabular-nums">{fmtNumber(v)}</div>
                      </div>
                    ))}
                  </div>
                  {job.stats.notes.length > 0 && <ul className="list-disc space-y-0.5 pl-5 text-xs text-muted">{job.stats.notes.map((n, i) => <li key={i}>{n}</li>)}</ul>}
                </>
              ) : (
                <pre className="overflow-auto rounded-lg bg-surface-2 p-3 font-mono text-xs">{JSON.stringify(job.stats, null, 2)}</pre>
              )
            )}
          </div>
        )}
      </Dialog>
    </>
  )
}

// ---------------------------------------------------------------- review queue

function ReviewQueue({ onOpen }: { onOpen: (id: string) => void }) {
  const { workspaceId, can } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const [reject, setReject] = useState<string | null>(null)
  const queue = useQuery({ queryKey: [...qk.area(workspaceId, 'learning'), 'review-queue'], queryFn: () => learningApi.reviewQueue(workspaceId) })
  const approve = useMutation({
    mutationFn: (id: string) => knowledgeApi.review(workspaceId, id, { action: 'approve' }),
    onSuccess: (k) => { invalidate(); toast({ title: 'Approved', description: k.title, variant: 'success' }) },
  })
  if (queue.isPending) return <SkeletonRows rows={5} />
  if (queue.isError) return <Card><ErrorState error={queue.error} onRetry={() => void queue.refetch()} /></Card>
  if (queue.data.length === 0) return <Card><EmptyState icon={<Inbox />} title="Review queue is empty" description="Agent contributions that need a human decision and entries whose evidence changed will appear here." /></Card>
  return (
    <Card>
      <ul className="divide-y divide-border">
        {queue.data.map((k) => (
          <li key={k.id} className="flex flex-col gap-3 px-4 py-3 sm:flex-row sm:items-center">
            <button type="button" className="min-w-0 flex-1 text-left" onClick={() => onOpen(k.id)}>
              <div className="text-[13.5px] font-medium hover:underline">{k.title}</div>
              <p className="mt-0.5 line-clamp-1 text-xs text-muted">{stripMarkdown(k.content, 160)}</p>
              <div className="mt-1.5 flex flex-wrap items-center gap-1.5">
                <Badge tone="accent">{humanize(k.type)}</Badge>
                <KnowledgeStatusBadge status={k.status} />
                <OriginBadge origin={k.origin} />
                <span className="text-[11px] text-subtle">by {k.createdBy} · {fmtRelative(k.createdAt)} · {Math.round(k.confidence * 100)}% confidence · {k.evidence.length} evidence</span>
              </div>
            </button>
            {can.review && (
              <div className="flex shrink-0 gap-1.5">
                <Button size="sm" variant="primary" icon={<Check className="size-3.5" />} loading={approve.isPending && approve.variables === k.id} onClick={() => approve.mutate(k.id)}>Approve</Button>
                <Button size="sm" icon={<X className="size-3.5" />} onClick={() => setReject(k.id)}>Reject</Button>
              </div>
            )}
          </li>
        ))}
      </ul>
      {reject && <ReviewDialog entryId={reject} action="reject" onClose={() => setReject(null)} />}
    </Card>
  )
}

// ---------------------------------------------------------------- conflicts

function Conflicts({ onOpen }: { onOpen: (id: string) => void }) {
  const { workspaceId, can } = useWorkspace()
  const [status, setStatus] = useState<'Open' | 'Resolved' | 'Dismissed'>('Open')
  const [resolving, setResolving] = useState<ConflictDto | null>(null)
  const conflicts = useQuery({ queryKey: [...qk.area(workspaceId, 'conflicts'), status], queryFn: () => learningApi.conflicts(workspaceId, status) })
  return (
    <div className="space-y-3">
      <Tabs variant="pill" className="w-fit" value={status} onChange={setStatus} items={[{ value: 'Open', label: 'Open' }, { value: 'Resolved', label: 'Resolved' }, { value: 'Dismissed', label: 'Dismissed' }]} />
      {conflicts.isPending ? <SkeletonRows rows={4} /> : conflicts.isError ? <Card><ErrorState error={conflicts.error} onRetry={() => void conflicts.refetch()} /></Card> : conflicts.data.length === 0 ? (
        <Card><EmptyState icon={<GitMerge />} title={status === 'Open' ? 'No open conflicts' : `No ${status.toLowerCase()} conflicts`} description="Contradictions and duplicates are detected during consolidation or reported by agents and engineers." /></Card>
      ) : (
        <Card>
          <ul className="divide-y divide-border">
            {conflicts.data.map((c) => (
              <li key={c.id} className="flex flex-col gap-3 px-4 py-3 sm:flex-row sm:items-start">
                <div className="min-w-0 flex-1">
                  <div className="flex flex-wrap items-center gap-1.5">
                    <Badge tone={c.kind === 'Contradiction' || c.kind === 'Incorrect' ? 'danger' : c.kind === 'Duplicate' ? 'info' : 'warning'}>{humanize(c.kind)}</Badge>
                    <span className="text-[11px] text-subtle">reported by {c.reportedBy} · {fmtRelative(c.createdAt)}</span>
                  </div>
                  <p className="mt-1.5 text-[13px]">{c.description}</p>
                  <div className="mt-1.5 flex flex-wrap items-center gap-2 text-xs">
                    <button type="button" className="text-accent hover:underline" onClick={() => onOpen(c.knowledgeEntryId)}>{c.knowledgeTitle ?? 'Entry'}</button>
                    {c.otherEntryId && <><span className="text-subtle">vs.</span><button type="button" className="text-accent hover:underline" onClick={() => onOpen(c.otherEntryId!)}>{c.otherTitle ?? 'Other entry'}</button></>}
                  </div>
                  {c.resolution && <p className="mt-1 text-xs text-muted">Resolution: {c.resolution} {c.resolvedAt && `· ${fmtRelative(c.resolvedAt)}`}</p>}
                </div>
                {c.status === 'Open' && can.review && <Button size="sm" variant="primary" onClick={() => setResolving(c)}>Resolve</Button>}
              </li>
            ))}
          </ul>
        </Card>
      )}
      {resolving && <ResolveConflictDialog conflict={resolving} onClose={() => setResolving(null)} />}
    </div>
  )
}

function ResolveConflictDialog({ conflict, onClose }: { conflict: ConflictDto; onClose: () => void }) {
  const { workspaceId } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const qc = useQueryClient()
  const { toast } = useToast()
  const [action, setAction] = useState<ResolveConflictAction>('keep-entry')
  const [resolution, setResolution] = useState('')
  const m = useMutation({
    mutationFn: () => learningApi.resolveConflict(workspaceId, conflict.id, { action, resolution: resolution.trim() || humanize(action) }),
    onSuccess: () => {
      invalidate()
      void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'conflicts') })
      toast({ title: 'Conflict resolved', variant: 'success' })
      onClose()
    },
  })
  const a = conflict.knowledgeTitle ?? 'this entry'
  const b = conflict.otherTitle ?? 'the other entry'
  const options: { value: ResolveConflictAction; label: string; description: string; disabled?: boolean }[] = [
    { value: 'keep-entry', label: `Keep “${a}”`, description: conflict.otherEntryId ? `The other entry is marked superseded.` : 'The entry is confirmed correct.' },
    { value: 'keep-other', label: `Keep “${b}”`, description: `“${a}” is marked superseded.`, disabled: !conflict.otherEntryId },
    { value: 'merge', label: 'Merge both', description: 'Combine into one entry; the other becomes merged.', disabled: !conflict.otherEntryId },
    { value: 'keep-both', label: 'Keep both', description: 'They are compatible (e.g. different contexts).' },
    { value: 'dismiss', label: 'Dismiss', description: 'Not a real conflict.' },
  ]
  return (
    <Dialog
      open
      onClose={onClose}
      title="Resolve conflict"
      description={conflict.description}
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant="primary" loading={m.isPending} onClick={() => m.mutate()}>Resolve</Button></>}
    >
      <div className="space-y-4">
        <div role="radiogroup" className="space-y-2">
          {options.map((o) => (
            <label key={o.value} className={cn('flex cursor-pointer items-start gap-2.5 rounded-lg border p-3', action === o.value ? 'border-accent bg-accent-soft' : 'border-border', o.disabled && 'pointer-events-none opacity-40')}>
              <input type="radio" name="resolve" className="mt-0.5 accent-[var(--accent)]" checked={action === o.value} disabled={o.disabled} onChange={() => setAction(o.value)} />
              <span><span className="block text-[13px] font-medium">{o.label}</span><span className="block text-xs text-muted">{o.description}</span></span>
            </label>
          ))}
        </div>
        <Field label="Resolution note"><Textarea rows={3} value={resolution} onChange={(e) => setResolution(e.target.value)} placeholder="Verified against OrderService.cs — retries are 5." /></Field>
      </div>
    </Dialog>
  )
}

// ---------------------------------------------------------------- gaps / outdated / timeline

function Gaps() {
  const { workspaceId } = useWorkspace()
  const gaps = useQuery({ queryKey: qk.area(workspaceId, 'gaps'), queryFn: () => learningApi.gaps(workspaceId) })
  if (gaps.isPending) return <SkeletonRows rows={4} />
  if (gaps.isError) return <Card><ErrorState error={gaps.error} onRetry={() => void gaps.refetch()} /></Card>
  if (gaps.data.length === 0) return <Card><EmptyState icon={<CircleHelp />} title="No knowledge gaps detected" description="Gaps are queries agents asked that returned weak results. Writing knowledge for them makes every agent smarter." /></Card>
  return (
    <Card>
      <ul className="divide-y divide-border">
        {gaps.data.map((g) => (
          <li key={g.id} className="flex items-center gap-3 px-4 py-3">
            <CircleHelp className="size-4 shrink-0 text-warning" />
            <div className="min-w-0 flex-1">
              <div className="truncate text-[13px] font-medium">“{g.query}”</div>
              <div className="text-xs text-muted">asked {g.occurrences}× · best score {g.bestScore.toFixed(2)} · last {fmtRelative(g.lastSeenAt)}</div>
            </div>
            <Badge tone={g.status === 'Open' ? 'warning' : 'neutral'}>{g.status}</Badge>
            <Link to="/knowledge?new=1" className="hidden sm:block"><Button size="sm">Write answer</Button></Link>
          </li>
        ))}
      </ul>
    </Card>
  )
}

function Outdated({ onOpen }: { onOpen: (id: string) => void }) {
  const { workspaceId } = useWorkspace()
  const list = useQuery({ queryKey: [...qk.area(workspaceId, 'knowledge'), 'outdated'], queryFn: () => knowledgeApi.list(workspaceId, { statuses: ['Outdated'], pageSize: 50 }) })
  if (list.isPending) return <SkeletonRows rows={4} />
  if (list.isError) return <Card><ErrorState error={list.error} onRetry={() => void list.refetch()} /></Card>
  if (list.data.items.length === 0) return <Card><EmptyState icon={<Archive />} title="Nothing outdated" description="When code changes invalidate the evidence behind an entry, it is marked outdated and stops being served by default." /></Card>
  return (
    <Card>
      <ul className="divide-y divide-border">
        {list.data.items.map((k: KnowledgeSummaryDto) => (
          <li key={k.id}>
            <button type="button" className="flex w-full items-center gap-3 px-4 py-3 text-left hover:bg-surface-2" onClick={() => onOpen(k.id)}>
              <Archive className="size-4 shrink-0 text-subtle" />
              <div className="min-w-0 flex-1">
                <div className="truncate text-[13px] font-medium">{k.title}</div>
                <div className="text-xs text-muted">{humanize(k.type)}{k.repositoryName ? ` · ${k.repositoryName}` : ''} · updated {fmtRelative(k.updatedAt)}</div>
              </div>
              <KnowledgeStatusBadge status={k.status} />
            </button>
          </li>
        ))}
      </ul>
    </Card>
  )
}

const TIMELINE_TONE: Record<string, string> = {
  created: 'bg-success', proposed: 'bg-accent', approved: 'bg-success', rejected: 'bg-danger', verified: 'bg-success', disputed: 'bg-danger',
  outdated: 'bg-subtle', merged: 'bg-info', conflict: 'bg-warning', consolidation: 'bg-info', feedback: 'bg-accent',
}

function Timeline({ onOpen }: { onOpen: (id: string) => void }) {
  const { workspaceId } = useWorkspace()
  const items = useQuery({ queryKey: [...qk.area(workspaceId, 'learning'), 'timeline'], queryFn: () => learningApi.timeline(workspaceId, 100) })
  if (items.isPending) return <SkeletonRows rows={6} />
  if (items.isError) return <Card><ErrorState error={items.error} onRetry={() => void items.refetch()} /></Card>
  if (items.data.length === 0) return <Card><EmptyState icon={<GraduationCap />} title="No learning activity yet" /></Card>
  return (
    <Card className="p-4">
      <ol className="relative ml-2 border-l border-border">
        {items.data.map((t, i) => {
          const key = Object.keys(TIMELINE_TONE).find((k) => t.kind.toLowerCase().includes(k))
          return (
            <li key={i} className="relative pb-4 pl-5 last:pb-0">
              <span className={cn('absolute top-1.5 -left-[5px] size-2.5 rounded-full ring-4 ring-surface', key ? TIMELINE_TONE[key] : 'bg-border-strong')} />
              <div className="flex flex-wrap items-baseline gap-x-2">
                <Badge tone="outline">{humanize(t.kind)}</Badge>
                {t.knowledgeEntryId ? (
                  <button type="button" className="text-[13px] font-medium hover:underline" onClick={() => onOpen(t.knowledgeEntryId!)}>{t.title}</button>
                ) : <span className="text-[13px] font-medium">{t.title}</span>}
              </div>
              <div className="mt-0.5 text-xs text-muted">{t.actor && <>{t.actor} · </>}{fmtRelative(t.at)}</div>
              {t.details && <p className="mt-1 text-xs text-muted">{t.details}</p>}
            </li>
          )
        })}
      </ol>
    </Card>
  )
}
