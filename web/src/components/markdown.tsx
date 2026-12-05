import { useMemo } from 'react'
import { renderMarkdown } from '@/lib/markdown'
import { cn } from '@/lib/utils'

/** Renders untrusted markdown. Output is sanitized with DOMPurify in renderMarkdown(). */
export function Markdown({ source, className }: { source: string; className?: string }) {
  const html = useMemo(() => renderMarkdown(source), [source])
  return <div className={cn('prose-cc', className)} dangerouslySetInnerHTML={{ __html: html }} />
}
