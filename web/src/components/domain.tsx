import type { ReactNode } from 'react'
import { Bot, CheckCircle2, Cpu, FileCode2, ShieldAlert, ShieldCheck, ShieldQuestion, Sparkles, UserRound, XCircle } from 'lucide-react'
import { Badge, Progress, Tooltip, type Tone } from '@/components/ui'
import type {
  JobDto, JobStatus, KnowledgeOrigin, KnowledgeStatus, RepositoryStatus, VerificationStatus,
} from '@/api/types'
import { cn, fmtDuration, fmtRelative, humanize } from '@/lib/utils'

export function PageHeader({ title, description, actions, icon }: { title: ReactNode; description?: ReactNode; actions?: ReactNode; icon?: ReactNode }) {
  return (
    <div className="mb-6 flex flex-col gap-3 sm:flex-row sm:items-end sm:justify-between">
      <div className="flex min-w-0 items-start gap-3">
        {icon && <div className="mt-0.5 flex size-9 shrink-0 items-center justify-center rounded-lg border border-border bg-surface text-muted [&>svg]:size-[18px]">{icon}</div>}
        <div className="min-w-0">
          <h1 className="text-xl font-semibold tracking-tight text-fg">{title}</h1>
          {description && <p className="mt-1 text-[13px] text-muted">{description}</p>}
        </div>
      </div>
      {actions && <div className="flex flex-wrap items-center gap-2">{actions}</div>}
    </div>
  )
}

const repoTone: Record<RepositoryStatus, Tone> = { Pending: 'neutral', Syncing: 'info', Indexing: 'info', Ready: 'success', Error: 'danger' }
export function RepoStatusBadge({ status }: { status: RepositoryStatus }) {
  return <Badge tone={repoTone[status] ?? 'neutral'} dot className={cn((status === 'Syncing' || status === 'Indexing') && '[&>span]:animate-pulse')}>{status}</Badge>
}

const jobTone: Record<JobStatus, Tone> = { Queued: 'neutral', Running: 'info', Succeeded: 'success', Failed: 'danger', Cancelled: 'outline' }
export function JobStatusBadge({ status }: { status: JobStatus }) {
  return <Badge tone={jobTone[status] ?? 'neutral'} dot className={cn(status === 'Running' && '[&>span]:animate-pulse')}>{status}</Badge>
}

const kStatusTone: Record<KnowledgeStatus, Tone> = {
  Proposed: 'accent', Active: 'success', NeedsReview: 'warning', Outdated: 'neutral', Rejected: 'danger', Superseded: 'outline', Merged: 'outline',
}
export function KnowledgeStatusBadge({ status }: { status: KnowledgeStatus }) {
  return <Badge tone={kStatusTone[status] ?? 'neutral'}>{humanize(status)}</Badge>
}

const originMeta: Record<KnowledgeOrigin, { icon: ReactNode; label: string; hint: string }> = {
  Extracted: { icon: <FileCode2 className="size-3" />, label: 'Extracted', hint: 'Deterministic code analysis (highest trust)' },
  AiInferred: { icon: <Sparkles className="size-3" />, label: 'AI inferred', hint: 'Produced by LLM summarization/extraction' },
  AgentContributed: { icon: <Bot className="size-3" />, label: 'Agent', hint: 'Contributed by a coding agent via MCP' },
  HumanAuthored: { icon: <UserRound className="size-3" />, label: 'Human', hint: 'Written or edited by an engineer' },
}
export function OriginBadge({ origin }: { origin: KnowledgeOrigin }) {
  const m = originMeta[origin] ?? { icon: <Cpu className="size-3" />, label: origin, hint: origin }
  return (
    <Tooltip content={m.hint}>
      <Badge tone="outline">{m.icon}{m.label}</Badge>
    </Tooltip>
  )
}

export function VerificationBadge({ verification }: { verification: VerificationStatus }) {
  if (verification === 'Verified') return <Badge tone="success"><ShieldCheck className="size-3" />Verified</Badge>
  if (verification === 'Disputed') return <Badge tone="danger"><ShieldAlert className="size-3" />Disputed</Badge>
  return <Badge tone="neutral"><ShieldQuestion className="size-3" />Unverified</Badge>
}

export function RiskBadge({ level }: { level: string }) {
  const l = level.toLowerCase()
  const tone: Tone = l.includes('high') || l.includes('critical') ? 'danger' : l.includes('med') ? 'warning' : l.includes('low') ? 'success' : 'neutral'
  return <Badge tone={tone} dot>{humanize(level)} risk</Badge>
}

export function SuccessIcon({ ok }: { ok: boolean }) {
  return ok ? <CheckCircle2 className="size-3.5 text-success" aria-label="success" /> : <XCircle className="size-3.5 text-danger" aria-label="failed" />
}

/** Stable language colors (GitHub-like) for the languages bar; unknown languages get a neutral hue. */
const LANG_COLORS: Record<string, string> = {
  csharp: '#178600', 'c#': '#178600', typescript: '#3178c6', javascript: '#e8c400', python: '#3572a5', go: '#00add8',
  java: '#b07219', kotlin: '#a97bff', rust: '#dea584', ruby: '#701516', php: '#4f5d95', sql: '#e38c00', tsql: '#e38c00',
  html: '#e34c26', css: '#563d7c', scss: '#c6538c', markdown: '#6b7a8f', json: '#8a8f98', yaml: '#cb171e', xml: '#0060ac',
  shell: '#89e051', bash: '#89e051', powershell: '#012456', dockerfile: '#384d54', terraform: '#7b42bc', bicep: '#519aba',
  tsx: '#3178c6', jsx: '#e8c400', vue: '#41b883', svelte: '#ff3e00', swift: '#f05138', c: '#555555', cpp: '#f34b7d', 'c++': '#f34b7d',
  protobuf: '#6f8fb0', graphql: '#e10098', razor: '#512be4', fsharp: '#b845fc', toml: '#9c4221',
}
export function langColor(lang: string): string {
  return LANG_COLORS[lang.toLowerCase()] ?? '#8b93a1'
}

export function LanguagesBar({ languages, showLegend = false, max = 4 }: { languages: Record<string, number>; showLegend?: boolean; max?: number }) {
  const entries = Object.entries(languages ?? {}).filter(([, n]) => n > 0).sort((a, b) => b[1] - a[1])
  const total = entries.reduce((s, [, n]) => s + n, 0)
  if (!total) return <span className="text-xs text-subtle">—</span>
  return (
    <div className="min-w-0">
      <div className="flex h-1.5 w-full gap-px overflow-hidden rounded-full bg-surface-3">
        {entries.map(([lang, n]) => (
          <div key={lang} title={`${lang}: ${n} files (${Math.round((n / total) * 100)}%)`} style={{ width: `${(n / total) * 100}%`, background: langColor(lang) }} />
        ))}
      </div>
      {showLegend && (
        <div className="mt-1.5 flex flex-wrap gap-x-3 gap-y-1">
          {entries.slice(0, max).map(([lang, n]) => (
            <span key={lang} className="inline-flex items-center gap-1 text-[11px] text-muted">
              <span className="size-2 rounded-full" style={{ background: langColor(lang) }} />
              {lang} <span className="text-subtle tabular-nums">{Math.round((n / total) * 100)}%</span>
            </span>
          ))}
          {entries.length > max && <span className="text-[11px] text-subtle">+{entries.length - max}</span>}
        </div>
      )}
    </div>
  )
}

export function JobRow({ job, showRepo = true, action }: { job: JobDto; showRepo?: boolean; action?: ReactNode }) {
  const active = job.status === 'Running' || job.status === 'Queued'
  return (
    <div className="flex items-center gap-3 px-4 py-2.5">
      <div className="min-w-0 flex-1">
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-[13px] font-medium text-fg">{humanize(job.kind)}</span>
          {showRepo && job.repositoryName && <span className="truncate text-[13px] text-muted">· {job.repositoryName}</span>}
          <JobStatusBadge status={job.status} />
          <Badge tone="outline">{humanize(job.trigger)}</Badge>
        </div>
        <div className="mt-1 truncate text-xs text-muted" title={job.error ?? job.message ?? undefined}>
          {job.error ? <span className="text-danger">{job.error}</span> : job.message ?? (active ? 'Waiting for a worker…' : '')}
        </div>
        {active && <Progress className="mt-1.5" value={job.progress} indeterminate={job.status === 'Queued'} />}
      </div>
      <div className="shrink-0 text-right text-[11px] text-subtle tabular-nums">
        <div>{active ? `${Math.round(job.progress)}%` : fmtDuration(job.startedAt, job.completedAt)}</div>
        <div>{fmtRelative(job.createdAt)}</div>
      </div>
      {action}
    </div>
  )
}

export function Stat({ label, value, sub, icon, tone }: { label: ReactNode; value: ReactNode; sub?: ReactNode; icon?: ReactNode; tone?: 'warning' | 'danger' }) {
  return (
    <div className="rounded-xl border border-border bg-surface p-4 shadow-card">
      <div className="flex items-center justify-between gap-2 text-xs text-muted">
        <span className="truncate">{label}</span>
        {icon && <span className="text-subtle [&>svg]:size-3.5">{icon}</span>}
      </div>
      <div className={cn('mt-1.5 text-[22px] leading-none font-semibold tracking-tight text-fg tabular-nums', tone === 'warning' && 'text-warning', tone === 'danger' && 'text-danger')}>{value}</div>
      {sub && <div className="mt-1.5 truncate text-xs text-muted">{sub}</div>}
    </div>
  )
}
