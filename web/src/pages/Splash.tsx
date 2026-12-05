import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Loader2 } from 'lucide-react'
import { Logo } from '@/components/layout/Logo'
import { Button, Card, ErrorState, Field, Input } from '@/components/ui'
import { workspacesApi } from '@/api/workspaces'
import { qk } from '@/api/keys'

export function Splash({ error, onRetry }: { error?: unknown; onRetry?: () => void }) {
  return (
    <div className="flex h-full flex-col items-center justify-center gap-4 p-6">
      <Logo className="size-10" />
      {error ? (
        <Card className="w-full max-w-md"><ErrorState error={error} onRetry={onRetry} /></Card>
      ) : (
        <Loader2 className="size-5 animate-spin text-subtle" aria-label="Loading" />
      )}
    </div>
  )
}

/** Shown when the signed-in user is not a member of any workspace. */
export function NoWorkspace() {
  const [name, setName] = useState('')
  const qc = useQueryClient()
  const m = useMutation({
    mutationFn: () => workspacesApi.create({ name: name.trim() }),
    onSuccess: async () => {
      await qc.invalidateQueries({ queryKey: qk.workspaces })
      await qc.invalidateQueries({ queryKey: qk.me })
    },
  })
  return (
    <div className="flex h-full items-center justify-center p-6">
      <Card className="w-full max-w-md p-6">
        <Logo className="mb-4 size-9" />
        <h1 className="text-lg font-semibold">No workspace yet</h1>
        <p className="mt-1 text-[13px] text-muted">You're not a member of any workspace. Ask an admin to invite you, or create your own.</p>
        <form className="mt-5 space-y-3" onSubmit={(e) => { e.preventDefault(); if (name.trim()) m.mutate() }}>
          <Field label="Workspace name"><Input value={name} onChange={(e) => setName(e.target.value)} placeholder="Platform team" /></Field>
          <Button type="submit" variant="primary" className="w-full" loading={m.isPending} disabled={!name.trim()}>Create workspace</Button>
        </form>
      </Card>
    </div>
  )
}
