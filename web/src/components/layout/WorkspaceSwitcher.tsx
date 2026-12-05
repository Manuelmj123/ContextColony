import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Check, ChevronsUpDown, Plus } from 'lucide-react'
import { useNavigate } from 'react-router'
import { useWorkspace } from '@/lib/session'
import { workspacesApi } from '@/api/workspaces'
import { qk } from '@/api/keys'
import { Button, Dialog, Field, Input, MenuItem, MenuSeparator, Popover, Textarea, useToast } from '@/components/ui'

export function WorkspaceSwitcher() {
  const { workspace, workspaces, workspaceId, setWorkspaceId, me } = useWorkspace()
  const [creating, setCreating] = useState(false)
  const items = workspaces.length ? workspaces.map((w) => ({ id: w.id, name: w.name, role: w.role })) : me.workspaces
  const current = items.find((w) => w.id === workspaceId)
  const name = workspace?.name ?? current?.name ?? 'Workspace'

  return (
    <>
      <Popover
        className="w-60"
        trigger={({ toggle }) => (
          <button
            type="button"
            onClick={toggle}
            className="flex w-full items-center gap-2.5 rounded-lg px-2 py-1.5 text-left transition-colors hover:bg-surface-2"
          >
            <span className="flex size-6 shrink-0 items-center justify-center rounded-md bg-gradient-to-br from-accent to-[var(--series-7)] text-[11px] font-semibold text-white">
              {name.slice(0, 1).toUpperCase()}
            </span>
            <span className="min-w-0 flex-1">
              <span className="block truncate text-[13px] font-medium text-fg">{name}</span>
              <span className="block truncate text-[11px] text-muted">{current?.role ?? ''}</span>
            </span>
            <ChevronsUpDown className="size-3.5 text-subtle" />
          </button>
        )}
      >
        {(close) => (
          <>
            <div className="px-2 py-1 text-[11px] font-medium tracking-wide text-subtle uppercase">Workspaces</div>
            {items.map((w) => (
              <MenuItem key={w.id} active={w.id === workspaceId} icon={w.id === workspaceId ? <Check /> : <span className="inline-block size-4" />} onClick={() => { setWorkspaceId(w.id); close() }}>
                {w.name}
              </MenuItem>
            ))}
            <MenuSeparator />
            <MenuItem icon={<Plus />} onClick={() => { setCreating(true); close() }}>Create workspace</MenuItem>
          </>
        )}
      </Popover>
      <CreateWorkspaceDialog open={creating} onClose={() => setCreating(false)} />
    </>
  )
}

function CreateWorkspaceDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const qc = useQueryClient()
  const { setWorkspaceId } = useWorkspace()
  const { toast } = useToast()
  const navigate = useNavigate()
  const m = useMutation({
    mutationFn: () => workspacesApi.create({ name: name.trim(), description: description.trim() || null }),
    onSuccess: async (ws) => {
      await qc.invalidateQueries({ queryKey: qk.workspaces })
      await qc.invalidateQueries({ queryKey: qk.me })
      setWorkspaceId(ws.id)
      toast({ title: `Workspace “${ws.name}” created`, variant: 'success' })
      setName('')
      setDescription('')
      onClose()
      navigate('/repositories')
    },
  })
  return (
    <Dialog
      open={open}
      onClose={onClose}
      title="Create workspace"
      description="Workspaces isolate repositories, knowledge, agents and members."
      footer={
        <>
          <Button variant="ghost" onClick={onClose}>Cancel</Button>
          <Button variant="primary" loading={m.isPending} disabled={!name.trim()} onClick={() => m.mutate()}>Create</Button>
        </>
      }
    >
      <form className="space-y-4" onSubmit={(e) => { e.preventDefault(); if (name.trim()) m.mutate() }}>
        <Field label="Name"><Input data-autofocus value={name} onChange={(e) => setName(e.target.value)} placeholder="Platform team" /></Field>
        <Field label="Description" hint="Optional"><Textarea value={description} onChange={(e) => setDescription(e.target.value)} rows={3} /></Field>
      </form>
    </Dialog>
  )
}
