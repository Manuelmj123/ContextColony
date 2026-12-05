import { useDeferredValue, useEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { useNavigate } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { BookOpen, Bot, FolderGit2, Moon, Plus, Search, Sun } from 'lucide-react'
import { useWs } from '@/lib/session'
import { useTheme } from '@/lib/theme'
import { repositoriesApi } from '@/api/repositories'
import { knowledgeApi } from '@/api/knowledge'
import { qk } from '@/api/keys'
import { Kbd } from '@/components/ui'
import { cn, humanize } from '@/lib/utils'
import { NAV } from './nav'

interface Cmd {
  id: string
  group: string
  label: string
  hint?: string
  icon: ReactNode
  keywords?: string
  run: () => void
}

export function CommandPalette({ open, onClose }: { open: boolean; onClose: () => void }) {
  if (!open) return null
  return createPortal(<PaletteBody onClose={onClose} />, document.body)
}

function PaletteBody({ onClose }: { onClose: () => void }) {
  const ws = useWs()
  const navigate = useNavigate()
  const { resolved, toggle } = useTheme()
  const [q, setQ] = useState('')
  const [index, setIndex] = useState(0)
  const deferred = useDeferredValue(q.trim())
  const inputRef = useRef<HTMLInputElement>(null)
  const listRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    inputRef.current?.focus()
  }, [])

  const repos = useQuery({ queryKey: [...qk.area(ws, 'repositories')], queryFn: () => repositoriesApi.list(ws), staleTime: 30_000 })
  const knowledge = useQuery({
    queryKey: [...qk.area(ws, 'knowledge'), 'palette', deferred],
    queryFn: () => knowledgeApi.list(ws, { query: deferred, pageSize: 6 }),
    enabled: deferred.length >= 2,
    staleTime: 30_000,
  })

  const go = (to: string) => () => {
    navigate(to)
    onClose()
  }

  const commands = useMemo<Cmd[]>(() => {
    const cmds: Cmd[] = NAV.map((n) => ({ id: `nav:${n.to}`, group: 'Navigate', label: n.label, icon: <n.icon />, keywords: n.keywords, run: go(n.to) }))
    cmds.push(
      { id: 'act:add-repo', group: 'Actions', label: 'Add repository', icon: <Plus />, keywords: 'register index', run: go('/repositories?add=1') },
      { id: 'act:new-agent', group: 'Actions', label: 'Create agent key', icon: <Bot />, keywords: 'mcp claude codex', run: go('/agents?create=1') },
      { id: 'act:new-knowledge', group: 'Actions', label: 'Write knowledge entry', icon: <BookOpen />, keywords: 'create author', run: go('/knowledge?new=1') },
      {
        id: 'act:theme', group: 'Actions', label: `Switch to ${resolved === 'dark' ? 'light' : 'dark'} theme`, icon: resolved === 'dark' ? <Sun /> : <Moon />, keywords: 'theme dark light',
        run: () => { toggle(); onClose() },
      },
    )
    for (const r of repos.data ?? []) {
      cmds.push({ id: `repo:${r.id}`, group: 'Repositories', label: r.name, hint: r.source, icon: <FolderGit2 />, keywords: r.source, run: go(`/repositories/${r.id}`) })
    }
    return cmds
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [repos.data, resolved])

  const filtered = useMemo(() => {
    const needle = q.trim().toLowerCase()
    const base = needle
      ? commands.filter((c) => `${c.label} ${c.keywords ?? ''} ${c.group}`.toLowerCase().includes(needle))
      : commands.filter((c) => c.group !== 'Repositories' || commands.indexOf(c) < 20)
    const k: Cmd[] = (knowledge.data?.items ?? []).map((e) => ({
      id: `k:${e.id}`, group: 'Knowledge', label: e.title, hint: humanize(e.type), icon: <BookOpen />, run: go(`/knowledge?entry=${e.id}`),
    }))
    return needle.length >= 2 ? [...base, ...k] : base
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [commands, q, knowledge.data])

  const active = Math.min(index, Math.max(0, filtered.length - 1))

  useEffect(() => {
    listRef.current?.querySelector(`[data-idx="${active}"]`)?.scrollIntoView({ block: 'nearest' })
  }, [active])

  const onKey = (e: KeyboardEvent) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); setIndex((i) => Math.min(filtered.length - 1, i + 1)) }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setIndex((i) => Math.max(0, i - 1)) }
    else if (e.key === 'Enter') { e.preventDefault(); filtered[active]?.run() }
    else if (e.key === 'Escape') { e.preventDefault(); onClose() }
  }

  return (
    <div className="fixed inset-0 z-[60] flex items-start justify-center p-4 pt-[12vh]">
      <div className="fixed inset-0 animate-fade-in bg-black/40 backdrop-blur-[2px]" onClick={onClose} aria-hidden />
      <div role="dialog" aria-modal="true" aria-label="Command palette" className="relative w-full max-w-xl animate-pop-in overflow-hidden rounded-xl border border-border bg-surface shadow-pop" onKeyDown={onKey}>
        <div className="flex items-center gap-2.5 border-b border-border px-4">
          <Search className="size-4 text-subtle" />
          <input
            ref={inputRef}
            value={q}
            onChange={(e) => { setQ(e.target.value); setIndex(0) }}
            placeholder="Search pages, repositories, knowledge…"
            className="h-12 flex-1 bg-transparent text-sm text-fg placeholder:text-subtle focus:outline-none"
            role="combobox"
            aria-expanded="true"
            aria-controls="cc-palette-list"
            aria-activedescendant={filtered[active] ? `cc-cmd-${active}` : undefined}
          />
          <Kbd>Esc</Kbd>
        </div>
        <div ref={listRef} id="cc-palette-list" role="listbox" className="max-h-[52vh] overflow-y-auto p-1.5">
          {filtered.length === 0 && (
            <div className="px-3 py-8 text-center text-[13px] text-muted">{knowledge.isFetching ? 'Searching…' : 'No results'}</div>
          )}
          {filtered.map((c, i) => {
            const header = i === 0 || filtered[i - 1].group !== c.group ? c.group : null
            return (
              <div key={c.id}>
                {header && <div className="px-2.5 pt-2 pb-1 text-[11px] font-medium tracking-wide text-subtle uppercase">{header}</div>}
                <button
                  type="button"
                  id={`cc-cmd-${i}`}
                  data-idx={i}
                  role="option"
                  aria-selected={i === active}
                  onMouseMove={() => setIndex(i)}
                  onClick={c.run}
                  className={cn('flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-left text-[13px]', i === active ? 'bg-surface-2 text-fg' : 'text-muted')}
                >
                  <span className="text-subtle [&>svg]:size-4">{c.icon}</span>
                  <span className="min-w-0 flex-1 truncate">{c.label}</span>
                  {c.hint && <span className="max-w-[40%] truncate text-xs text-subtle">{c.hint}</span>}
                </button>
              </div>
            )
          })}
          {knowledge.isFetching && filtered.length > 0 && <div className="px-3 py-2 text-xs text-subtle">Searching knowledge…</div>}
        </div>
        <div className="flex items-center gap-3 border-t border-border px-4 py-2 text-[11px] text-subtle">
          <span className="inline-flex items-center gap-1"><Kbd>↑</Kbd><Kbd>↓</Kbd> navigate</span>
          <span className="inline-flex items-center gap-1"><Kbd>↵</Kbd> open</span>
        </div>
      </div>
    </div>
  )
}
