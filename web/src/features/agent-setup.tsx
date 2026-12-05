import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { AlertTriangle, KeyRound } from 'lucide-react'
import { agentsApi } from '@/api/agents'
import { repositoriesApi } from '@/api/repositories'
import { qk } from '@/api/keys'
import {
  AGENT_KINDS, API_KEY_PLACEHOLDER, type AgentKind, type AgentScope, type AgentSetupDto, type CreateAgentResult,
} from '@/api/types'
import { useWorkspace } from '@/lib/session'
import { Button, Checkbox, CodeBlock, Dialog, Field, Input, SecretField, Select, SkeletonRows, Tabs, ErrorState } from '@/components/ui'
import { humanize } from '@/lib/utils'

type SnippetTab = 'claudeCodeHttp' | 'claudeCodeStdio' | 'codexToml' | 'mcpJson' | 'claudeMd'

const SNIPPETS: { value: SnippetTab; label: string; title: string; help: string }[] = [
  { value: 'claudeCodeHttp', label: 'Claude Code (HTTP)', title: 'terminal', help: 'Registers the remote MCP server with Claude Code over Streamable HTTP.' },
  { value: 'claudeCodeStdio', label: 'Claude Code (stdio / docker)', title: 'terminal', help: 'Runs the stdio MCP binary shipped inside the ContextColony container.' },
  { value: 'codexToml', label: 'Codex CLI', title: '~/.codex/config.toml', help: 'Add this block to your Codex CLI configuration.' },
  { value: 'mcpJson', label: '.mcp.json', title: '.mcp.json', help: 'Project-scoped MCP configuration (commit without the key; use an env var).' },
  { value: 'claudeMd', label: 'CLAUDE.md', title: 'CLAUDE.md / AGENTS.md', help: 'Instructions that teach the agent when to consult and update the colony.' },
]

export function AgentSetupSnippets({ setup, apiKey }: { setup: AgentSetupDto; apiKey?: string }) {
  const [tab, setTab] = useState<SnippetTab>('claudeCodeHttp')
  const meta = SNIPPETS.find((s) => s.value === tab)!
  const raw = setup[tab] ?? ''
  const code = apiKey ? raw.split(API_KEY_PLACEHOLDER).join(apiKey) : raw
  return (
    <div className="space-y-3">
      <Tabs items={SNIPPETS.map((s) => ({ value: s.value, label: s.label }))} value={tab} onChange={setTab} />
      <p className="text-xs text-muted">{meta.help}{!apiKey && raw.includes(API_KEY_PLACEHOLDER) && <> Replace <code className="font-mono text-fg">{API_KEY_PLACEHOLDER}</code> with the agent's key.</>}</p>
      <CodeBlock code={code} title={meta.title} wrap={tab === 'claudeCodeHttp' || tab === 'claudeCodeStdio'} />
    </div>
  )
}

export function AgentSetupLoader({ agentId, apiKey }: { agentId: string; apiKey?: string }) {
  const { workspaceId } = useWorkspace()
  const setup = useQuery({ queryKey: [...qk.area(workspaceId, 'agents'), agentId, 'setup'], queryFn: () => agentsApi.setup(workspaceId, agentId), staleTime: 5 * 60_000 })
  if (setup.isPending) return <SkeletonRows rows={3} />
  if (setup.isError) return <ErrorState error={setup.error} onRetry={() => void setup.refetch()} />
  return <AgentSetupSnippets setup={setup.data} apiKey={apiKey} />
}

const SCOPE_INFO: Record<AgentScope, string> = {
  Read: 'Search code & knowledge, get task context, analyze impact.',
  Contribute: 'Propose knowledge, submit task learnings, give feedback, report conflicts.',
  Review: 'Contributions may be auto-accepted under the "trusted agents" review policy.',
}

export function CreateAgentDialog({ open, onClose, onCreated }: { open: boolean; onClose: () => void; onCreated?: (r: CreateAgentResult) => void }) {
  const { workspaceId } = useWorkspace()
  const qc = useQueryClient()
  const [name, setName] = useState('')
  const [kind, setKind] = useState<AgentKind>('ClaudeCode')
  const [scopes, setScopes] = useState<AgentScope[]>(['Read', 'Contribute'])
  const [restrict, setRestrict] = useState(false)
  const [allow, setAllow] = useState<string[]>([])
  const [result, setResult] = useState<CreateAgentResult | null>(null)
  const repos = useQuery({ queryKey: qk.area(workspaceId, 'repositories'), queryFn: () => repositoriesApi.list(workspaceId), enabled: open })

  const create = useMutation({
    mutationFn: () => agentsApi.create(workspaceId, { name: name.trim(), kind, scopes, repositoryAllowList: restrict ? allow : [] }),
    onSuccess: (r) => {
      setResult(r)
      void qc.invalidateQueries({ queryKey: qk.area(workspaceId, 'agents') })
      onCreated?.(r)
    },
  })

  const close = () => {
    onClose()
    setResult(null)
    setName('')
    setScopes(['Read', 'Contribute'])
    setRestrict(false)
    setAllow([])
    create.reset()
  }

  const toggle = <T,>(arr: T[], v: T) => (arr.includes(v) ? arr.filter((x) => x !== v) : [...arr, v])

  if (result) {
    return (
      <Dialog open={open} onClose={close} size="xl" title={`Agent “${result.agent.name}” created`} footer={<Button variant="primary" onClick={close}>Done</Button>}>
        <div className="space-y-5">
          <div className="rounded-lg border border-warning/40 bg-warning-soft p-3">
            <div className="flex items-center gap-2 text-[13px] font-medium text-warning"><AlertTriangle className="size-4" /> Copy the API key now — it won't be shown again.</div>
            <SecretField className="mt-2.5 bg-surface" value={result.apiKey} />
          </div>
          <div>
            <h3 className="mb-2 text-[13px] font-semibold">Connect your agent</h3>
            <AgentSetupLoader agentId={result.agent.id} apiKey={result.apiKey} />
          </div>
        </div>
      </Dialog>
    )
  }

  return (
    <Dialog
      open={open}
      onClose={close}
      size="lg"
      title="Create agent"
      description="Each coding agent gets its own scoped API key for the MCP server."
      footer={
        <>
          <Button variant="ghost" onClick={close}>Cancel</Button>
          <Button variant="primary" icon={<KeyRound className="size-3.5" />} loading={create.isPending} disabled={!name.trim() || scopes.length === 0 || (restrict && allow.length === 0)} onClick={() => create.mutate()}>
            Create & generate key
          </Button>
        </>
      }
    >
      <div className="space-y-5">
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Name"><Input data-autofocus value={name} onChange={(e) => setName(e.target.value)} placeholder="alice-claude-code" /></Field>
          <Field label="Kind">
            <Select value={kind} onChange={(e) => setKind(e.target.value as AgentKind)}>
              {AGENT_KINDS.map((k) => <option key={k} value={k}>{k === 'ClaudeCode' ? 'Claude Code' : k === 'Codex' ? 'Codex CLI' : 'Other MCP client'}</option>)}
            </Select>
          </Field>
        </div>
        <fieldset className="space-y-2.5">
          <legend className="mb-2 text-xs font-medium">Scopes</legend>
          {(Object.keys(SCOPE_INFO) as AgentScope[]).map((s) => (
            <Checkbox key={s} checked={scopes.includes(s)} onChange={() => setScopes((x) => toggle(x, s))} label={s} description={SCOPE_INFO[s]} />
          ))}
        </fieldset>
        <fieldset className="space-y-2.5">
          <legend className="mb-2 text-xs font-medium">Repository access</legend>
          <Checkbox checked={restrict} onChange={setRestrict} label="Restrict to selected repositories" description="By default the agent can read every repository in the workspace." />
          {restrict && (
            <div className="max-h-48 space-y-2 overflow-y-auto rounded-lg border border-border p-3">
              {(repos.data ?? []).length === 0 && <p className="text-xs text-muted">No repositories registered yet.</p>}
              {(repos.data ?? []).map((r) => (
                <Checkbox key={r.id} checked={allow.includes(r.id)} onChange={() => setAllow((x) => toggle(x, r.id))} label={r.name} description={`${humanize(r.provider)} · ${r.source}`} />
              ))}
            </div>
          )}
        </fieldset>
      </div>
    </Dialog>
  )
}
