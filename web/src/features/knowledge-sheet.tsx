import { useMemo, useState, type ReactNode } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Ban, Check, ExternalLink, FileCode2, GitMerge, History, Pencil, RotateCcw, ShieldAlert, ShieldCheck, ThumbsDown, ThumbsUp, X,
} from 'lucide-react'
import { knowledgeApi } from '@/api/knowledge'
import { qk } from '@/api/keys'
import type { EvidenceDto, KnowledgeDetailDto, KnowledgeRevisionDto, ReviewAction } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Badge, Button, ErrorState, Meter, Sheet, SkeletonRows, Tabs, Textarea, useToast } from '@/components/ui'
import { KnowledgeStatusBadge, OriginBadge, VerificationBadge } from '@/components/domain'
import { Markdown } from '@/components/markdown'
import { diffLines } from '@/lib/diff'
import { cn, fmtDateTime, fmtRelative, humanize, shortSha } from '@/lib/utils'
import { EditKnowledgeDialog, ReportConflictDialog, ReviewDialog, useInvalidateKnowledge } from './knowledge-dialogs'

type Tab = 'content' | 'evidence' | 'history' | 'related' | 'conflicts' | 'feedback'

export function KnowledgeSheet({ entryId, onClose, onOpen }: { entryId: string | null; onClose: () => void; onOpen: (id: string) => void }) {
  const { workspaceId } = useWorkspace()
  const detail = useQuery({
    queryKey: [...qk.area(workspaceId, 'knowledge'), 'detail', entryId],
    queryFn: () => knowledgeApi.get(workspaceId, entryId!),
    enabled: !!entryId,
  })
  if (!entryId) return null
  return (
    <Sheet
      open
      onClose={onClose}
      width="max-w-3xl"
      title={detail.data ? <SheetTitle d={detail.data} /> : <span className="text-[15px] font-semibold">Knowledge</span>}
    >
      {detail.isPending ? <SkeletonRows rows={8} /> : detail.isError ? <ErrorState error={detail.error} onRetry={() => void detail.refetch()} /> : (
        <KnowledgeDetailBody key={detail.data.entry.id + detail.data.entry.version} d={detail.data} onOpen={onOpen} />
      )}
    </Sheet>
  )
}

function SheetTitle({ d }: { d: KnowledgeDetailDto }) {
  const e = d.entry
  return (
    <div className="min-w-0">
      <h2 className="text-[16px] leading-snug font-semibold text-fg">{e.title}</h2>
      <div className="mt-2 flex flex-wrap items-center gap-1.5">
        <Badge tone="accent">{humanize(e.type)}</Badge>
        <KnowledgeStatusBadge status={e.status} />
        <VerificationBadge verification={e.verification} />
        <OriginBadge origin={e.origin} />
        <Meter value={e.confidence} label="Confidence" />
      </div>
    </div>
  )
}

function KnowledgeDetailBody({ d, onOpen }: { d: KnowledgeDetailDto; onOpen: (id: string) => void }) {
  const e = d.entry
  const { workspaceId, can } = useWorkspace()
  const [tab, setTab] = useState<Tab>('content')
  const [editing, setEditing] = useState(false)
  const [review, setReview] = useState<ReviewAction | null>(null)
  const [conflict, setConflict] = useState(false)
  const [comment, setComment] = useState('')
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const feedback = useMutation({
    mutationFn: (helpful: boolean) => knowledgeApi.feedback(workspaceId, e.id, { helpful, comment: comment.trim() || null }),
    onSuccess: () => { invalidate(); setComment(''); toast({ title: 'Thanks — feedback recorded', description: 'It adjusts ranking for future retrievals.', variant: 'success' }) },
  })
  const pending = e.status === 'Proposed' || e.status === 'NeedsReview'
  const inactive = e.status === 'Outdated' || e.status === 'Rejected'

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center gap-1.5">
        {can.contribute && <Button size="sm" icon={<Pencil className="size-3.5" />} onClick={() => setEditing(true)}>Edit</Button>}
        {can.review && pending && <Button size="sm" variant="primary" icon={<Check className="size-3.5" />} onClick={() => setReview('approve')}>Approve</Button>}
        {can.review && pending && <Button size="sm" icon={<X className="size-3.5" />} onClick={() => setReview('reject')}>Reject</Button>}
        {can.review && e.verification !== 'Verified' && <Button size="sm" icon={<ShieldCheck className="size-3.5" />} onClick={() => setReview('verify')}>Verify</Button>}
        {can.review && e.verification !== 'Disputed' && <Button size="sm" icon={<ShieldAlert className="size-3.5" />} onClick={() => setReview('dispute')}>Dispute</Button>}
        {can.review && !inactive && <Button size="sm" icon={<Ban className="size-3.5" />} onClick={() => setReview('invalidate')}>Invalidate</Button>}
        {can.review && inactive && <Button size="sm" icon={<RotateCcw className="size-3.5" />} onClick={() => setReview('restore')}>Restore</Button>}
        {can.contribute && <Button size="sm" variant="ghost" icon={<GitMerge className="size-3.5" />} onClick={() => setConflict(true)}>Report conflict</Button>}
      </div>

      <Tabs
        value={tab}
        onChange={setTab}
        items={[
          { value: 'content', label: 'Content' },
          { value: 'evidence', label: 'Evidence', count: e.evidence.length },
          { value: 'history', label: 'History', count: d.revisions.length },
          { value: 'related', label: 'Related', count: d.related.length },
          { value: 'conflicts', label: 'Conflicts', count: d.conflicts.length },
          { value: 'feedback', label: 'Feedback', count: d.feedback.length },
        ]}
      />

      {tab === 'content' && (
        <div className="space-y-5">
          <Markdown source={e.content} />
          {e.tags.length > 0 && <div className="flex flex-wrap gap-1.5">{e.tags.map((t) => <Badge key={t} tone="outline">#{t}</Badge>)}</div>}
          <dl className="grid grid-cols-2 gap-x-6 gap-y-3 rounded-lg border border-border bg-surface-2 p-3 text-xs sm:grid-cols-3">
            <Meta label="Contributed by" value={<>{e.createdBy} <span className="text-subtle">({humanize(e.createdByType)})</span></>} />
            <Meta label="Repository" value={e.repositoryId ? <Link className="text-accent hover:underline" to={`/repositories/${e.repositoryId}`}>{e.repositoryName}</Link> : 'Workspace-wide'} />
            <Meta label="Version" value={`v${e.version} · updated ${fmtRelative(e.updatedAt)}`} />
            <Meta label="Retrievals" value={e.retrievalCount.toLocaleString()} />
            <Meta label="Usefulness" value={<span className="inline-flex items-center gap-2"><span className="inline-flex items-center gap-0.5 text-success"><ThumbsUp className="size-3" />{e.usefulCount}</span><span className="inline-flex items-center gap-0.5 text-danger"><ThumbsDown className="size-3" />{e.notUsefulCount}</span></span>} />
            <Meta label="Rank boost" value={e.rankBoost.toFixed(2)} />
          </dl>
          <div className="rounded-lg border border-border p-3">
            <div className="mb-2 text-xs font-medium">Was this useful?</div>
            <Textarea rows={2} placeholder="Optional comment" value={comment} onChange={(ev) => setComment(ev.target.value)} />
            <div className="mt-2 flex gap-2">
              <Button size="sm" icon={<ThumbsUp className="size-3.5" />} loading={feedback.isPending && feedback.variables === true} onClick={() => feedback.mutate(true)}>Helpful</Button>
              <Button size="sm" icon={<ThumbsDown className="size-3.5" />} loading={feedback.isPending && feedback.variables === false} onClick={() => feedback.mutate(false)}>Not helpful</Button>
            </div>
          </div>
        </div>
      )}
      {tab === 'evidence' && <EvidenceList evidence={e.evidence} />}
      {tab === 'history' && <RevisionHistory revisions={d.revisions} />}
      {tab === 'related' && (
        d.related.length === 0 ? <Empty text="No related knowledge." /> : (
          <ul className="space-y-1.5">
            {d.related.map((r) => (
              <li key={r.id}>
                <button type="button" onClick={() => onOpen(r.id)} className="w-full rounded-lg border border-border px-3 py-2 text-left hover:bg-surface-2">
                  <div className="text-[13px] font-medium">{r.title}</div>
                  <div className="mt-1 flex flex-wrap items-center gap-1.5"><Badge tone="accent">{humanize(r.type)}</Badge><KnowledgeStatusBadge status={r.status} /><VerificationBadge verification={r.verification} />{r.repositoryName && <span className="text-xs text-muted">{r.repositoryName}</span>}</div>
                </button>
              </li>
            ))}
          </ul>
        )
      )}
      {tab === 'conflicts' && (
        d.conflicts.length === 0 ? <Empty text="No conflicts reported." /> : (
          <ul className="space-y-2">
            {d.conflicts.map((c) => (
              <li key={c.id} className="rounded-lg border border-border p-3">
                <div className="flex flex-wrap items-center gap-1.5">
                  <Badge tone={c.status === 'Open' ? 'warning' : 'neutral'}>{c.status}</Badge>
                  <Badge tone="outline">{humanize(c.kind)}</Badge>
                  <span className="ml-auto text-xs text-subtle">{c.reportedBy} · {fmtRelative(c.createdAt)}</span>
                </div>
                <p className="mt-2 text-[13px]">{c.description}</p>
                {c.otherEntryId && <button type="button" className="mt-1 text-xs text-accent hover:underline" onClick={() => onOpen(c.otherEntryId === e.id ? c.knowledgeEntryId : c.otherEntryId!)}>vs. “{c.otherEntryId === e.id ? c.knowledgeTitle : c.otherTitle}”</button>}
                {c.resolution && <p className="mt-1 text-xs text-muted">Resolution: {c.resolution}</p>}
              </li>
            ))}
            <li><Link to="/learning?tab=conflicts" className="text-xs text-accent hover:underline">Resolve in Learning Center →</Link></li>
          </ul>
        )
      )}
      {tab === 'feedback' && (
        d.feedback.length === 0 ? <Empty text="No feedback yet." /> : (
          <ul className="divide-y divide-border rounded-lg border border-border">
            {d.feedback.map((f) => (
              <li key={f.id} className="flex items-start gap-3 px-3 py-2.5">
                {f.helpful ? <ThumbsUp className="mt-0.5 size-3.5 text-success" /> : <ThumbsDown className="mt-0.5 size-3.5 text-danger" />}
                <div className="min-w-0 flex-1">
                  <div className="text-[13px]">{f.comment || <span className="text-muted">{f.helpful ? 'Marked helpful' : 'Marked not helpful'}</span>}</div>
                  <div className="text-xs text-subtle">{f.actor} ({humanize(f.actorType)}) · {fmtRelative(f.createdAt)}</div>
                </div>
              </li>
            ))}
          </ul>
        )
      )}

      {editing && <EditKnowledgeDialog entry={e} open onClose={() => setEditing(false)} />}
      <ReviewDialog entryId={e.id} action={review} onClose={() => setReview(null)} />
      <ReportConflictDialog entry={e} open={conflict} onClose={() => setConflict(false)} candidates={d.related} />
    </div>
  )
}

function Meta({ label, value }: { label: string; value: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-muted">{label}</dt>
      <dd className="mt-0.5 truncate text-fg">{value}</dd>
    </div>
  )
}

function Empty({ text }: { text: string }) {
  return <p className="py-6 text-center text-[13px] text-muted">{text}</p>
}

export function evidenceLabel(ev: EvidenceDto): string {
  const lines = ev.startLine ? `:${ev.startLine}${ev.endLine && ev.endLine !== ev.startLine ? `-${ev.endLine}` : ''}` : ''
  const sha = ev.commitSha ? `@${shortSha(ev.commitSha)}` : ''
  return `${ev.repositoryName ?? 'workspace'}:${ev.filePath ?? ''}${lines}${sha}`
}

function EvidenceList({ evidence }: { evidence: EvidenceDto[] }) {
  if (evidence.length === 0) return <Empty text="No supporting evidence recorded. Unsupported knowledge ranks lower." />
  return (
    <ul className="space-y-2">
      {evidence.map((ev, i) => (
        <li key={i} className="overflow-hidden rounded-lg border border-border">
          <div className="flex items-center gap-2 bg-surface-2 px-3 py-2">
            <FileCode2 className="size-3.5 shrink-0 text-subtle" />
            <code className="min-w-0 flex-1 truncate font-mono text-xs" title={evidenceLabel(ev)}>{evidenceLabel(ev)}</code>
            {ev.verified ? <Badge tone="success"><ShieldCheck className="size-3" />verified</Badge> : <Badge tone="neutral">unverified</Badge>}
            {ev.url && <a href={ev.url} target="_blank" rel="noopener noreferrer nofollow" className="text-muted hover:text-fg" aria-label="Open source"><ExternalLink className="size-3.5" /></a>}
          </div>
          {ev.excerpt && <pre className="max-h-48 overflow-auto px-3 py-2 font-mono text-[11.5px] leading-relaxed whitespace-pre text-fg">{ev.excerpt}</pre>}
          <div className="border-t border-border px-3 py-1 text-[11px] text-subtle">captured {fmtDateTime(ev.capturedAt)}</div>
        </li>
      ))}
    </ul>
  )
}

function RevisionHistory({ revisions }: { revisions: KnowledgeRevisionDto[] }) {
  const sorted = useMemo(() => [...revisions].sort((a, b) => b.version - a.version), [revisions])
  const [selected, setSelected] = useState<number | null>(sorted[0]?.version ?? null)
  if (sorted.length === 0) return <Empty text="No revisions recorded." />
  const idx = sorted.findIndex((r) => r.version === selected)
  const current = sorted[idx]
  const previous = sorted[idx + 1]
  return (
    <div className="grid gap-4 md:grid-cols-[220px_1fr]">
      <ol className="space-y-1">
        {sorted.map((r) => (
          <li key={r.version}>
            <button type="button" onClick={() => setSelected(r.version)} className={cn('w-full rounded-lg border px-3 py-2 text-left', r.version === selected ? 'border-accent bg-accent-soft' : 'border-border hover:bg-surface-2')}>
              <div className="flex items-center gap-2 text-[13px] font-medium"><History className="size-3.5 text-subtle" />v{r.version}<span className="ml-auto"><KnowledgeStatusBadge status={r.status} /></span></div>
              <div className="mt-0.5 truncate text-xs text-muted">{r.changedBy} · {fmtRelative(r.createdAt)}</div>
              {r.changeReason && <div className="mt-0.5 truncate text-xs text-subtle" title={r.changeReason}>{r.changeReason}</div>}
            </button>
          </li>
        ))}
      </ol>
      {current && (
        <div className="min-w-0">
          <div className="mb-2 text-xs text-muted">
            {previous ? <>Changes from v{previous.version} → v{current.version}</> : <>Initial version</>}
            {' · '}confidence {Math.round(current.confidence * 100)}% · {humanize(current.verification)}
          </div>
          {previous && previous.title !== current.title && (
            <div className="mb-2 rounded-lg border border-border p-2 text-xs">
              <div className="text-danger line-through">{previous.title}</div>
              <div className="text-success">{current.title}</div>
            </div>
          )}
          <div className="overflow-auto rounded-lg border border-border bg-surface-2 font-mono text-[11.5px] leading-relaxed">
            {(previous ? diffLines(previous.content, current.content) : current.content.split('\n').map((t) => ({ kind: 'same' as const, text: t }))).map((l, i) => (
              <div key={i} className={cn('px-3 whitespace-pre-wrap', l.kind === 'add' && 'bg-success-soft text-success', l.kind === 'del' && 'bg-danger-soft text-danger')}>
                <span className="mr-2 inline-block w-3 text-subtle select-none">{l.kind === 'add' ? '+' : l.kind === 'del' ? '−' : ' '}</span>{l.text || ' '}
              </div>
            ))}
          </div>
        </div>
      )}
    </div>
  )
}
