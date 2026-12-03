import {
  Images,
  LayoutDashboard,
  ListVideo,
  Megaphone,
  Rocket,
  Server,
  Settings,
  Tv,
  type LucideIcon,
} from 'lucide-react'

export interface NavItem {
  to: string
  /** The section name from product-spec §15.1, used in the sidebar, the More sheet and page titles. */
  label: string
  /** Shorter label for the phone tab bar, where a tab is about 72 px wide. */
  shortLabel?: string
  icon: LucideIcon
  description: string
  /** Shown in the phone bottom bar; the rest live behind "More" (product-spec §15.7). */
  phonePrimary: boolean
  /** Shown to platform admins only (api-spec.md §3, §4.7); the API enforces it. */
  platformOnly?: boolean
}

// Order follows product-spec §15.1. Phone-primary items match the phone tasks in §15.7.
export const navItems: NavItem[] = [
  {
    to: '/',
    label: 'Dashboard',
    icon: LayoutDashboard,
    description: 'Device health, alerts and recent deployments.',
    phonePrimary: true,
  },
  {
    to: '/devices',
    label: 'Devices',
    icon: Tv,
    description: 'Screens, their status and what they are playing.',
    phonePrimary: true,
  },
  {
    to: '/media',
    label: 'Media Library',
    shortLabel: 'Media',
    icon: Images,
    description: 'Uploaded images and videos.',
    phonePrimary: true,
  },
  {
    to: '/advertisements',
    label: 'Advertisements',
    icon: Megaphone,
    description: 'Media with playback settings.',
    phonePrimary: false,
  },
  {
    to: '/playlists',
    label: 'Playlists',
    icon: ListVideo,
    description: 'Ordered sequences of advertisements.',
    phonePrimary: false,
  },
  {
    to: '/campaigns',
    label: 'Campaigns',
    icon: Rocket,
    description: 'Playlists deployed to screens.',
    phonePrimary: true,
  },
  {
    to: '/settings',
    label: 'Settings',
    icon: Settings,
    description: 'Organization and members.',
    phonePrimary: false,
  },
  {
    to: '/system',
    label: 'System',
    icon: Server,
    description: 'Player releases and updates.',
    phonePrimary: false,
    platformOnly: true,
  },
]
