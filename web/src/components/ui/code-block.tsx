import { useState } from 'react'
import { Check, Copy } from 'lucide-react'
import { cn, copyText } from '@/lib/utils'
import { useToast } from './toast'

export function CopyButton({ text, className, label = 'Copy' }: { text: string; className?: string; label?: string }) {
  const [copied, setCopied] = useState(false)
  const { toast } = useToast()
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      className={cn('inline-flex size-7 items-center justify-center rounded-md text-muted transition-colors hover:bg-surface-3 hover:text-fg', className)}
      onClick={async () => {
        const ok = await copyText(text)
        if (ok) {
          setCopied(true)
          setTimeout(() => setCopied(false), 1500)
        } else toast({ title: 'Copy failed', description: 'Select the text and copy it manually.', variant: 'error' })
      }}
    >
      {copied ? <Check className="size-3.5 text-success" /> : <Copy className="size-3.5" />}
    </button>
  )
}

export function CodeBlock({ code, title, className, wrap, maxHeight = 360 }: { code: string; title?: string; className?: string; wrap?: boolean; maxHeight?: number }) {
  return (
    <div className={cn('group relative overflow-hidden rounded-lg border border-border bg-surface-2', className)}>
      {title && (
        <div className="flex items-center justify-between border-b border-border px-3 py-1.5">
          <span className="font-mono text-[11px] text-muted">{title}</span>
          <CopyButton text={code} />
        </div>
      )}
      {!title && <CopyButton text={code} className="absolute top-1.5 right-1.5 bg-surface-2 opacity-80 group-hover:opacity-100" />}
      <pre className={cn('overflow-auto px-3 py-2.5 font-mono text-[12px] leading-relaxed text-fg', wrap ? 'break-all whitespace-pre-wrap' : 'whitespace-pre', !title && 'pr-10')} style={{ maxHeight }}>
        {code}
      </pre>
    </div>
  )
}

/** One-line secret/command display with copy. */
export function SecretField({ value, className }: { value: string; className?: string }) {
  return (
    <div className={cn('flex items-center gap-2 rounded-lg border border-border bg-surface-2 py-1 pr-1 pl-3', className)}>
      <code className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-fg select-all">{value}</code>
      <CopyButton text={value} />
    </div>
  )
}
