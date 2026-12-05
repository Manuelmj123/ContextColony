import { useState, type ReactNode } from 'react'
import { useSearchParams } from 'react-router'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { BookOpen, Plus, Search, ThumbsDown, ThumbsUp, X } from 'lucide-react'
import { knowledgeApi } from '@/api/knowledge'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import {
  KNOWLEDGE_ORIGINS, KNOWLEDGE_STATUSES, KNOWLEDGE_TYPES, VERIFICATION_STATUSES, type KnowledgeOrigin, type KnowledgeStatus,
  type KnowledgeSummaryDto, type KnowledgeType, type VerificationStatus,
} from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { useDebounced } from '@/lib/hooks'
import { Badge, Button, Card, EmptyState, ErrorState, Input, Meter, Pagination, Select, SkeletonRows } from '@/components/ui'
import { KnowledgeStatusBadge, OriginBadge, PageHeader, VerificationBadge } from '@/components/domain'
import { KnowledgeSheet } from '@/features/knowledge-sheet'
import { CreateKnowledgeDialog } from '@/features/knowledge-dialogs'
import { stripMarkdown } from '@/lib/diff'
import { cn, fmtRelative, humanize } from '@/lib/utils'

export default function Knowledge() {
  const { workspaceId, can } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const entry = params.get('entry')
  const creating = params.get('new') === '1'
  const update = (patch: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [k, v] of Object.entries(patch)) {
      if (v === null || v === '') next.delete(k)
      else next.set(k, v)
    }
    setParams(next, { replace: true })
  }

  const [query, setQuery] = useState(params.get('q') ?? '')
  const [types, setTypes] = useState<KnowledgeType[]>([])
  const [statuses, setStatuses] = useState<KnowledgeStatus[]>([])
  const [origin, setOrigin] = useState<KnowledgeOrigin | ''>('')
  const [verification, setVerification] = useState<VerificationStatus | ''>('')
  const [repositoryId, setRepositoryId] = useState(params.get('repositoryId') ?? '')
  const [page, setPage] = useState(1)
  const q = useDebounced(query.trim(), 300)

  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const list = useQuery({
    queryKey: [...qk.area(workspaceId, 'knowledge'), 'list', { q, types, statuses, repositoryId, page }],
    queryFn: () => knowledgeApi.list(workspaceId, { query: q || undefined, types, statuses, repositoryId: repositoryId || undefined, page, pageSize: 25 }),
    placeholderData: keepPreviousData,
  })
  // Origin & verification are refined client-side on the current page (not REST filter params).
  const items = (list.data?.items ?? []).filter((k) => (!origin || k.origin === origin) && (!verification || k.verification === verification))
  const filtersActive = !!(q || types.length || statuses.length || origin || verification || repositoryId)
  const resetPage = () => setPage(1)

  return (
    <>
      <PageHeader
        icon={<BookOpen />}
        title="Knowledge explorer"
        description="Search, inspect, verify and curate everything the colony knows."
        actions={can.contribute && <Button variant="primary" icon={<Plus className="size-3.5" />} onClick={() => update({ new: '1' })}>Write knowledge</Button>}
      />
      <div className="grid gap-4 lg:grid-cols-[240px_1fr]">
        <aside className="space-y-4">
          <Card className="space-y-4 p-3">
            <FilterGroup title="Type">
              <MultiChips all={KNOWLEDGE_TYPES} value={types} onChange={(v) => { setTypes(v); resetPage() }} />
            </FilterGroup>
            <FilterGroup title="Status">
              <MultiChips all={KNOWLEDGE_STATUSES} value={statuses} onChange={(v) => { setStatuses(v); resetPage() }} />
            </FilterGroup>
            <FilterGroup title="Origin">
              <Select value={origin} onChange={(e) => setOrigin(e.target.value as KnowledgeOrigin | '')} aria-label="Origin">
                <option value="">Any origin</option>
                {KNOWLEDGE_ORIGINS.map((o) => <option key={o} value={o}>{humanize(o)}</option>)}
              </Select>
            </FilterGroup>
            <FilterGroup title="Verification">
              <Select value={verification} onChange={(e) => setVerification(e.target.value as VerificationStatus | '')} aria-label="Verification">
                <option value="">Any</option>
                {VERIFICATION_STATUSES.map((o) => <option key={o} value={o}>{o}</option>)}
              </Select>
            </FilterGroup>
            <FilterGroup title="Repository">
              <Select value={repositoryId} onChange={(e) => { setRepositoryId(e.target.value); resetPage() }} aria-label="Repository">
                <option value="">All repositories</option>
                {(repos.data ?? []).map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
              </Select>
            </FilterGroup>
            {filtersActive && (
              <Button size="sm" variant="ghost" icon={<X className="size-3.5" />} onClick={() => { setQuery(''); setTypes([]); setStatuses([]); setOrigin(''); setVerification(''); setRepositoryId(''); resetPage() }}>
                Clear filters
              </Button>
            )}
          </Card>
        </aside>
        <div className="min-w-0 space-y-3">
          <Input
            icon={<Search className="size-4" />}
            className="[&_input]:h-10 [&_input]:text-sm"
            placeholder="Search knowledge — e.g. “how are order refunds processed?”"
            value={query}
            onChange={(e) => { setQuery(e.target.value); resetPage() }}
          />
          {list.isPending ? <SkeletonRows rows={6} /> : list.isError ? (
            <Card><ErrorState error={list.error} onRetry={() => void list.refetch()} /></Card>
          ) : list.data.total === 0 ? (
            <Card>
              <EmptyState
                icon={<BookOpen />}
                title={filtersActive ? 'No knowledge matches' : 'No knowledge yet'}
                description={filtersActive ? 'Try a broader search or remove filters.' : 'Knowledge is extracted while repositories are indexed and grows as agents contribute what they learn. You can also write entries yourself.'}
                action={!filtersActive && can.contribute && <Button variant="primary" onClick={() => update({ new: '1' })}>Write the first entry</Button>}
              />
            </Card>
          ) : (
            <Card className={cn(list.isPlaceholderData && 'opacity-70')}>
              <div className="flex items-center justify-between border-b border-border px-4 py-2 text-xs text-muted">
                <span>{list.data.total.toLocaleString()} entries{(origin || verification) && ` · ${items.length} shown after origin/verification filter`}</span>
              </div>
              <ul className="divide-y divide-border">
                {items.map((k) => <KnowledgeRow key={k.id} k={k} active={k.id === entry} onOpen={() => update({ entry: k.id })} />)}
              </ul>
              <Pagination page={list.data.page} pageSize={list.data.pageSize} total={list.data.total} onPage={setPage} />
            </Card>
          )}
        </div>
      </div>
      <KnowledgeSheet entryId={entry} onClose={() => update({ entry: null })} onOpen={(id) => update({ entry: id })} />
      <CreateKnowledgeDialog open={creating} onClose={() => update({ new: null })} onCreated={(r) => update({ new: null, entry: r.duplicateOfId ?? r.id })} />
    </>
  )
}

function FilterGroup({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div>
      <div className="mb-1.5 text-[11px] font-medium tracking-wide text-subtle uppercase">{title}</div>
      {children}
    </div>
  )
}

function MultiChips<T extends string>({ all, value, onChange }: { all: T[]; value: T[]; onChange: (v: T[]) => void }) {
  return (
    <div className="flex flex-wrap gap-1">
      {all.map((t) => {
        const on = value.includes(t)
        return (
          <button
            key={t}
            type="button"
            aria-pressed={on}
            onClick={() => onChange(on ? value.filter((x) => x !== t) : [...value, t])}
            className={cn('rounded-md border px-1.5 py-0.5 text-[11px] transition-colors', on ? 'border-accent bg-accent-soft text-accent' : 'border-border text-muted hover:text-fg')}
          >
            {humanize(t)}
          </button>
        )
      })}
    </div>
  )
}

function KnowledgeRow({ k, onOpen, active }: { k: KnowledgeSummaryDto; onOpen: () => void; active: boolean }) {
  return (
    <li>
      <button type="button" onClick={onOpen} className={cn('w-full px-4 py-3 text-left transition-colors hover:bg-surface-2', active && 'bg-surface-2')}>
        <div className="flex items-start gap-3">
          <div className="min-w-0 flex-1">
            <div className="flex flex-wrap items-center gap-1.5">
              <span className="text-[13.5px] font-medium text-fg">{k.title}</span>
            </div>
            <p className="mt-1 line-clamp-2 text-xs text-muted">{stripMarkdown(k.content)}</p>
            <div className="mt-2 flex flex-wrap items-center gap-1.5">
              <Badge tone="accent">{humanize(k.type)}</Badge>
              <KnowledgeStatusBadge status={k.status} />
              <VerificationBadge verification={k.verification} />
              <OriginBadge origin={k.origin} />
              {k.repositoryName && <Badge tone="outline">{k.repositoryName}</Badge>}
              {k.evidence.length > 0 && <span className="text-[11px] text-subtle">{k.evidence.length} evidence</span>}
            </div>
          </div>
          <div className="hidden shrink-0 flex-col items-end gap-1.5 sm:flex">
            <Meter value={k.confidence} label="Confidence" />
            <div className="flex items-center gap-2 text-[11px] text-muted tabular-nums">
              <span className="inline-flex items-center gap-0.5"><ThumbsUp className="size-3" />{k.usefulCount}</span>
              <span className="inline-flex items-center gap-0.5"><ThumbsDown className="size-3" />{k.notUsefulCount}</span>
              <span>{k.retrievalCount} uses</span>
            </div>
            <span className="text-[11px] text-subtle">{fmtRelative(k.updatedAt)}</span>
          </div>
        </div>
      </button>
    </li>
  )
}
