import { useState, type ReactNode } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery } from '@tanstack/react-query'
import { AlertTriangle, BookOpen, Code2, FlaskConical, FolderGit2, Network, Play, Sparkles, Zap } from 'lucide-react'
import { searchApi } from '@/api/search'
import { graphApi } from '@/api/graph'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import { SYMBOL_KINDS, type CodeHitDto, type KnowledgeHitDto, type SymbolKind, type TaskContextDto } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Badge, Button, Card, CardHeader, Checkbox, CodeBlock, EmptyState, ErrorState, Field, Input, Kbd, Progress, Select, SkeletonRows, Tabs, Textarea } from '@/components/ui'
import { KnowledgeStatusBadge, OriginBadge, PageHeader, RiskBadge, VerificationBadge } from '@/components/domain'
import { Markdown } from '@/components/markdown'
import { cn, fmtNumber, humanize, isMac, shortSha } from '@/lib/utils'

type Mode = 'task' | 'code' | 'knowledge' | 'impact'

const PLACEHOLDERS: Record<Mode, string> = {
  task: 'Add a "cancelled" status to orders and make sure billing stops invoicing cancelled orders',
  code: 'where are orders persisted?',
  knowledge: 'how does billing learn about new orders?',
  impact: 'POST /api/orders',
}

export default function Playground() {
  const { workspaceId, workspace } = useWorkspace()
  const [mode, setMode] = useState<Mode>('task')
  const [query, setQuery] = useState('')
  const budget = workspace?.settings.defaultContextTokenBudget ?? 6000
  const [maxTokens, setMaxTokens] = useState<number | null>(null)
  const tokens = maxTokens ?? budget
  const [repoHints, setRepoHints] = useState<string[]>([])
  const [limit, setLimit] = useState(10)
  const [kind, setKind] = useState<SymbolKind | ''>('')
  const [includeProposed, setIncludeProposed] = useState(false)
  const [includeOutdated, setIncludeOutdated] = useState(false)
  const [changeDescription, setChangeDescription] = useState('')
  const [depth, setDepth] = useState(3)

  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const repoList = repos.data ?? []

  const task = useMutation({ mutationFn: () => searchApi.taskContext(workspaceId, { task: query.trim(), repositoryHints: repoHints.length ? repoList.filter((r) => repoHints.includes(r.id)).map((r) => r.name) : null, maxTokens: tokens }), meta: { silent: true } })
  const code = useMutation({ mutationFn: () => searchApi.code(workspaceId, { query: query.trim(), limit, kinds: kind ? [kind] : undefined, repositoryIds: repoHints.length ? repoHints : undefined }), meta: { silent: true } })
  const knowledge = useMutation({ mutationFn: () => searchApi.knowledge(workspaceId, { query: query.trim(), limit, includeProposed, includeOutdated }), meta: { silent: true } })
  const impact = useMutation({ mutationFn: () => graphApi.impact(workspaceId, { target: query.trim(), changeDescription: changeDescription.trim() || null, maxDepth: depth }), meta: { silent: true } })
  const active = { task, code, knowledge, impact }[mode]

  const run = () => {
    if (!query.trim()) return
    active.mutate()
  }

  return (
    <>
      <PageHeader icon={<FlaskConical />} title="Playground" description="Test retrieval exactly as agents see it — without starting a coding agent." />
      <Card className="mb-5">
        <div className="border-b border-border px-4 pt-2">
          <Tabs
            value={mode}
            onChange={setMode}
            className="border-0"
            items={[
              { value: 'task', label: 'Task context', icon: <Sparkles className="size-3.5" /> },
              { value: 'code', label: 'Code search', icon: <Code2 className="size-3.5" /> },
              { value: 'knowledge', label: 'Knowledge search', icon: <BookOpen className="size-3.5" /> },
              { value: 'impact', label: 'Impact analysis', icon: <Zap className="size-3.5" /> },
            ]}
          />
        </div>
        <div className="space-y-4 p-4">
          <Textarea
            rows={mode === 'task' ? 3 : 2}
            className="text-[14px]"
            value={query}
            placeholder={PLACEHOLDERS[mode]}
            onChange={(e) => setQuery(e.target.value)}
            onKeyDown={(e) => { if ((e.metaKey || e.ctrlKey) && e.key === 'Enter') { e.preventDefault(); run() } }}
            aria-label="Query"
          />
          <div className="flex flex-wrap items-end gap-4">
            {mode === 'task' && (
              <Field label={`Max tokens · ${fmtNumber(tokens)}`} className="w-64">
                <input type="range" min={500} max={32000} step={500} value={tokens} onChange={(e) => setMaxTokens(Number(e.target.value))} className="mt-2 w-full accent-[var(--accent)]" aria-label="Max tokens" />
              </Field>
            )}
            {(mode === 'task' || mode === 'code') && repoList.length > 0 && (
              <Field label={mode === 'task' ? 'Repository hints' : 'Repositories'} className="min-w-0 flex-1">
                <div className="flex flex-wrap gap-1">
                  {repoList.map((r) => {
                    const on = repoHints.includes(r.id)
                    return (
                      <button key={r.id} type="button" aria-pressed={on} onClick={() => setRepoHints((x) => (on ? x.filter((y) => y !== r.id) : [...x, r.id]))} className={cn('rounded-md border px-2 py-1 text-xs', on ? 'border-accent bg-accent-soft text-accent' : 'border-border text-muted hover:text-fg')}>
                        {r.name}
                      </button>
                    )
                  })}
                </div>
              </Field>
            )}
            {mode === 'code' && (
              <Field label="Kind" className="w-44">
                <Select value={kind} onChange={(e) => setKind(e.target.value as SymbolKind | '')}>
                  <option value="">Any kind</option>
                  {SYMBOL_KINDS.map((k) => <option key={k} value={k}>{humanize(k)}</option>)}
                </Select>
              </Field>
            )}
            {(mode === 'code' || mode === 'knowledge') && (
              <Field label="Limit" className="w-24">
                <Select value={limit} onChange={(e) => setLimit(Number(e.target.value))}>{[5, 10, 20, 50].map((n) => <option key={n} value={n}>{n}</option>)}</Select>
              </Field>
            )}
            {mode === 'knowledge' && (
              <div className="flex gap-4 pb-1.5">
                <Checkbox checked={includeProposed} onChange={setIncludeProposed} label="Include proposed" />
                <Checkbox checked={includeOutdated} onChange={setIncludeOutdated} label="Include outdated" />
              </div>
            )}
            {mode === 'impact' && (
              <>
                <Field label="Change description" className="min-w-64 flex-1"><Input value={changeDescription} onChange={(e) => setChangeDescription(e.target.value)} placeholder="Optional" /></Field>
                <Field label="Depth" className="w-24"><Select value={depth} onChange={(e) => setDepth(Number(e.target.value))}>{[1, 2, 3, 4, 5, 6].map((n) => <option key={n} value={n}>{n}</option>)}</Select></Field>
              </>
            )}
            <div className="ml-auto flex items-center gap-2">
              <span className="hidden text-xs text-subtle sm:inline"><Kbd>{isMac() ? '⌘' : 'Ctrl'}</Kbd> <Kbd>↵</Kbd></span>
              <Button variant="primary" icon={<Play className="size-3.5" />} loading={active.isPending} disabled={!query.trim()} onClick={run}>Run</Button>
            </div>
          </div>
        </div>
      </Card>

      {active.isPending ? <SkeletonRows rows={6} /> : active.isError ? (
        <Card><ErrorState error={active.error} onRetry={run} /></Card>
      ) : mode === 'task' && task.data ? <TaskContextView ctx={task.data} budget={tokens} />
        : mode === 'code' && code.data ? <CodeResults hits={code.data} />
        : mode === 'knowledge' && knowledge.data ? <KnowledgeResults hits={knowledge.data} />
        : mode === 'impact' && impact.data ? (
          <div className="space-y-4">
            <Card className="p-4">
              <div className="flex flex-wrap items-center gap-2">
                <RiskBadge level={impact.data.riskLevel} />
                <Badge tone="outline">{impact.data.matchedNodes.length} matched nodes</Badge>
                <Badge tone="outline">{impact.data.impacted.length} impacted</Badge>
                <Link to="/graph" className="ml-auto"><Button size="sm" icon={<Network className="size-3.5" />}>Explore in graph</Button></Link>
              </div>
              {impact.data.affectedRepositories.length > 0 && (
                <div className="mt-3 flex flex-wrap gap-2">
                  {impact.data.affectedRepositories.map((r) => <Badge key={r.id} tone="accent" title={r.reason}><FolderGit2 className="size-3" />{r.name} · {Math.round(r.score * 100)}%</Badge>)}
                </div>
              )}
            </Card>
            <div className="grid gap-4 lg:grid-cols-2">
              <Card><CardHeader title="Agent report" /><div className="p-4"><Markdown source={impact.data.markdown} /></div></Card>
              <div className="space-y-4">
                {impact.data.relatedCode.length > 0 && <CodeResults hits={impact.data.relatedCode} compact />}
                {impact.data.relatedKnowledge.length > 0 && <KnowledgeResults hits={impact.data.relatedKnowledge} compact />}
              </div>
            </div>
          </div>
        ) : (
          <Card><EmptyState icon={<FlaskConical />} title="Run a query" description="Results show scores, match reasons and source citations — the same data agents receive over MCP." /></Card>
        )}
    </>
  )
}

function TaskContextView({ ctx, budget }: { ctx: TaskContextDto; budget: number }) {
  const [raw, setRaw] = useState(false)
  const ratio = budget > 0 ? ctx.estimatedTokens / budget : 0
  const groups: [string, KnowledgeHitDto[]][] = [
    ['Knowledge', ctx.knowledge], ['Conventions', ctx.conventions], ['Prior solutions', ctx.priorSolutions], ['Decisions', ctx.decisions], ['Known issues', ctx.knownIssues],
  ]
  return (
    <div className="grid gap-4 xl:grid-cols-[minmax(0,1.1fr)_minmax(0,1fr)]">
      <Card className="min-w-0">
        <CardHeader
          title="What the agent receives"
          description={<span className="tabular-nums">{fmtNumber(ctx.estimatedTokens)} / {fmtNumber(budget)} tokens</span>}
          actions={<Tabs variant="pill" value={raw ? 'raw' : 'rendered'} onChange={(v) => setRaw(v === 'raw')} items={[{ value: 'rendered', label: 'Rendered' }, { value: 'raw', label: 'Markdown' }]} />}
        />
        <div className="px-4 pt-3"><Progress value={ratio * 100} tone={ratio > 1 ? 'danger' : ratio > 0.85 ? 'warning' : 'accent'} /></div>
        <div className="p-4">{raw ? <CodeBlock code={ctx.markdown} wrap maxHeight={720} /> : <Markdown source={ctx.markdown} />}</div>
      </Card>
      <div className="min-w-0 space-y-4">
        {ctx.warnings.length > 0 && (
          <Card className="border-warning/40 p-3">
            <ul className="space-y-1">{ctx.warnings.map((w, i) => <li key={i} className="flex items-start gap-2 text-[13px] text-warning"><AlertTriangle className="mt-0.5 size-3.5 shrink-0" />{w}</li>)}</ul>
          </Card>
        )}
        <Panel title="Affected repositories" count={ctx.affectedRepositories.length}>
          <ul className="space-y-1.5">
            {ctx.affectedRepositories.map((r) => (
              <li key={r.id} className="flex items-center gap-3">
                <Link to={`/repositories/${r.id}`} className="w-36 shrink-0 truncate text-[13px] font-medium hover:underline">{r.name}</Link>
                <Progress className="w-20 shrink-0" value={r.score * 100} />
                <span className="truncate text-xs text-muted" title={r.reason}>{r.reason}</span>
              </li>
            ))}
          </ul>
        </Panel>
        {ctx.relevantCode.length > 0 && <CodeResults hits={ctx.relevantCode} compact />}
        {groups.filter(([, hits]) => hits.length > 0).map(([title, hits]) => <KnowledgeResults key={title} title={title} hits={hits} compact />)}
        {ctx.relationships.length > 0 && (
          <Panel title="Cross-repository relationships" count={ctx.relationships.length}>
            <ul className="space-y-1 text-[13px]">
              {ctx.relationships.map((r, i) => (
                <li key={i} className="flex flex-wrap items-center gap-1.5">
                  <span className="font-medium">{r.sourceRepositoryName}</span>
                  <span className="text-xs text-muted">{humanize(r.kind)} →</span>
                  <span className="font-medium">{r.targetRepositoryName}</span>
                  <span className="truncate font-mono text-[11px] text-subtle">via {r.via}</span>
                </li>
              ))}
            </ul>
          </Panel>
        )}
      </div>
    </div>
  )
}

function Panel({ title, count, children }: { title: string; count?: number; children: ReactNode }) {
  return (
    <Card>
      <CardHeader title={title} actions={count !== undefined && <span className="text-xs text-subtle tabular-nums">{count}</span>} />
      <div className="p-4">{count === 0 ? <p className="text-xs text-muted">None</p> : children}</div>
    </Card>
  )
}

function Score({ value }: { value: number }) {
  return <span className="rounded bg-surface-3 px-1.5 py-0.5 font-mono text-[11px] text-fg tabular-nums" title="Retrieval score">{value.toFixed(3)}</span>
}

function Reasons({ reasons }: { reasons: string[] }) {
  if (!reasons.length) return null
  return <div className="mt-1.5 flex flex-wrap gap-1">{reasons.map((r) => <Badge key={r} tone="outline" className="font-normal">{r}</Badge>)}</div>
}

function CodeResults({ hits, compact }: { hits: CodeHitDto[]; compact?: boolean }) {
  if (hits.length === 0) return <Card><EmptyState compact icon={<Code2 />} title="No code matched" /></Card>
  return (
    <Card>
      <CardHeader title="Relevant code" actions={<span className="text-xs text-subtle">{hits.length}</span>} />
      <ul className="divide-y divide-border">
        {hits.map((h) => (
          <li key={h.symbolId} className="space-y-2 px-4 py-3">
            <div className="flex items-start gap-2">
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center gap-1.5">
                  <code className="font-mono text-[13px] font-medium">{h.name}</code>
                  <Badge tone="outline">{humanize(h.kind)}</Badge>
                </div>
                <Link to={`/repositories/${h.repositoryId}?tab=code`} className="mt-0.5 block truncate font-mono text-[11.5px] text-accent hover:underline" title={h.fullyQualifiedName}>
                  {h.repositoryName}:{h.filePath}:{h.startLine}-{h.endLine}@{shortSha(h.commitSha)}
                </Link>
              </div>
              <Score value={h.score} />
            </div>
            {h.summary && <p className="text-xs text-muted">{h.summary}</p>}
            {!compact && h.signature && <code className="block truncate font-mono text-[11.5px] text-muted">{h.signature}</code>}
            {h.snippet && <CodeBlock code={h.snippet} maxHeight={compact ? 140 : 240} />}
            <Reasons reasons={h.matchReasons} />
          </li>
        ))}
      </ul>
    </Card>
  )
}

function KnowledgeResults({ hits, compact, title = 'Knowledge' }: { hits: KnowledgeHitDto[]; compact?: boolean; title?: string }) {
  if (hits.length === 0) return <Card><EmptyState compact icon={<BookOpen />} title="No knowledge matched" /></Card>
  return (
    <Card>
      <CardHeader title={title} actions={<span className="text-xs text-subtle">{hits.length}</span>} />
      <ul className="divide-y divide-border">
        {hits.map((h) => (
          <li key={h.knowledge.id} className="px-4 py-3">
            <div className="flex items-start gap-2">
              <div className="min-w-0 flex-1">
                <Link to={`/knowledge?entry=${h.knowledge.id}`} className="text-[13px] font-medium hover:underline">{h.knowledge.title}</Link>
                <div className="mt-1 flex flex-wrap items-center gap-1.5">
                  <Badge tone="accent">{humanize(h.knowledge.type)}</Badge>
                  <KnowledgeStatusBadge status={h.knowledge.status} />
                  <VerificationBadge verification={h.knowledge.verification} />
                  <OriginBadge origin={h.knowledge.origin} />
                  {h.knowledge.repositoryName && <span className="text-[11px] text-muted">{h.knowledge.repositoryName}</span>}
                </div>
              </div>
              <Score value={h.score} />
            </div>
            {!compact && <div className="mt-2 max-h-48 overflow-hidden"><Markdown className="text-[12.5px]" source={h.knowledge.content} /></div>}
            <Reasons reasons={h.matchReasons} />
          </li>
        ))}
      </ul>
    </Card>
  )
}
