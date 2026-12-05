import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, Trash2 } from 'lucide-react'
import { knowledgeApi, learningApi } from '@/api/knowledge'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import {
  CONFLICT_KINDS, KNOWLEDGE_TYPES, type ConflictKind, type EvidenceInput, type KnowledgeSummaryDto, type KnowledgeType,
  type ProposeKnowledgeResult, type ReviewAction,
} from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Button, Dialog, Field, Input, Select, Textarea, useToast } from '@/components/ui'
import { humanize, splitList } from '@/lib/utils'

export function useInvalidateKnowledge() {
  const { workspaceId } = useWorkspace()
  const qc = useQueryClient()
  return () => {
    for (const a of ['knowledge', 'learning', 'conflicts', 'stats'] as const) void qc.invalidateQueries({ queryKey: qk.area(workspaceId, a) })
  }
}

export function EditKnowledgeDialog({ entry, open, onClose }: { entry: KnowledgeSummaryDto; open: boolean; onClose: () => void }) {
  const { workspaceId } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const [title, setTitle] = useState(entry.title)
  const [content, setContent] = useState(entry.content)
  const [type, setType] = useState<KnowledgeType>(entry.type)
  const [tags, setTags] = useState(entry.tags.join(', '))
  const [reason, setReason] = useState('')
  const m = useMutation({
    mutationFn: () => knowledgeApi.edit(workspaceId, entry.id, { title: title.trim(), content, tags: splitList(tags), type, reason: reason.trim() || null }),
    onSuccess: () => {
      invalidate()
      toast({ title: 'Knowledge updated', description: 'A new revision was recorded.', variant: 'success' })
      onClose()
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      size="xl"
      title="Edit knowledge"
      description={`Editing creates revision v${entry.version + 1}. Origin becomes human-authored.`}
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant="primary" loading={m.isPending} disabled={!title.trim() || !content.trim()} onClick={() => m.mutate()}>Save revision</Button></>}
    >
      <div className="space-y-4">
        <div className="grid gap-4 sm:grid-cols-[1fr_200px]">
          <Field label="Title"><Input data-autofocus value={title} onChange={(e) => setTitle(e.target.value)} /></Field>
          <Field label="Type">
            <Select value={type} onChange={(e) => setType(e.target.value as KnowledgeType)}>
              {KNOWLEDGE_TYPES.map((t) => <option key={t} value={t}>{humanize(t)}</option>)}
            </Select>
          </Field>
        </div>
        <Field label="Content" hint="Markdown supported."><Textarea rows={14} className="font-mono text-[12.5px]" value={content} onChange={(e) => setContent(e.target.value)} /></Field>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Tags" hint="Comma separated."><Input value={tags} onChange={(e) => setTags(e.target.value)} /></Field>
          <Field label="Reason for change"><Input value={reason} onChange={(e) => setReason(e.target.value)} placeholder="Clarified retry semantics" /></Field>
        </div>
      </div>
    </Dialog>
  )
}

const REVIEW_COPY: Record<ReviewAction, { title: string; label: string; danger?: boolean; reasonRequired?: boolean; description: string }> = {
  approve: { title: 'Approve knowledge', label: 'Approve', description: 'The entry becomes active and retrievable by agents.' },
  reject: { title: 'Reject knowledge', label: 'Reject', danger: true, reasonRequired: true, description: 'The entry will not be served to agents.' },
  verify: { title: 'Mark as verified', label: 'Verify', description: 'Confirms this entry is accurate. Verified knowledge ranks higher.' },
  dispute: { title: 'Dispute knowledge', label: 'Dispute', danger: true, reasonRequired: true, description: 'Flags the entry as possibly wrong; agents see a warning marker.' },
  invalidate: { title: 'Invalidate knowledge', label: 'Invalidate', danger: true, reasonRequired: true, description: 'Marks the entry outdated so it is no longer retrieved by default.' },
  restore: { title: 'Restore knowledge', label: 'Restore', description: 'Returns the entry to active status.' },
}

export function ReviewDialog({ entryId, action, onClose }: { entryId: string; action: ReviewAction | null; onClose: () => void }) {
  const { workspaceId } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const [reason, setReason] = useState('')
  const m = useMutation({
    mutationFn: (a: ReviewAction) => knowledgeApi.review(workspaceId, entryId, { action: a, reason: reason.trim() || null }),
    onSuccess: (_r, a) => {
      invalidate()
      toast({ title: `${REVIEW_COPY[a].label} — done`, variant: 'success' })
      setReason('')
      onClose()
    },
  })
  if (!action) return null
  const copy = REVIEW_COPY[action]
  return (
    <Dialog
      open
      size="sm"
      onClose={onClose}
      title={copy.title}
      description={copy.description}
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant={copy.danger ? 'danger' : 'primary'} loading={m.isPending} disabled={copy.reasonRequired && !reason.trim()} onClick={() => m.mutate(action)}>{copy.label}</Button></>}
    >
      <Field label={`Reason${copy.reasonRequired ? '' : ' (optional)'}`}><Textarea data-autofocus rows={3} value={reason} onChange={(e) => setReason(e.target.value)} /></Field>
    </Dialog>
  )
}

export function ReportConflictDialog({ entry, open, onClose, candidates }: { entry: KnowledgeSummaryDto; open: boolean; onClose: () => void; candidates: KnowledgeSummaryDto[] }) {
  const { workspaceId } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const [kind, setKind] = useState<ConflictKind>('Contradiction')
  const [description, setDescription] = useState('')
  const [other, setOther] = useState('')
  const m = useMutation({
    mutationFn: () => learningApi.reportConflict(workspaceId, { knowledgeEntryId: entry.id, kind, description: description.trim(), otherEntryId: other.trim() || null }),
    onSuccess: () => {
      invalidate()
      toast({ title: 'Conflict reported', description: 'It now appears in the Learning Center for resolution.', variant: 'success' })
      setDescription('')
      setOther('')
      onClose()
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      title="Report a conflict"
      description={<>About “{entry.title}”</>}
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant="primary" loading={m.isPending} disabled={!description.trim()} onClick={() => m.mutate()}>Report</Button></>}
    >
      <div className="space-y-4">
        <Field label="Kind">
          <Select value={kind} onChange={(e) => setKind(e.target.value as ConflictKind)}>
            {CONFLICT_KINDS.map((k) => <option key={k} value={k}>{humanize(k)}</option>)}
          </Select>
        </Field>
        <Field label="Conflicting entry" hint="Optional — choose a related entry or paste an entry id.">
          {candidates.length > 0 ? (
            <Select value={other} onChange={(e) => setOther(e.target.value)}>
              <option value="">None</option>
              {candidates.filter((c) => c.id !== entry.id).map((c) => <option key={c.id} value={c.id}>{c.title}</option>)}
            </Select>
          ) : (
            <Input className="font-mono" value={other} onChange={(e) => setOther(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
          )}
        </Field>
        <Field label="Description"><Textarea data-autofocus rows={4} value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Entry says retries are 3, but OrderService uses 5 since commit abc123." /></Field>
      </div>
    </Dialog>
  )
}

interface EvidenceRow extends EvidenceInput {
  key: number
}

export function CreateKnowledgeDialog({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated?: (r: ProposeKnowledgeResult) => void }) {
  const { workspaceId } = useWorkspace()
  const invalidate = useInvalidateKnowledge()
  const { toast } = useToast()
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId), enabled: open })
  const [type, setType] = useState<KnowledgeType>('Convention')
  const [title, setTitle] = useState('')
  const [content, setContent] = useState('')
  const [tags, setTags] = useState('')
  const [repository, setRepository] = useState('')
  const [confidence, setConfidence] = useState(0.9)
  const [evidence, setEvidence] = useState<EvidenceRow[]>([])
  const reset = () => { setTitle(''); setContent(''); setTags(''); setRepository(''); setEvidence([]); setConfidence(0.9) }
  const m = useMutation({
    mutationFn: () =>
      knowledgeApi.create(workspaceId, {
        type,
        title: title.trim(),
        content,
        tags: splitList(tags),
        repository: repository || null,
        confidence,
        evidence: evidence
          .filter((e) => e.filePath?.trim() || e.url?.trim())
          .map((e) => ({
            repository: e.repository || repository || null,
            filePath: e.filePath?.trim() || null,
            startLine: e.startLine ?? null,
            endLine: e.endLine ?? null,
            url: e.url?.trim() || null,
          })),
      }),
    onSuccess: (r) => {
      invalidate()
      toast({
        title: r.duplicateOfId ? 'Possible duplicate detected' : `Knowledge ${humanize(r.status).toLowerCase()}`,
        description: [r.message, ...(r.validationWarnings ?? [])].filter(Boolean).join(' · '),
        variant: r.duplicateOfId ? 'info' : 'success',
      })
      reset()
      onClose()
      onCreated?.(r)
    },
  })
  const setRow = (key: number, patch: Partial<EvidenceRow>) => setEvidence((rows) => rows.map((r) => (r.key === key ? { ...r, ...patch } : r)))
  return (
    <Dialog
      open={open}
      onClose={onClose}
      size="xl"
      title="Write knowledge"
      description="Human-authored knowledge is shared with every agent in this workspace. Evidence links make it verifiable."
      footer={<><Button variant="ghost" onClick={onClose}>Cancel</Button><Button variant="primary" loading={m.isPending} disabled={!title.trim() || !content.trim()} onClick={() => m.mutate()}>Create</Button></>}
    >
      <div className="space-y-4">
        <div className="grid gap-4 sm:grid-cols-[1fr_200px]">
          <Field label="Title"><Input data-autofocus value={title} onChange={(e) => setTitle(e.target.value)} placeholder="Orders are idempotent on the client-supplied requestId" /></Field>
          <Field label="Type">
            <Select value={type} onChange={(e) => setType(e.target.value as KnowledgeType)}>
              {KNOWLEDGE_TYPES.map((t) => <option key={t} value={t}>{humanize(t)}</option>)}
            </Select>
          </Field>
        </div>
        <Field label="Content" hint="Markdown supported. Be specific: what, where, why, and how to apply it."><Textarea rows={10} className="font-mono text-[12.5px]" value={content} onChange={(e) => setContent(e.target.value)} /></Field>
        <div className="grid gap-4 sm:grid-cols-3">
          <Field label="Repository" hint="Empty = workspace-wide.">
            <Select value={repository} onChange={(e) => setRepository(e.target.value)}>
              <option value="">Workspace-wide</option>
              {(repos.data ?? []).map((r) => <option key={r.id} value={r.name}>{r.name}</option>)}
            </Select>
          </Field>
          <Field label="Tags" hint="Comma separated."><Input value={tags} onChange={(e) => setTags(e.target.value)} placeholder="orders, idempotency" /></Field>
          <Field label={`Confidence · ${Math.round(confidence * 100)}%`}>
            <input type="range" min={0} max={1} step={0.05} value={confidence} onChange={(e) => setConfidence(Number(e.target.value))} className="mt-2 w-full accent-[var(--accent)]" />
          </Field>
        </div>
        <div>
          <div className="mb-2 flex items-center justify-between">
            <span className="text-xs font-medium">Evidence</span>
            <Button size="xs" variant="ghost" icon={<Plus className="size-3" />} onClick={() => setEvidence((r) => [...r, { key: Date.now() }])}>Add evidence</Button>
          </div>
          {evidence.length === 0 && <p className="text-xs text-muted">No evidence yet. Link the files and lines that support this entry.</p>}
          <div className="space-y-2">
            {evidence.map((row) => (
              <div key={row.key} className="grid grid-cols-[1fr_2fr_70px_70px_auto] items-center gap-2">
                <Select value={row.repository ?? ''} onChange={(e) => setRow(row.key, { repository: e.target.value || null })} aria-label="Evidence repository">
                  <option value="">{repository || 'Repository'}</option>
                  {(repos.data ?? []).map((r) => <option key={r.id} value={r.name}>{r.name}</option>)}
                </Select>
                <Input className="font-mono" placeholder="src/Orders/OrderService.cs" value={row.filePath ?? ''} onChange={(e) => setRow(row.key, { filePath: e.target.value })} aria-label="File path" />
                <Input type="number" placeholder="from" value={row.startLine ?? ''} onChange={(e) => setRow(row.key, { startLine: e.target.value ? Number(e.target.value) : null })} aria-label="Start line" />
                <Input type="number" placeholder="to" value={row.endLine ?? ''} onChange={(e) => setRow(row.key, { endLine: e.target.value ? Number(e.target.value) : null })} aria-label="End line" />
                <Button size="icon-sm" variant="ghost" aria-label="Remove evidence" onClick={() => setEvidence((r) => r.filter((x) => x.key !== row.key))}><Trash2 className="size-3.5" /></Button>
              </div>
            ))}
          </div>
        </div>
      </div>
    </Dialog>
  )
}
