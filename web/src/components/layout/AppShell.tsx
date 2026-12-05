import { Suspense, useEffect, useState, type ReactNode } from 'react'
import { NavLink, Outlet, useLocation, useNavigate } from 'react-router'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { LogOut, Menu, Monitor, Moon, Search, Sun, X } from 'lucide-react'
import { useWorkspace } from '@/lib/session'
import { useTheme, type ThemePreference } from '@/lib/theme'
import { authApi } from '@/api/auth'
import { Button, Kbd, MenuItem, MenuSeparator, Popover, SkeletonRows } from '@/components/ui'
import { cn, isMac } from '@/lib/utils'
import { NAV } from './nav'
import { Logo } from './Logo'
import { WorkspaceSwitcher } from './WorkspaceSwitcher'
import { LiveIndicator } from './LiveIndicator'
import { CommandPalette } from './CommandPalette'

export function AppShell() {
  const [paletteOpen, setPaletteOpen] = useState(false)
  const [mobileNav, setMobileNav] = useState(false)
  const location = useLocation()
  const [lastPath, setLastPath] = useState(location.pathname)
  if (lastPath !== location.pathname) {
    // Close the mobile drawer on navigation.
    setLastPath(location.pathname)
    setMobileNav(false)
  }

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        setPaletteOpen((o) => !o)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  return (
    <div className="flex h-full min-h-0">
      <aside className="hidden w-60 shrink-0 border-r border-border bg-surface lg:flex lg:flex-col">
        <Sidebar onSearch={() => setPaletteOpen(true)} />
      </aside>
      {mobileNav && (
        <div className="fixed inset-0 z-40 lg:hidden">
          <div className="absolute inset-0 bg-black/40" onClick={() => setMobileNav(false)} aria-hidden />
          <aside className="absolute inset-y-0 left-0 flex w-64 animate-fade-in flex-col border-r border-border bg-surface">
            <Sidebar onSearch={() => { setMobileNav(false); setPaletteOpen(true) }} />
          </aside>
        </div>
      )}
      <div className="flex min-w-0 flex-1 flex-col">
        <header className="sticky top-0 z-30 flex h-12 shrink-0 items-center gap-2 border-b border-border bg-bg/85 px-3 backdrop-blur sm:px-5">
          <Button variant="ghost" size="icon" className="lg:hidden" onClick={() => setMobileNav((o) => !o)} aria-label="Toggle navigation">
            {mobileNav ? <X className="size-4" /> : <Menu className="size-4" />}
          </Button>
          <button
            type="button"
            onClick={() => setPaletteOpen(true)}
            className="flex h-8 w-full max-w-sm items-center gap-2 rounded-lg border border-border bg-surface px-2.5 text-[13px] text-subtle transition-colors hover:border-border-strong"
          >
            <Search className="size-3.5" />
            <span className="flex-1 truncate text-left">Search or jump to…</span>
            <span className="hidden items-center gap-0.5 sm:flex"><Kbd>{isMac() ? '⌘' : 'Ctrl'}</Kbd><Kbd>K</Kbd></span>
          </button>
          <div className="ml-auto flex items-center gap-2">
            <LiveIndicator />
            <ThemeMenu />
          </div>
        </header>
        <main className="min-h-0 flex-1 overflow-y-auto">
          <div className="mx-auto w-full max-w-[1440px] px-4 py-6 sm:px-6 lg:px-8">
            <Suspense fallback={<SkeletonRows rows={8} />}>
              <Outlet />
            </Suspense>
          </div>
        </main>
      </div>
      <CommandPalette open={paletteOpen} onClose={() => setPaletteOpen(false)} />
    </div>
  )
}

function Sidebar({ onSearch }: { onSearch: () => void }) {
  return (
    <>
      <div className="flex h-12 items-center gap-2 px-4">
        <Logo className="size-6" />
        <span className="text-[14px] font-semibold tracking-tight text-fg">ContextColony</span>
      </div>
      <div className="px-2 pb-2">
        <WorkspaceSwitcher />
      </div>
      <nav className="flex-1 space-y-0.5 overflow-y-auto px-2 py-1" aria-label="Main">
        {NAV.map((n) => (
          <NavLink
            key={n.to}
            to={n.to}
            end={n.to === '/'}
            className={({ isActive }) =>
              cn(
                'group flex items-center gap-2.5 rounded-lg px-2.5 py-1.5 text-[13px] font-medium transition-colors',
                isActive ? 'bg-surface-2 text-fg' : 'text-muted hover:bg-surface-2 hover:text-fg',
              )
            }
          >
            {({ isActive }) => (
              <>
                <n.icon className={cn('size-4', isActive ? 'text-accent' : 'text-subtle group-hover:text-muted')} />
                {n.label}
              </>
            )}
          </NavLink>
        ))}
        <button type="button" onClick={onSearch} className="flex w-full items-center gap-2.5 rounded-lg px-2.5 py-1.5 text-[13px] font-medium text-muted hover:bg-surface-2 hover:text-fg lg:hidden">
          <Search className="size-4 text-subtle" /> Search
        </button>
      </nav>
      <UserMenu />
    </>
  )
}

function ThemeMenu() {
  const { preference, resolved, setPreference } = useTheme()
  const opts: { v: ThemePreference; label: string; icon: ReactNode }[] = [
    { v: 'light', label: 'Light', icon: <Sun /> },
    { v: 'dark', label: 'Dark', icon: <Moon /> },
    { v: 'system', label: 'System', icon: <Monitor /> },
  ]
  return (
    <Popover
      align="end"
      className="min-w-40"
      trigger={({ toggle }) => (
        <Button variant="ghost" size="icon" onClick={toggle} aria-label="Theme">
          {resolved === 'dark' ? <Moon className="size-4" /> : <Sun className="size-4" />}
        </Button>
      )}
    >
      {(close) => opts.map((o) => (
        <MenuItem key={o.v} icon={o.icon} active={preference === o.v} onClick={() => { setPreference(o.v); close() }}>
          {o.label}{preference === o.v ? ' ✓' : ''}
        </MenuItem>
      ))}
    </Popover>
  )
}

function UserMenu() {
  const { me } = useWorkspace()
  const qc = useQueryClient()
  const navigate = useNavigate()
  const logout = useMutation({
    mutationFn: authApi.logout,
    onSettled: () => {
      qc.clear()
      navigate('/login', { replace: true })
    },
  })
  return (
    <div className="border-t border-border p-2">
      <Popover
        side="top"
        className="w-56"
        trigger={({ toggle }) => (
          <button type="button" onClick={toggle} className="flex w-full items-center gap-2.5 rounded-lg px-2 py-1.5 text-left hover:bg-surface-2">
            <span className="flex size-7 shrink-0 items-center justify-center rounded-full bg-surface-3 text-xs font-semibold text-fg">
              {(me.user.displayName || me.user.email).slice(0, 1).toUpperCase()}
            </span>
            <span className="min-w-0 flex-1">
              <span className="block truncate text-[13px] font-medium text-fg">{me.user.displayName || me.user.email}</span>
              <span className="block truncate text-[11px] text-muted">{me.user.email}</span>
            </span>
          </button>
        )}
      >
        {(close) => (
          <>
            <div className="px-2 py-1.5 text-xs text-muted">{me.user.isAdmin ? 'System administrator' : 'Member'}</div>
            <MenuSeparator />
            <MenuItem icon={<LogOut />} onClick={() => { close(); logout.mutate() }}>Sign out</MenuItem>
          </>
        )}
      </Popover>
    </div>
  )
}
