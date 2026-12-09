// Dashboard sections: one entry per page, with its macOS sidebar icon.
// The App Studio entry links out to the real builder at /studio — it
// is not a "Coming soon" card.
import type { IconName } from '../../components/mac'

export type Section =
  | 'overview'
  | 'tenants'
  | 'users'
  | 'objects'
  | 'company'
  | 'store'
  | 'switcher'
  | 'credentials'
  | 'studio'

export const NAV: { id: Section; label: string; group: string; icon: IconName; href?: string }[] = [
  { id: 'overview', label: 'Dashboard', group: 'Platform', icon: 'grid' },
  { id: 'tenants', label: 'Tenants', group: 'Platform', icon: 'building' },
  { id: 'users', label: 'Users & Permissions', group: 'Platform', icon: 'users' },
  { id: 'objects', label: 'Object Manager', group: 'Build', icon: 'table' },
  { id: 'company', label: 'Company Setting', group: 'Build', icon: 'gear' },
  { id: 'store', label: 'App Store', group: 'Build', icon: 'bag' },
  { id: 'switcher', label: 'App Switcher', group: 'Build', icon: 'apps' },
  { id: 'credentials', label: 'Named Credentials', group: 'Build', icon: 'key' },
  { id: 'studio', label: 'App Studio', group: 'Build', icon: 'window', href: '/studio' },
]
