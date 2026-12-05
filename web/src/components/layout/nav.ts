import { Bot, BookOpen, FlaskConical, FolderGit2, GraduationCap, LayoutDashboard, Network, Settings, type LucideIcon } from 'lucide-react'

export interface NavItem {
  to: string
  label: string
  icon: LucideIcon
  keywords?: string
}

export const NAV: NavItem[] = [
  { to: '/', label: 'Overview', icon: LayoutDashboard, keywords: 'home dashboard stats' },
  { to: '/repositories', label: 'Repositories', icon: FolderGit2, keywords: 'repos index sync' },
  { to: '/graph', label: 'Architecture graph', icon: Network, keywords: 'graph dependencies impact services' },
  { to: '/knowledge', label: 'Knowledge', icon: BookOpen, keywords: 'explorer entries memory' },
  { to: '/learning', label: 'Learning center', icon: GraduationCap, keywords: 'review conflicts gaps consolidation' },
  { to: '/agents', label: 'Agents', icon: Bot, keywords: 'mcp claude codex keys' },
  { to: '/playground', label: 'Playground', icon: FlaskConical, keywords: 'task context search test' },
  { to: '/settings', label: 'Settings', icon: Settings, keywords: 'workspace members ai providers credentials audit' },
]
