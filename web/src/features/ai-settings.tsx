import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { CheckCircle2, CircleAlert, KeyRound, Plug, Plus } from 'lucide-react'
import { credentialsApi, settingsApi } from '@/api/settings'
import { qk } from '@/api/keys'
import type { AiOperation, AiProviderConfig, AiSettings, CredentialKind } from '@/api/types'
import { Badge, Button, Card, Dialog, Field, Input, Select, Switch, useToast } from '@/components/ui'
import { cn } from '@/lib/utils'

interface ProviderOption {
  value: string
  label: string
  local: boolean
  embedding: boolean
  chat: boolean
  endpoint?: 'required' | 'optional'
  embedModel?: string
  chatModel?: string
  endpointPlaceholder?: string
}

export const PROVIDERS: ProviderOption[] = [
  { value: 'builtin', label: 'Built-in (local, offline)', local: true, embedding: true, chat: false },
  { value: 'none', label: 'Disabled', local: true, embedding: false, chat: true },
  { value: 'ollama', label: 'Ollama', local: true, embedding: true, chat: true, endpoint: 'optional', endpointPlaceholder: 'http://ollama:11434', embedModel: 'nomic-embed-text', chatModel: 'llama3.1' },
  { value: 'openai', label: 'OpenAI', local: false, embedding: true, chat: true, embedModel: 'text-embedding-3-small', chatModel: 'gpt-4o-mini' },
  { value: 'azure-openai', label: 'Azure OpenAI', local: false, embedding: true, chat: true, endpoint: 'required', endpointPlaceholder: 'https://my-resource.openai.azure.com', embedModel: 'deployment name', chatModel: 'deployment name' },
  { value: 'anthropic', label: 'Anthropic', local: false, embedding: false, chat: true, chatModel: 'model id' },
  { value: 'gemini', label: 'Google Gemini', local: false, embedding: true, chat: true, embedModel: 'text-embedding-004', chatModel: 'gemini model id' },
  { value: 'openai-compatible', label: 'OpenAI-compatible', local: false, embedding: true, chat: true, endpoint: 'required', endpointPlaceholder: 'http://localhost:1234/v1', embedModel: 'model id', chatModel: 'model id' },
]

const OP_META: Record<AiOperation, { key: keyof Pick<AiSettings, 'embedding' | 'summarization' | 'extraction' | 'rerank'>; title: string; description: string }> = {
  Embedding: { key: 'embedding', title: 'Embeddings', description: 'Vectors for semantic search over code and knowledge. The built-in model works offline with zero API keys.' },
  Summarization: { key: 'summarization', title: 'Summarization', description: 'Optional LLM summaries of files, symbols and repositories. Disabled = deterministic summaries.' },
  Extraction: { key: 'extraction', title: 'Knowledge extraction', description: 'Optional LLM that infers business rules and workflows from code. Disabled = static analysis only.' },
  Rerank: { key: 'rerank', title: 'Reranking', description: 'Optional LLM reranking of retrieval results. Disabled = hybrid lexical + vector scoring.' },
}

export const AI_OPS: AiOperation[] = ['Embedding', 'Summarization', 'Extraction', 'Rerank']

export function providerLabel(p: string) {
  return PROVIDERS.find((x) => x.value === p)?.label ?? p
}

export function OperationEditor({ operation, value, onChange, canManageCredentials }: { operation: AiOperation; value: AiProviderConfig; onChange: (c: AiProviderConfig) => void; canManageCredentials: boolean }) {
  const meta = OP_META[operation]
  const isEmbedding = operation === 'Embedding'
  const options = PROVIDERS.filter((p) => (isEmbedding ? p.embedding : p.chat))
  const current = PROVIDERS.find((p) => p.value === value.provider)
  const set = (patch: Partial<AiProviderConfig>) => onChange({ ...value, ...patch })
  const [newCred, setNewCred] = useState(false)
  const credentials = useQuery({ queryKey: qk.credentials, queryFn: credentialsApi.list, enabled: canManageCredentials, retry: false })
  const aiCreds = (credentials.data ?? []).filter((c) => c.kind === 'AiApiKey')
  const test = useMutation({ mutationFn: () => settingsApi.testAi({ operation, config: value }), meta: { silent: true } })
  const configurable = value.provider !== 'builtin' && value.provider !== 'none'

  return (
    <Card className="p-4">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0 max-w-xl">
          <div className="flex items-center gap-2">
            <h3 className="text-[13px] font-semibold">{meta.title}</h3>
            {current && value.provider !== 'none' && <Badge tone={current.local ? 'success' : 'warning'}>{current.local ? 'Local' : 'External'}</Badge>}
          </div>
          <p className="mt-0.5 text-xs text-muted">{meta.description}</p>
        </div>
        <div className="flex items-center gap-2">
          <Select
            className="w-56"
            value={value.provider}
            aria-label={`${meta.title} provider`}
            onChange={(e) => {
              const p = PROVIDERS.find((x) => x.value === e.target.value)
              set({
                provider: e.target.value,
                model: e.target.value === 'builtin' ? 'builtin-hash-v1' : '',
                dimensions: e.target.value === 'builtin' ? 384 : isEmbedding ? value.dimensions : null,
                endpoint: p?.endpoint ? value.endpoint : null,
              })
              test.reset()
            }}
          >
            {options.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
          </Select>
          {value.provider !== 'none' && (
            <Button size="md" icon={<Plug className="size-3.5" />} loading={test.isPending} onClick={() => test.mutate()}>Test</Button>
          )}
        </div>
      </div>

      {test.data && (
        <div className={cn('mt-3 flex items-start gap-2 rounded-lg px-3 py-2 text-xs', test.data.ok ? 'bg-success-soft text-success' : 'bg-danger-soft text-danger')}>
          {test.data.ok ? <CheckCircle2 className="mt-px size-3.5 shrink-0" /> : <CircleAlert className="mt-px size-3.5 shrink-0" />}
          <span className="break-words">{test.data.message}</span>
        </div>
      )}
      {test.isError && (
        <div className="mt-3 flex items-start gap-2 rounded-lg bg-danger-soft px-3 py-2 text-xs text-danger">
          <CircleAlert className="mt-px size-3.5 shrink-0" />{(test.error as Error).message}
        </div>
      )}

      {configurable && (
        <div className="mt-4 grid gap-3 border-t border-border pt-4 sm:grid-cols-2 lg:grid-cols-3">
          <Field label={value.provider === 'azure-openai' ? 'Deployment' : 'Model'}>
            <Input value={value.model} onChange={(e) => set({ model: e.target.value })} placeholder={isEmbedding ? current?.embedModel : current?.chatModel} />
          </Field>
          {current?.endpoint && (
            <Field label={`Endpoint${current.endpoint === 'optional' ? ' (optional)' : ''}`}>
              <Input value={value.endpoint ?? ''} onChange={(e) => set({ endpoint: e.target.value || null })} placeholder={current.endpointPlaceholder} />
            </Field>
          )}
          {value.provider === 'azure-openai' && (
            <Field label="API version"><Input value={value.apiVersion ?? ''} onChange={(e) => set({ apiVersion: e.target.value || null })} placeholder="2024-10-21" /></Field>
          )}
          {isEmbedding && (
            <Field label="Dimensions" hint="Leave empty to use the model default.">
              <Input type="number" min={1} value={value.dimensions ?? ''} onChange={(e) => set({ dimensions: e.target.value ? Number(e.target.value) : null })} />
            </Field>
          )}
          {!current?.local || value.provider === 'ollama' ? (
            <>
              <Field label="API key credential">
                <div className="flex gap-1.5">
                  <Select className="flex-1" value={value.credentialId ?? ''} onChange={(e) => set({ credentialId: e.target.value || null })} disabled={!canManageCredentials}>
                    <option value="">None</option>
                    {aiCreds.map((c) => <option key={c.id} value={c.id}>{c.name} ({c.hint})</option>)}
                  </Select>
                  {canManageCredentials && (
                    <Button size="icon" aria-label="Add API key" title="Add API key" onClick={() => setNewCred(true)}><Plus className="size-4" /></Button>
                  )}
                </div>
              </Field>
              <Field label="…or environment variable" hint="Read on the server, e.g. OPENAI_API_KEY.">
                <Input className="font-mono" value={value.apiKeyEnvVar ?? ''} onChange={(e) => set({ apiKeyEnvVar: e.target.value || null })} placeholder="OPENAI_API_KEY" />
              </Field>
            </>
          ) : null}
          <Field label="Input $ / 1M tokens">
            <Input type="number" min={0} step="0.01" value={value.inputCostPerMillion} onChange={(e) => set({ inputCostPerMillion: Number(e.target.value) || 0 })} />
          </Field>
          {!isEmbedding && (
            <Field label="Output $ / 1M tokens">
              <Input type="number" min={0} step="0.01" value={value.outputCostPerMillion} onChange={(e) => set({ outputCostPerMillion: Number(e.target.value) || 0 })} />
            </Field>
          )}
        </div>
      )}
      <NewCredentialDialog
        open={newCred}
        kind="AiApiKey"
        onClose={() => setNewCred(false)}
        onCreated={(id) => set({ credentialId: id })}
      />
    </Card>
  )
}

export function NewCredentialDialog({ open, onClose, onCreated, kind }: { open: boolean; onClose: () => void; onCreated?: (id: string) => void; kind: CredentialKind }) {
  const [name, setName] = useState('')
  const [value, setValue] = useState('')
  const qc = useQueryClient()
  const { toast } = useToast()
  const m = useMutation({
    mutationFn: () => credentialsApi.create({ name: name.trim(), kind, value }),
    onSuccess: (c) => {
      void qc.invalidateQueries({ queryKey: qk.credentials })
      toast({ title: `Credential “${c.name}” stored`, description: 'Encrypted at rest; the value is never shown again.', variant: 'success' })
      onCreated?.(c.id)
      setName('')
      setValue('')
      onClose()
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      size="sm"
      title={kind === 'AiApiKey' ? 'Add AI API key' : 'Add credential'}
      description="Secrets are encrypted with ASP.NET Data Protection and never returned by the API."
      footer={
        <>
          <Button variant="ghost" onClick={onClose}>Cancel</Button>
          <Button variant="primary" icon={<KeyRound className="size-3.5" />} loading={m.isPending} disabled={!name.trim() || !value} onClick={() => m.mutate()}>Save</Button>
        </>
      }
    >
      <div className="space-y-4">
        <Field label="Name"><Input data-autofocus value={name} onChange={(e) => setName(e.target.value)} placeholder={kind === 'AiApiKey' ? 'openai-prod' : 'github-readonly'} /></Field>
        <Field label="Secret value"><Input type="password" autoComplete="off" value={value} onChange={(e) => setValue(e.target.value)} /></Field>
      </div>
    </Dialog>
  )
}

export function AiSettingsEditor({ value, onChange, canManageCredentials, showLimits = true }: { value: AiSettings; onChange: (s: AiSettings) => void; canManageCredentials: boolean; showLimits?: boolean }) {
  return (
    <div className="space-y-3">
      {AI_OPS.map((op) => {
        const key = OP_META[op].key
        return <OperationEditor key={op} operation={op} value={value[key]} onChange={(c) => onChange({ ...value, [key]: c })} canManageCredentials={canManageCredentials} />
      })}
      {showLimits && (
        <Card className="p-4">
          <h3 className="text-[13px] font-semibold">Limits & caching</h3>
          <div className="mt-3 grid gap-3 sm:grid-cols-3">
            <Field label="Monthly budget (USD)" hint="External calls stop when exhausted; local fallbacks take over.">
              <Input type="number" min={0} step="1" value={value.monthlyBudgetUsd} onChange={(e) => onChange({ ...value, monthlyBudgetUsd: Number(e.target.value) || 0 })} />
            </Field>
            <Field label="Max concurrency">
              <Input type="number" min={1} max={64} value={value.maxConcurrency} onChange={(e) => onChange({ ...value, maxConcurrency: Number(e.target.value) || 1 })} />
            </Field>
            <Field label="Embedding batch size">
              <Input type="number" min={1} max={2048} value={value.embeddingBatchSize} onChange={(e) => onChange({ ...value, embeddingBatchSize: Number(e.target.value) || 1 })} />
            </Field>
          </div>
          <div className="mt-4">
            <Switch checked={value.cacheEnabled} onChange={(v) => onChange({ ...value, cacheEnabled: v })} label="Response cache" description="Reuse identical embedding/LLM results to save cost." />
          </div>
        </Card>
      )}
    </div>
  )
}
