import { useCallback, useMemo, useState, type ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Background, BackgroundVariant, Controls, MarkerType, MiniMap, Panel, ReactFlow, ReactFlowProvider, useReactFlow, type Edge,
} from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import {
  ArrowDownLeft, ArrowUpRight, BookOpen, ChevronDown, FolderGit2, Layers, Loader2, LocateFixed, Network, Search, X, Zap,
} from 'lucide-react'
import { graphApi } from '@/api/graph'
import { repositoriesApi } from '@/api/repositories'
import { workspacesApi } from '@/api/workspaces'
import { qk } from '@/api/keys'
import { GRAPH_NODE_KINDS, type GraphDto, type GraphEdgeDto, type GraphNodeDto, type GraphNodeKind, type ImpactDto } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { useTheme } from '@/lib/theme'
import {
  Badge, Button, Card, Checkbox, EmptyState, ErrorState, Field, Input, Popover, Select, Switch, Textarea,
} from '@/components/ui'
import { PageHeader, RiskBadge } from '@/components/domain'
import { Markdown } from '@/components/markdown'
import { cn, humanize } from '@/lib/utils'
import { KIND_STYLE, depthColor, nodeTypes, type ColonyFlowNode, type NodeState } from './graph-style'
import { layoutGraph } from './layout'

const LARGE_GRAPH_THRESHOLD = 300

export default function GraphPage() {
  return (
    <ReactFlowProvider>
      <GraphExplorer />
    </ReactFlowProvider>
  )
}

function GraphExplorer() {
  const { workspaceId } = useWorkspace()
  const [params] = useSearchParams()
  const initialRepo = params.get('repositoryId')
  const [repoIds, setRepoIds] = useState<string[]>(initialRepo ? [initialRepo] : [])
  const [kinds, setKinds] = useState<GraphNodeKind[]>([])
  const [repoLevelOverride, setRepoLevelOverride] = useState<boolean | null>(initialRepo ? false : null)
  const [hovered, setHovered] = useState<string | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [impactOpen, setImpactOpen] = useState(false)
  const [impact, setImpact] = useState<ImpactDto | null>(null)
  const [impactTarget, setImpactTarget] = useState('')

  const stats = useQuery({ queryKey: qk.area(workspaceId, 'stats'), queryFn: () => workspacesApi.stats(workspaceId) })
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const autoRepoLevel = (stats.data?.graphNodes ?? 0) > LARGE_GRAPH_THRESHOLD
  const repoLevel = repoLevelOverride ?? autoRepoLevel

  const graph = useQuery({
    queryKey: [...qk.area(workspaceId, 'graph'), { repoIds, kinds, repoLevel }],
    queryFn: () => graphApi.graph(workspaceId, { repositoryIds: repoIds, kinds, repositoryLevelOnly: repoLevel }),
    enabled: stats.isSuccess || stats.isError,
    staleTime: 60_000,
  })

  const large = repoLevel
  const layout = useQuery({
    queryKey: ['graph-layout', workspaceId, graph.dataUpdatedAt, repoLevel, kinds, repoIds],
    queryFn: () => layoutGraph(graph.data!, large),
    enabled: !!graph.data && graph.data.nodes.length > 0,
    staleTime: Infinity,
    gcTime: 60_000,
  })

  const openImpact = useCallback((target: string) => {
    setImpactTarget(target)
    setImpactOpen(true)
  }, [])

  const loading = graph.isPending || (graph.data && graph.data.nodes.length > 0 && layout.isPending)

  return (
    <>
      <PageHeader
        icon={<Network />}
        title="Architecture graph"
        description="Applications, APIs, data stores, messaging and dependencies across every repository."
        actions={
          <Button variant={impactOpen ? 'primary' : 'secondary'} icon={<Zap className="size-3.5" />} onClick={() => { setImpactOpen((o) => !o); if (impactOpen) setImpact(null) }}>
            Change impact
          </Button>
        }
      />
      <Card className="relative h-[calc(100vh-190px)] min-h-[520px] overflow-hidden">
        <Toolbar
          repoLevel={repoLevel}
          onRepoLevel={setRepoLevelOverride}
          autoRepoLevel={autoRepoLevel}
          repos={(repos.data ?? []).map((r) => ({ id: r.id, name: r.name }))}
          repoIds={repoIds}
          onRepoIds={setRepoIds}
          kinds={kinds}
          onKinds={setKinds}
          graph={graph.data}
          onFocus={setSelected}
        />
        {graph.isError ? (
          <ErrorState className="pt-24" error={graph.error} onRetry={() => void graph.refetch()} />
        ) : loading ? (
          <div className="flex h-full items-center justify-center gap-2 text-[13px] text-muted">
            <Loader2 className="size-4 animate-spin" /> {graph.isPending ? 'Loading graph…' : `Laying out ${graph.data?.nodes.length ?? 0} nodes…`}
          </div>
        ) : !graph.data || graph.data.nodes.length === 0 ? (
          <EmptyState
            className="pt-24"
            icon={<Network />}
            title={repoIds.length || kinds.length ? 'Nothing matches these filters' : 'The graph is empty'}
            description={repoIds.length || kinds.length ? 'Try removing some filters.' : 'The architecture graph is built while repositories are indexed: endpoints, tables, topics, packages and the links between them.'}
            action={!(repoIds.length || kinds.length) && <Link to="/repositories?add=1"><Button variant="primary">Add repository</Button></Link>}
          />
        ) : (
          <div className="absolute inset-x-0 top-12 bottom-0">
          <FlowCanvas
            key={JSON.stringify([repoIds, kinds, repoLevel])}
            graph={graph.data}
            positions={layout.data ?? {}}
            large={large}
            hovered={hovered}
            selected={selected}
            impact={impact}
            onHover={setHovered}
            onSelect={setSelected}
          />
          </div>
        )}
        {graph.data && graph.data.nodes.length >= 1500 && (
          <div className="absolute bottom-3 left-1/2 z-10 -translate-x-1/2 rounded-lg border border-warning/40 bg-warning-soft px-3 py-1.5 text-xs text-warning">
            Showing the first {graph.data.nodes.length} nodes — filter by repository or kind to see more detail.
          </div>
        )}
        {impactOpen ? (
          <SidePanel onClose={() => { setImpactOpen(false); setImpact(null) }} title="Change impact analysis">
            <ImpactPanel target={impactTarget} onTarget={setImpactTarget} result={impact} onResult={setImpact} graph={graph.data} onFocus={setSelected} />
          </SidePanel>
        ) : selected && graph.data ? (
          <SidePanel onClose={() => setSelected(null)} title="Node details">
            <NodeDetails graph={graph.data} id={selected} onSelect={setSelected} onImpact={openImpact} />
          </SidePanel>
        ) : null}
      </Card>
    </>
  )
}

// ---------------------------------------------------------------- canvas

function resolveCssColor(v: string): string {
  const m = /^var\((--[^)]+)\)$/.exec(v)
  if (!m) return v
  return getComputedStyle(document.documentElement).getPropertyValue(m[1]).trim() || '#888'
}

function FlowCanvas({
  graph, positions, large, hovered, selected, impact, onHover, onSelect,
}: {
  graph: GraphDto
  positions: Record<string, { x: number; y: number }>
  large: boolean
  hovered: string | null
  selected: string | null
  impact: ImpactDto | null
  onHover: (id: string | null) => void
  onSelect: (id: string | null) => void
}) {
  const { resolved } = useTheme()
  const focusId = hovered ?? selected

  const adjacency = useMemo(() => {
    const m = new Map<string, Set<string>>()
    for (const e of graph.edges) {
      if (!m.has(e.source)) m.set(e.source, new Set())
      if (!m.has(e.target)) m.set(e.target, new Set())
      m.get(e.source)!.add(e.target)
      m.get(e.target)!.add(e.source)
    }
    return m
  }, [graph])

  // nodeId -> impact depth
  const impactDepth = useMemo(() => {
    if (!impact) return null
    const byKey = new Map(graph.nodes.map((n) => [n.key, n.id]))
    const repoNode = new Map(graph.nodes.filter((n) => n.kind === 'Repository' && n.repositoryId).map((n) => [n.repositoryId!, n.id]))
    const depth = new Map<string, number>()
    const put = (id: string | undefined, d: number) => {
      if (!id) return
      const cur = depth.get(id)
      if (cur === undefined || d < cur) depth.set(id, d)
    }
    for (const n of impact.matchedNodes) put(byKey.get(n.key) ?? (graph.nodes.some((x) => x.id === n.id) ? n.id : undefined) ?? (n.repositoryId ? repoNode.get(n.repositoryId) : undefined), 0)
    for (const it of impact.impacted) put(byKey.get(it.nodeKey) ?? (it.repositoryId ? repoNode.get(it.repositoryId) : undefined), it.depth)
    return depth
  }, [impact, graph])

  const nodes: ColonyFlowNode[] = useMemo(() => {
    const neighbors = focusId ? adjacency.get(focusId) : undefined
    return graph.nodes.map((n) => {
      let state: NodeState = 'normal'
      if (impactDepth) state = impactDepth.has(n.id) ? 'normal' : 'dim'
      else if (focusId) state = n.id === focusId ? 'focus' : neighbors?.has(n.id) ? 'neighbor' : 'dim'
      return {
        id: n.id,
        type: 'colony',
        position: positions[n.id] ?? { x: 0, y: 0 },
        data: { node: n, state, impactDepth: impactDepth?.get(n.id) ?? null, large },
        selected: n.id === selected,
        draggable: false,
        connectable: false,
      }
    })
  }, [graph, positions, focusId, adjacency, impactDepth, large, selected])

  const edges: Edge[] = useMemo(() => {
    const showLabels = large && graph.edges.length <= 120
    return graph.edges.map((e) => {
      let stroke = e.crossRepository ? 'var(--accent)' : 'var(--border-strong)'
      let opacity = 1
      let width = e.crossRepository ? 1.6 : 1.1
      if (impactDepth) {
        const a = impactDepth.get(e.source)
        const b = impactDepth.get(e.target)
        if (a !== undefined && b !== undefined) {
          stroke = depthColor(Math.max(a, b))
          width = 2.2
        } else opacity = 0.08
      } else if (focusId) {
        if (e.source === focusId || e.target === focusId) {
          stroke = e.source === focusId ? 'var(--series-2)' : 'var(--series-1)'
          width = 2.2
        } else opacity = 0.08
      }
      return {
        id: e.id,
        source: e.source,
        target: e.target,
        label: showLabels ? humanize(e.kind) : undefined,
        labelStyle: { fontSize: 10, fill: 'var(--muted)' },
        labelBgStyle: { fill: 'var(--surface)' },
        animated: !!impactDepth && opacity === 1,
        style: { stroke, strokeWidth: width, opacity },
        markerEnd: { type: MarkerType.ArrowClosed, width: 14, height: 14, color: resolveCssColor(stroke) },
        focusable: false,
      }
    })
    // resolved: marker colors depend on the active theme
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [graph, focusId, impactDepth, large, resolved])

  return (
    <ReactFlow
      nodes={nodes}
      edges={edges}
      nodeTypes={nodeTypes}
      forceColorMode={resolved}
      fitView
      fitViewOptions={{ padding: 0.15, maxZoom: 1.2 }}
      minZoom={0.05}
      maxZoom={2.5}
      onlyRenderVisibleElements={graph.nodes.length > 200}
      nodesConnectable={false}
      nodesDraggable={false}
      edgesFocusable={false}
      onNodeMouseEnter={(_, n) => onHover(n.id)}
      onNodeMouseLeave={() => onHover(null)}
      onNodeClick={(_, n) => onSelect(n.id)}
      onPaneClick={() => onSelect(null)}
      proOptions={{ hideAttribution: true }}
    >
      <Background variant={BackgroundVariant.Dots} gap={18} size={1} color="var(--border-strong)" />
      <Controls showInteractive={false} position="bottom-left" />
      <MiniMap
        pannable
        zoomable
        position="bottom-right"
        nodeColor={(n) => resolveCssColor(KIND_STYLE[(n as ColonyFlowNode).data.node.kind]?.color ?? 'var(--subtle)')}
        maskColor={resolved === 'dark' ? 'rgba(0,0,0,0.55)' : 'rgba(240,242,245,0.65)'}
        className="!hidden md:!block"
      />
      <Panel position="bottom-center" className="!mb-3 hidden lg:block">
        <Legend graph={graph} />
      </Panel>
    </ReactFlow>
  )
}

function Legend({ graph }: { graph: GraphDto }) {
  const counts = useMemo(() => {
    const m = new Map<GraphNodeKind, number>()
    for (const n of graph.nodes) m.set(n.kind, (m.get(n.kind) ?? 0) + 1)
    return [...m.entries()].sort((a, b) => b[1] - a[1])
  }, [graph])
  return (
    <div className="flex max-w-[640px] flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border border-border bg-surface/95 px-3 py-1.5 shadow-card backdrop-blur">
      {counts.map(([k, c]) => {
        const s = KIND_STYLE[k]
        const Icon = s.icon
        return (
          <span key={k} className="inline-flex items-center gap-1 text-[11px] text-muted">
            <Icon className="size-3" style={{ color: s.color }} />
            {s.label} <span className="text-subtle tabular-nums">{c}</span>
          </span>
        )
      })}
      <span className="inline-flex items-center gap-1 text-[11px] text-muted"><span className="h-0.5 w-4 rounded bg-accent" /> cross-repo</span>
    </div>
  )
}

// ---------------------------------------------------------------- toolbar

function Toolbar({
  repoLevel, onRepoLevel, autoRepoLevel, repos, repoIds, onRepoIds, kinds, onKinds, graph, onFocus,
}: {
  repoLevel: boolean
  onRepoLevel: (v: boolean) => void
  autoRepoLevel: boolean
  repos: { id: string; name: string }[]
  repoIds: string[]
  onRepoIds: (v: string[]) => void
  kinds: GraphNodeKind[]
  onKinds: (v: GraphNodeKind[]) => void
  graph: GraphDto | undefined
  onFocus: (id: string) => void
}) {
  const toggle = <T,>(arr: T[], v: T) => (arr.includes(v) ? arr.filter((x) => x !== v) : [...arr, v])
  return (
    <div className="absolute inset-x-0 top-0 z-10 flex flex-wrap items-center gap-2 border-b border-border bg-surface/95 px-3 py-2 backdrop-blur">
      <FocusSearch graph={graph} onFocus={onFocus} />
      <Popover
        className="w-64"
        trigger={({ toggle: t }) => (
          <Button size="sm" onClick={t} icon={<FolderGit2 className="size-3.5" />}>
            {repoIds.length ? `${repoIds.length} repositor${repoIds.length === 1 ? 'y' : 'ies'}` : 'All repositories'}
            <ChevronDown className="size-3.5 text-subtle" />
          </Button>
        )}
      >
        {() => (
          <div className="max-h-72 space-y-2 overflow-y-auto p-2">
            {repos.length === 0 && <p className="text-xs text-muted">No repositories.</p>}
            {repos.map((r) => <Checkbox key={r.id} checked={repoIds.includes(r.id)} onChange={() => onRepoIds(toggle(repoIds, r.id))} label={r.name} />)}
            {repoIds.length > 0 && <Button size="xs" variant="ghost" onClick={() => onRepoIds([])}>Clear</Button>}
          </div>
        )}
      </Popover>
      <Popover
        className="w-60"
        trigger={({ toggle: t }) => (
          <Button size="sm" onClick={t} icon={<Layers className="size-3.5" />}>
            {kinds.length ? `${kinds.length} kind${kinds.length === 1 ? '' : 's'}` : 'All kinds'}
            <ChevronDown className="size-3.5 text-subtle" />
          </Button>
        )}
      >
        {() => (
          <div className="max-h-80 space-y-2 overflow-y-auto p-2">
            {GRAPH_NODE_KINDS.map((k) => {
              const s = KIND_STYLE[k]
              return <Checkbox key={k} checked={kinds.includes(k)} onChange={() => onKinds(toggle(kinds, k))} label={<span className="inline-flex items-center gap-1.5"><s.icon className="size-3.5" style={{ color: s.color }} />{s.label}</span>} />
            })}
            {kinds.length > 0 && <Button size="xs" variant="ghost" onClick={() => onKinds([])}>Clear</Button>}
          </div>
        )}
      </Popover>
      <div className="ml-auto flex items-center gap-3">
        {graph && <span className="hidden text-xs text-muted tabular-nums sm:inline">{graph.nodes.length} nodes · {graph.edges.length} edges</span>}
        <div className="flex items-center gap-2 text-xs text-muted">
          <span title={autoRepoLevel ? 'Large graph: repository-level view is the default' : undefined}>Repository level</span>
          <Switch checked={repoLevel} onChange={onRepoLevel} />
        </div>
      </div>
    </div>
  )
}

function FocusSearch({ graph, onFocus }: { graph: GraphDto | undefined; onFocus: (id: string) => void }) {
  const [q, setQ] = useState('')
  const [open, setOpen] = useState(false)
  const { fitView } = useReactFlow()
  const matches = useMemo(() => {
    const needle = q.trim().toLowerCase()
    if (!graph || needle.length < 2) return []
    return graph.nodes.filter((n) => n.name.toLowerCase().includes(needle) || n.key.toLowerCase().includes(needle)).slice(0, 12)
  }, [graph, q])
  const focus = (n: GraphNodeDto) => {
    onFocus(n.id)
    setOpen(false)
    setQ(n.name)
    void fitView({ nodes: [{ id: n.id }], duration: 500, maxZoom: 1.3, padding: 0.6 })
  }
  return (
    <div className="relative w-full max-w-64">
      <Input
        icon={<Search className="size-3.5" />}
        placeholder="Find a node…"
        value={q}
        onChange={(e) => { setQ(e.target.value); setOpen(true) }}
        onFocus={() => setOpen(true)}
        onBlur={() => window.setTimeout(() => setOpen(false), 150)}
        onKeyDown={(e) => { if (e.key === 'Enter' && matches[0]) focus(matches[0]) }}
      />
      {open && matches.length > 0 && (
        <ul className="absolute top-full left-0 z-20 mt-1 max-h-72 w-80 overflow-y-auto rounded-xl border border-border bg-surface p-1 shadow-pop">
          {matches.map((n) => {
            const s = KIND_STYLE[n.kind]
            return (
              <li key={n.id}>
                <button type="button" onMouseDown={(e) => e.preventDefault()} onClick={() => focus(n)} className="flex w-full items-center gap-2 rounded-lg px-2 py-1.5 text-left text-[13px] hover:bg-surface-2">
                  <s.icon className="size-3.5 shrink-0" style={{ color: s.color }} />
                  <span className="min-w-0 flex-1 truncate">{n.name}</span>
                  <span className="truncate text-[11px] text-subtle">{n.repositoryName}</span>
                </button>
              </li>
            )
          })}
        </ul>
      )}
    </div>
  )
}

// ---------------------------------------------------------------- side panels

function SidePanel({ title, onClose, children }: { title: string; onClose: () => void; children: ReactNode }) {
  return (
    <div className="absolute top-12 right-0 bottom-0 z-20 flex w-full max-w-sm animate-slide-in-right flex-col border-l border-border bg-surface shadow-pop">
      <div className="flex items-center justify-between border-b border-border px-4 py-2.5">
        <h2 className="text-[13px] font-semibold">{title}</h2>
        <Button variant="ghost" size="icon-sm" onClick={onClose} aria-label="Close panel"><X className="size-4" /></Button>
      </div>
      <div className="min-h-0 flex-1 overflow-y-auto p-4">{children}</div>
    </div>
  )
}

function NodeDetails({ graph, id, onSelect, onImpact }: { graph: GraphDto; id: string; onSelect: (id: string) => void; onImpact: (target: string) => void }) {
  const node = graph.nodes.find((n) => n.id === id)
  const byId = useMemo(() => new Map(graph.nodes.map((n) => [n.id, n])), [graph])
  const { fitView } = useReactFlow()
  if (!node) return <p className="text-xs text-muted">Node not in the current view.</p>
  const s = KIND_STYLE[node.kind]
  const incoming = graph.edges.filter((e) => e.target === id)
  const outgoing = graph.edges.filter((e) => e.source === id)
  const meta = Object.entries(node.metadata ?? {})
  const jump = (nid: string) => {
    onSelect(nid)
    void fitView({ nodes: [{ id: nid }], duration: 400, maxZoom: 1.3, padding: 0.6 })
  }
  return (
    <div className="space-y-5">
      <div>
        <div className="flex items-center gap-2">
          <span className="flex size-8 items-center justify-center rounded-lg" style={{ background: `color-mix(in oklab, ${s.color} 16%, transparent)`, color: s.color }}><s.icon className="size-4" /></span>
          <div className="min-w-0">
            <div className="truncate text-[14px] font-semibold" title={node.name}>{node.name}</div>
            <div className="text-xs text-muted">{s.label}{node.repositoryName ? ` · ${node.repositoryName}` : ''}</div>
          </div>
        </div>
        <code className="mt-2 block font-mono text-[11px] break-all text-subtle">{node.key}</code>
      </div>
      <div className="flex flex-wrap gap-2">
        <Button size="sm" variant="primary" icon={<Zap className="size-3.5" />} onClick={() => onImpact(node.key)}>Analyze impact</Button>
        <Button size="sm" icon={<LocateFixed className="size-3.5" />} onClick={() => jump(node.id)}>Focus</Button>
        <Link to={`/knowledge?q=${encodeURIComponent(node.name)}${node.repositoryId ? `&repositoryId=${node.repositoryId}` : ''}`}><Button size="sm" icon={<BookOpen className="size-3.5" />}>Knowledge</Button></Link>
        {node.repositoryId && <Link to={`/repositories/${node.repositoryId}`}><Button size="sm" icon={<FolderGit2 className="size-3.5" />}>Repository</Button></Link>}
      </div>
      {meta.length > 0 && (
        <div>
          <h3 className="mb-1.5 text-xs font-medium text-muted">Metadata</h3>
          <dl className="space-y-1 rounded-lg border border-border bg-surface-2 p-2.5 text-xs">
            {meta.map(([k, v]) => (
              <div key={k} className="grid grid-cols-[110px_1fr] gap-2">
                <dt className="truncate text-muted" title={k}>{k}</dt>
                <dd className="font-mono break-all text-fg">{v}</dd>
              </div>
            ))}
          </dl>
        </div>
      )}
      <EdgeList title="Incoming" icon={<ArrowDownLeft className="size-3.5" />} edges={incoming} other={(e) => byId.get(e.source)} onJump={jump} />
      <EdgeList title="Outgoing" icon={<ArrowUpRight className="size-3.5" />} edges={outgoing} other={(e) => byId.get(e.target)} onJump={jump} />
    </div>
  )
}

function EdgeList({ title, icon, edges, other, onJump }: { title: string; icon: ReactNode; edges: GraphEdgeDto[]; other: (e: GraphEdgeDto) => GraphNodeDto | undefined; onJump: (id: string) => void }) {
  return (
    <div>
      <h3 className="mb-1.5 flex items-center gap-1.5 text-xs font-medium text-muted">{icon}{title} <span className="text-subtle">({edges.length})</span></h3>
      {edges.length === 0 ? <p className="text-xs text-subtle">None</p> : (
        <ul className="space-y-1">
          {edges.slice(0, 60).map((e) => {
            const o = other(e)
            if (!o) return null
            const s = KIND_STYLE[o.kind]
            return (
              <li key={e.id}>
                <button type="button" onClick={() => onJump(o.id)} className="w-full rounded-lg border border-border px-2.5 py-1.5 text-left hover:bg-surface-2">
                  <div className="flex items-center gap-1.5 text-[12.5px]">
                    <s.icon className="size-3.5 shrink-0" style={{ color: s.color }} />
                    <span className="min-w-0 flex-1 truncate">{o.name}</span>
                    {e.crossRepository && <Badge tone="accent">cross-repo</Badge>}
                  </div>
                  <div className="mt-0.5 flex items-center gap-2 text-[11px] text-muted">
                    <span>{humanize(e.kind)}</span>
                    <span>·</span>
                    <span className="tabular-nums">{Math.round(e.confidence * 100)}%</span>
                    {e.evidenceFilePath && <span className="truncate font-mono text-subtle" title={e.evidence ?? e.evidenceFilePath}>{e.evidenceFilePath}</span>}
                  </div>
                </button>
              </li>
            )
          })}
          {edges.length > 60 && <li className="text-xs text-subtle">+{edges.length - 60} more</li>}
        </ul>
      )}
    </div>
  )
}

function ImpactPanel({
  target, onTarget, result, onResult, graph, onFocus,
}: {
  target: string
  onTarget: (v: string) => void
  result: ImpactDto | null
  onResult: (r: ImpactDto | null) => void
  graph: GraphDto | undefined
  onFocus: (id: string) => void
}) {
  const { workspaceId } = useWorkspace()
  const [description, setDescription] = useState('')
  const [depth, setDepth] = useState(3)
  const [showReport, setShowReport] = useState(false)
  const run = useMutation({
    mutationFn: () => graphApi.impact(workspaceId, { target: target.trim(), changeDescription: description.trim() || null, maxDepth: depth }),
    onSuccess: onResult,
  })
  const byDepth = useMemo(() => {
    const m = new Map<number, ImpactDto['impacted']>()
    for (const it of result?.impacted ?? []) m.set(it.depth, [...(m.get(it.depth) ?? []), it])
    return [...m.entries()].sort((a, b) => a[0] - b[0])
  }, [result])
  const keyToId = useMemo(() => new Map((graph?.nodes ?? []).map((n) => [n.key, n.id])), [graph])

  return (
    <div className="space-y-4">
      <form className="space-y-3" onSubmit={(e) => { e.preventDefault(); if (target.trim()) run.mutate() }}>
        <Field label="Target" hint="A node key, endpoint (GET /api/orders), table, topic, symbol or repository name. Select a node and use “Analyze impact” to prefill.">
          <Input className="font-mono" value={target} onChange={(e) => onTarget(e.target.value)} placeholder="POST /api/orders" />
        </Field>
        <Field label="Change description" hint="Optional — improves related knowledge and code matches.">
          <Textarea rows={2} value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Rename field customerId to buyerId" />
        </Field>
        <div className="flex items-end gap-2">
          <Field label="Max depth" className="w-28">
            <Select value={depth} onChange={(e) => setDepth(Number(e.target.value))}>
              {[1, 2, 3, 4, 5, 6].map((d) => <option key={d} value={d}>{d}</option>)}
            </Select>
          </Field>
          <Button type="submit" variant="primary" className="flex-1" icon={<Zap className="size-3.5" />} loading={run.isPending} disabled={!target.trim()}>Analyze</Button>
          {result && <Button variant="ghost" onClick={() => onResult(null)}>Clear</Button>}
        </div>
      </form>
      {result && (
        <div className="space-y-4 border-t border-border pt-4">
          <div className="flex flex-wrap items-center gap-2">
            <RiskBadge level={result.riskLevel} />
            <Badge tone="outline">{result.matchedNodes.length} matched</Badge>
            <Badge tone="outline">{result.impacted.length} impacted</Badge>
          </div>
          {result.matchedNodes.length === 0 && <p className="text-xs text-warning">No graph node matched this target. Try a different name or key.</p>}
          <div className="flex flex-wrap items-center gap-2 text-[11px] text-muted">
            {[0, 1, 2, 3].map((d) => <span key={d} className="inline-flex items-center gap-1"><span className="size-2 rounded-full" style={{ background: depthColor(d) }} />{d === 0 ? 'target' : `depth ${d}${d === 3 ? '+' : ''}`}</span>)}
          </div>
          {result.affectedRepositories.length > 0 && (
            <div>
              <h3 className="mb-1.5 text-xs font-medium text-muted">Affected repositories</h3>
              <ul className="space-y-1">
                {result.affectedRepositories.map((r) => (
                  <li key={r.id} className="rounded-lg border border-border px-2.5 py-1.5">
                    <div className="flex items-center justify-between gap-2 text-[13px]">
                      <Link to={`/repositories/${r.id}`} className="font-medium hover:underline">{r.name}</Link>
                      <span className="text-[11px] text-muted tabular-nums">{Math.round(r.score * 100)}%</span>
                    </div>
                    <div className="text-[11px] text-muted">{r.reason}</div>
                  </li>
                ))}
              </ul>
            </div>
          )}
          {byDepth.map(([d, items]) => (
            <div key={d}>
              <h3 className="mb-1.5 flex items-center gap-1.5 text-xs font-medium text-muted"><span className="size-2 rounded-full" style={{ background: depthColor(d) }} />Depth {d} <span className="text-subtle">({items.length})</span></h3>
              <ul className="space-y-1">
                {items.slice(0, 50).map((it, i) => {
                  const s = KIND_STYLE[it.kind]
                  const nid = keyToId.get(it.nodeKey)
                  return (
                    <li key={`${it.nodeKey}-${i}`}>
                      <button type="button" disabled={!nid} onClick={() => nid && onFocus(nid)} className={cn('w-full rounded-lg border border-border px-2.5 py-1.5 text-left', nid && 'hover:bg-surface-2')}>
                        <div className="flex items-center gap-1.5 text-[12.5px]">
                          <s.icon className="size-3.5 shrink-0" style={{ color: s.color }} />
                          <span className="min-w-0 flex-1 truncate">{it.name}</span>
                          <span className="truncate text-[11px] text-subtle">{it.repositoryName}</span>
                        </div>
                        <div className="mt-0.5 truncate font-mono text-[10.5px] text-muted" title={it.path}>{it.path}</div>
                      </button>
                    </li>
                  )
                })}
              </ul>
            </div>
          ))}
          {result.relatedKnowledge.length > 0 && (
            <div>
              <h3 className="mb-1.5 text-xs font-medium text-muted">Related knowledge</h3>
              <ul className="space-y-1">
                {result.relatedKnowledge.slice(0, 8).map((k) => (
                  <li key={k.knowledge.id}><Link className="block truncate text-[13px] text-accent hover:underline" to={`/knowledge?entry=${k.knowledge.id}`}>{k.knowledge.title}</Link></li>
                ))}
              </ul>
            </div>
          )}
          {result.markdown && (
            <div>
              <Button size="xs" variant="ghost" onClick={() => setShowReport((s) => !s)}>{showReport ? 'Hide' : 'Show'} agent report</Button>
              {showReport && <Markdown className="mt-2 rounded-lg border border-border p-3 text-[12.5px]" source={result.markdown} />}
            </div>
          )}
        </div>
      )}
    </div>
  )
}
