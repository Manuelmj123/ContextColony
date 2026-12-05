export function Logo({ className = 'size-7' }: { className?: string }) {
  return (
    <svg viewBox="0 0 32 32" className={className} aria-hidden>
      <rect width="32" height="32" rx="8" fill="var(--accent)" />
      <g stroke="var(--accent-fg)" strokeWidth="1.6" opacity=".75">
        <path d="M10 11 22 11M10 11 16 22M22 11 16 22" />
      </g>
      <g fill="var(--accent-fg)">
        <circle cx="10" cy="11" r="3" />
        <circle cx="22" cy="11" r="3" />
        <circle cx="16" cy="22" r="3" />
      </g>
    </svg>
  )
}
