import { memo } from 'react'
import { Handle, Position, type Node, type NodeProps } from '@xyflow/react'
import {
  Braces, Cloud, Database, FileBraces, FolderGit2, Globe, Package, Radio, Route, Server, Table2, Workflow, type LucideIcon,
} from 'lucide-react'
import type { GraphNodeDto, GraphNodeKind } from '@/api/types'
import { cn } from '@/lib/utils'

export const KIND_STYLE: Record<GraphNodeKind, { color: string; icon: LucideIcon; label: string }> = {
  Repository: { color: 'var(--series-1)', icon: FolderGit2, label: 'Repository' },
  Service: { color: 'var(--series-7)', icon: Server, label: 'Service' },
  Endpoint: { color: 'var(--series-3)', icon: Route, label: 'Endpoint' },
  Database: { color: 'var(--series-4)', icon: Database, label: 'Database' },
  Table: { color: 'var(--series-2)', icon: Table2, label: 'Table' },
  StoredProcedure: { color: 'var(--series-2)', icon: Braces, label: 'Stored procedure' },
  Topic: { color: 'var(--series-5)', icon: Radio, label: 'Topic' },
  ExternalService: { color: 'var(--series-8)', icon: Globe, label: 'External service' },
  Package: { color: 'var(--series-6)', icon: Package, label: 'Package' },
  Infrastructure: { color: 'var(--subtle)', icon: Cloud, label: 'Infrastructure' },
  Contract: { color: 'var(--series-3)', icon: FileBraces, label: 'Contract' },
  Workflow: { color: 'var(--series-7)', icon: Workflow, label: 'Workflow' },
}

/** Ordinal impact colors by depth (0 = changed target). */
export const DEPTH_COLORS = ['var(--danger)', 'var(--series-2)', 'var(--series-4)', 'var(--series-1)', 'var(--subtle)']
export const depthColor = (d: number) => DEPTH_COLORS[Math.min(d, DEPTH_COLORS.length - 1)]

export type NodeState = 'normal' | 'dim' | 'focus' | 'neighbor'

export interface ColonyNodeData extends Record<string, unknown> {
  node: GraphNodeDto
  state: NodeState
  impactDepth: number | null
  large: boolean
}

export type ColonyFlowNode = Node<ColonyNodeData, 'colony'>

export const ColonyNode = memo(function ColonyNode({ data, selected }: NodeProps<ColonyFlowNode>) {
  const { node, state, impactDepth, large } = data
  const style = KIND_STYLE[node.kind] ?? KIND_STYLE.Infrastructure
  const Icon = style.icon
  const ring = impactDepth !== null ? depthColor(impactDepth) : selected ? 'var(--accent)' : undefined
  return (
    <div
      className={cn(
        'flex items-center gap-2 rounded-lg border bg-surface px-2.5 shadow-card transition-opacity',
        large ? 'h-12 w-[220px]' : 'h-9 w-[190px]',
        state === 'dim' && 'opacity-20',
        state === 'focus' && 'shadow-pop',
      )}
      style={{ borderColor: ring ?? 'var(--border)', boxShadow: ring ? `0 0 0 2px ${ring}` : undefined }}
      title={`${style.label}: ${node.name}${node.repositoryName ? ` (${node.repositoryName})` : ''}`}
    >
      <Handle type="target" position={Position.Left} className="!size-1.5 !min-h-0 !min-w-0 !border-0 !bg-border-strong" isConnectable={false} />
      <span className="flex size-6 shrink-0 items-center justify-center rounded-md" style={{ background: `color-mix(in oklab, ${style.color} 16%, transparent)`, color: style.color }}>
        <Icon className="size-3.5" />
      </span>
      <span className="min-w-0 flex-1 leading-tight">
        <span className={cn('block truncate font-medium text-fg', large ? 'text-[13px]' : 'text-[11.5px]')}>{node.name}</span>
        {large ? (
          <span className="block truncate text-[11px] text-muted">{node.degree} connections</span>
        ) : node.repositoryName && node.kind !== 'Repository' ? (
          <span className="block truncate text-[10px] text-subtle">{node.repositoryName}</span>
        ) : null}
      </span>
      {impactDepth !== null && (
        <span className="rounded px-1 text-[10px] font-semibold text-white tabular-nums" style={{ background: depthColor(impactDepth) }}>{impactDepth === 0 ? '◎' : `+${impactDepth}`}</span>
      )}
      <Handle type="source" position={Position.Right} className="!size-1.5 !min-h-0 !min-w-0 !border-0 !bg-border-strong" isConnectable={false} />
    </div>
  )
})

export const nodeTypes = { colony: ColonyNode }
