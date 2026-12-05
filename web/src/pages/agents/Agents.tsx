import { useState } from 'react'
import { useSearchParams } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Activity, Bot, KeyRound, Plus, Terminal, Trash2 } from 'lucide-react'
import { agentsApi } from '@/api/agents'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import { AGENT_SCOPES, type AgentDto, type AgentScope } from '@/api/types'
import { useWorkspace } from '@/lib/session'
import {
  Badge, Button, Card, CardHeader, Checkbox, ConfirmDialog, EmptyState, ErrorState, Select, Sheet, SkeletonRows, Table, TBody, TD, TH, THead, TR, Tooltip, useToast,
} from '@/components/ui'
import { PageHeader, SuccessIcon } from '@/components/domain'
import { CategoryChartView } from '@/components/charts'
import { AgentSetupLoader, CreateAgentDialog } from '@/features/agent-setup'
import { cn, fmtNumber, fmtRelative, isRecent } from '@/lib/utils'

const kindLabel = (k: string) => (k === 'ClaudeCode' ? 'Claude Code' : k === 'Codex' ? 'Codex CLI' : 'MCP client')

export default function Agents() {
  const { workspaceId, can } = useWorkspace()
  const [params, setParams] = useSearchParams()
  const creating = params.get('create') === '1'
  const [selected, setSelected] = useState<AgentDto | null>(null)
  const [revoking, setRevoking] = useState<AgentDto | null>(null)
  const qc = useQueryClient()
  const { toast } = useToast()
  const agents = useQuery({ queryKey: qk.area(workspaceId, 'agents'), queryFn: () => agentsApi.list(workspaceId) })
  const revoke = useMutation({
    mutationFn: (id: string) => agentsApi.revoke(workspaceId, id),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'agents') })
      toast({ title: 'Agent key revoked', description: 'The key stops working immediately.', variant: 'success' })
      setRevoking(null)
      setSelected(null)
    },
  })

  return (
    <>
      <PageHeader
        icon={<Bot />}
        title="Agents"
        description="Coding agents connected over MCP — their permissions, activity and contributions."
        actions={can.review && <Button variant="primary" icon={<Plus className="size-3.5" />} onClick={() => setParams({ create: '1' }, { replace: true })}>Create agent</Button>}
      />
      <div className="space-y-4">
        {agents.isPending ? <SkeletonRows rows={4} /> : agents.isError ? <Card><ErrorState error={agents.error} onRetry={() => void agents.refetch()} /></Card> : agents.data.length === 0 ? (
          <Card>
            <EmptyState
              icon={<Bot />}
              title="No agents connected yet"
              description="Create an agent key and paste the generated command into Claude Code or Codex CLI. Agents retrieve task context before working and contribute what they learn afterwards."
              action={can.review && <Button variant="primary" onClick={() => setParams({ create: '1' }, { replace: true })}>Create agent</Button>}
            />
          </Card>
        ) : (
          <Card>
            <Table>
              <THead>
                <TR><TH>Agent</TH><TH>Scopes</TH><TH>Repositories</TH><TH>Last seen</TH><TH className="text-right">Invocations (7d)</TH><TH className="text-right">Contributions</TH><TH className="w-10" /></TR>
              </THead>
              <TBody>
                {agents.data.map((a) => (
                  <TR key={a.id} interactive onClick={() => setSelected(a)} className={cn(a.revoked && 'opacity-55')}>
                    <TD>
                      <div className="flex items-center gap-2.5">
                        <span className="flex size-7 items-center justify-center rounded-lg bg-surface-3 text-muted"><Bot className="size-3.5" /></span>
                        <div>
                          <div className="flex items-center gap-1.5 font-medium">{a.name}{a.revoked && <Badge tone="danger">revoked</Badge>}</div>
                          <div className="text-xs text-muted">{kindLabel(a.kind)} · <span className="font-mono">{a.keyPrefix}…</span></div>
                        </div>
                      </div>
                    </TD>
                    <TD><div className="flex flex-wrap gap-1">{a.scopes.map((s) => <Badge key={s} tone={s === 'Review' ? 'warning' : s === 'Contribute' ? 'accent' : 'neutral'}>{s}</Badge>)}</div></TD>
                    <TD className="text-xs text-muted">{a.repositoryAllowList.length ? `${a.repositoryAllowList.length} allowed` : 'All'}</TD>
                    <TD className="text-xs whitespace-nowrap">
                      <span className="inline-flex items-center gap-1.5">
                        <span className={cn('size-1.5 rounded-full', isRecent(a.lastSeenAt, 15) ? 'bg-success' : 'bg-border-strong')} />
                        {fmtRelative(a.lastSeenAt)}
                      </span>
                    </TD>
                    <TD className="text-right tabular-nums">{fmtNumber(a.invocations7d)}</TD>
                    <TD className="text-right tabular-nums">{fmtNumber(a.contributions)}</TD>
                    <TD onClick={(e) => e.stopPropagation()}>
                      {can.review && !a.revoked && (
                        <Tooltip content="Revoke key"><Button variant="ghost" size="icon-sm" aria-label={`Revoke ${a.name}`} onClick={() => setRevoking(a)}><Trash2 className="size-3.5" /></Button></Tooltip>
                      )}
                    </TD>
                  </TR>
                ))}
              </TBody>
            </Table>
          </Card>
        )}
        <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(0,1.2fr)]">
          <ToolUsage />
          <ActivityFeed agents={agents.data ?? []} />
        </div>
      </div>

      <CreateAgentDialog open={creating} onClose={() => setParams({}, { replace: true })} />
      {selected && <AgentSheet agent={selected} onClose={() => setSelected(null)} onRevoke={() => setRevoking(selected)} />}
      <ConfirmDialog
        open={!!revoking}
        onClose={() => setRevoking(null)}
        onConfirm={() => revoking && revoke.mutate(revoking.id)}
        loading={revoke.isPending}
        danger
        title={`Revoke ${revoking?.name}?`}
        description="The agent's API key stops working immediately. Its past contributions remain."
        confirmLabel="Revoke key"
      />
    </>
  )
}

function ToolUsage() {
  const { workspaceId } = useWorkspace()
  const [days, setDays] = useState(7)
  const usage = useQuery({ queryKey: [...qk.area(workspaceId, 'tool-usage'), days], queryFn: () => agentsApi.toolUsage(workspaceId, days) })
  const rows = [...(usage.data ?? [])].sort((a, b) => b.count - a.count)
  return (
    <Card>
      <CardHeader
        title="MCP tool usage"
        description="Invocations per tool"
        actions={
          <Select className="w-28" value={days} onChange={(e) => setDays(Number(e.target.value))} aria-label="Range">
            <option value={1}>24 hours</option><option value={7}>7 days</option><option value={30}>30 days</option>
          </Select>
        }
      />
      <div className="p-3">
        {usage.isPending ? <SkeletonRows rows={4} /> : usage.isError ? <ErrorState error={usage.error} /> : rows.length === 0 ? (
          <EmptyState compact icon={<Terminal />} title="No tool calls yet" description="Usage appears once agents start calling MCP tools." />
        ) : (
          <>
            <CategoryChartView rows={rows.map((r) => ({ label: r.tool, value: r.count }))} name="Invocations" />
            <Table className="mt-2">
              <THead><TR><TH>Tool</TH><TH className="text-right">Calls</TH><TH className="text-right">Avg ms</TH><TH className="text-right">Avg tokens</TH></TR></THead>
              <TBody>
                {rows.map((r) => (
                  <TR key={r.tool}>
                    <TD className="font-mono text-xs">{r.tool}</TD>
                    <TD className="text-right text-xs tabular-nums">{fmtNumber(r.count)}</TD>
                    <TD className="text-right text-xs tabular-nums">{Math.round(r.avgDurationMs)}</TD>
                    <TD className="text-right text-xs tabular-nums">{fmtNumber(Math.round(r.avgTokens))}</TD>
                  </TR>
                ))}
              </TBody>
            </Table>
          </>
        )}
      </div>
    </Card>
  )
}

function ActivityFeed({ agents, agentId }: { agents: AgentDto[]; agentId?: string }) {
  const { workspaceId } = useWorkspace()
  const [filter, setFilter] = useState(agentId ?? '')
  const activity = useQuery({
    queryKey: [...qk.area(workspaceId, 'agent-activity'), filter],
    queryFn: () => agentsApi.activity(workspaceId, { agentId: filter || undefined, limit: 100 }),
  })
  return (
    <Card>
      <CardHeader
        title={<span className="inline-flex items-center gap-2">Activity <span className="relative flex size-1.5"><span className="absolute inline-flex size-full animate-ping rounded-full bg-success opacity-60" /><span className="relative inline-flex size-1.5 rounded-full bg-success" /></span></span>}
        description="Live MCP tool invocations"
        actions={!agentId && (
          <Select className="w-44" value={filter} onChange={(e) => setFilter(e.target.value)} aria-label="Agent">
            <option value="">All agents</option>
            {agents.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </Select>
        )}
      />
      {activity.isPending ? <div className="p-4"><SkeletonRows rows={6} /></div> : activity.isError ? <ErrorState error={activity.error} /> : activity.data.length === 0 ? (
        <EmptyState compact icon={<Activity />} title="No activity yet" />
      ) : (
        <ul className="max-h-[520px] divide-y divide-border overflow-y-auto">
          {activity.data.map((a) => (
            <li key={a.id} className="flex items-start gap-3 px-4 py-2.5">
              <span className="mt-0.5"><SuccessIcon ok={a.success} /></span>
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
                  <code className="font-mono text-[12.5px] font-medium text-fg">{a.tool}</code>
                  <span className="text-xs text-muted">{a.agentName ?? 'anonymous'}</span>
                  <Badge tone="outline" className="h-4 px-1 text-[10px]">{a.channel}</Badge>
                </div>
                {a.arguments && <div className="mt-0.5 truncate font-mono text-[11px] text-subtle" title={a.arguments}>{a.arguments}</div>}
                {a.error && <div className="mt-0.5 truncate text-xs text-danger" title={a.error}>{a.error}</div>}
              </div>
              <div className="shrink-0 text-right text-[11px] text-subtle tabular-nums">
                <div>{a.resultCount} results · {fmtNumber(a.estimatedTokens)} tok</div>
                <div>{a.durationMs} ms · {fmtRelative(a.createdAt)}</div>
              </div>
            </li>
          ))}
        </ul>
      )}
    </Card>
  )
}

function AgentSheet({ agent, onClose, onRevoke }: { agent: AgentDto; onClose: () => void; onRevoke: () => void }) {
  const { workspaceId, can } = useWorkspace()
  const qc = useQueryClient()
  const { toast } = useToast()
  const [scopes, setScopes] = useState<AgentScope[]>(agent.scopes)
  const [allow, setAllow] = useState<string[]>(agent.repositoryAllowList)
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId) })
  const save = useMutation({
    mutationFn: () => agentsApi.update(workspaceId, agent.id, { scopes, repositoryAllowList: allow }),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'agents') }); toast({ title: 'Agent permissions updated', variant: 'success' }) },
  })
  const dirty = scopes.slice().sort().join() !== agent.scopes.slice().sort().join() || allow.slice().sort().join() !== agent.repositoryAllowList.slice().sort().join()
  const toggle = <T,>(arr: T[], v: T) => (arr.includes(v) ? arr.filter((x) => x !== v) : [...arr, v])
  return (
    <Sheet
      open
      onClose={onClose}
      width="max-w-3xl"
      title={agent.name}
      description={<>{kindLabel(agent.kind)} · key <span className="font-mono">{agent.keyPrefix}…</span> · created {fmtRelative(agent.createdAt)}</>}
      footer={can.review && !agent.revoked && (
        <>
          <Button variant="danger" icon={<KeyRound className="size-3.5" />} onClick={onRevoke}>Revoke key</Button>
          <Button variant="primary" disabled={!dirty || scopes.length === 0} loading={save.isPending} onClick={() => save.mutate()}>Save permissions</Button>
        </>
      )}
    >
      <div className="space-y-6">
        <section>
          <h3 className="mb-2 text-[13px] font-semibold">Setup</h3>
          <AgentSetupLoader agentId={agent.id} />
        </section>
        <section className="grid gap-6 sm:grid-cols-2">
          <div>
            <h3 className="mb-2 text-[13px] font-semibold">Scopes</h3>
            <div className="space-y-2">
              {AGENT_SCOPES.map((s) => <Checkbox key={s} disabled={!can.review || agent.revoked} checked={scopes.includes(s)} onChange={() => setScopes((x) => toggle(x, s))} label={s} />)}
            </div>
          </div>
          <div>
            <h3 className="mb-2 text-[13px] font-semibold">Repository allow-list</h3>
            <p className="mb-2 text-xs text-muted">{allow.length === 0 ? 'No restriction — all repositories.' : `${allow.length} selected`}</p>
            <div className="max-h-48 space-y-2 overflow-y-auto">
              {(repos.data ?? []).map((r) => <Checkbox key={r.id} disabled={!can.review || agent.revoked} checked={allow.includes(r.id)} onChange={() => setAllow((x) => toggle(x, r.id))} label={r.name} />)}
            </div>
          </div>
        </section>
        <section>
          <ActivityFeed agents={[agent]} agentId={agent.id} />
        </section>
      </div>
    </Sheet>
  )
}
