// Dashboard shell: macOS-style sidebar and content area. The sidebar
// has grouped navigation with a grey icon per item, a search field
// that filters the navigation, and the signed-in user and tenant at
// the bottom with a Settings gear and Sign out. No red / yellow /
// green dots anywhere — they looked like window controls but did
// nothing in a web app. App Studio links out to the real builder
// at /studio.
import { useEffect, useMemo, useState } from 'react'
import { getMe, getMyPermissions, logout, type EffectivePermissions, type Me } from '../api'
import { Icon, SearchField } from '../components/mac'
import Overview from './dashboard/Overview'
import Tenants from './dashboard/Tenants'
import Users from './dashboard/Users'
import Objects from './dashboard/Objects'
import Company from './dashboard/Company'
import Store from './dashboard/Store'
import Switcher from './dashboard/Switcher'
import Credentials from './dashboard/Credentials'
import StudioPage from './dashboard/StudioPage'
import { NAV, type Section } from './dashboard/sections'

export default function Dashboard({ onLogout }: { onLogout: () => void }) {
  const [section, setSection] = useState<Section>('overview')
  const [me, setMe] = useState<Me | null>(null)
  const [perms, setPerms] = useState<EffectivePermissions | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [navQuery, setNavQuery] = useState('')

  useEffect(() => {
    getMe()
      .then(setMe)
      .catch((e: unknown) => setLoadError(e instanceof Error ? e.message : 'Could not load your account.'))
    getMyPermissions()
      .then(setPerms)
      .catch(() => setPerms(null))
  }, [])

  async function signOut() {
    await logout()
    onLogout()
  }

  const groups = useMemo(() => {
    const q = navQuery.trim().toLowerCase()
    const items = q ? NAV.filter((n) => n.label.toLowerCase().includes(q)) : NAV
    const out: { group: string; items: typeof NAV }[] = []
    for (const item of items) {
      const g = out.find((x) => x.group === item.group)
      if (g) g.items.push(item)
      else out.push({ group: item.group, items: [item] })
    }
    return out
  }, [navQuery])

  return (
    <div className="shell">
      <aside className="sidebar">
        <div className="side-brand">
          <span className="brand-mark"><Icon name="logo" size={20} /></span>
          <strong>MuseEngine</strong>
        </div>
        <div className="side-search">
          <SearchField value={navQuery} onChange={setNavQuery} placeholder="Search" />
        </div>
        <nav className="side-nav">
          {groups.length === 0 && <p className="muted small side-empty">No page matches “{navQuery.trim()}”.</p>}
          {groups.map((g) => (
            <div key={g.group} className="side-group">
              <p className="side-group-label">{g.group}</p>
              {g.items.map((item) =>
                item.href ? (
                  <a key={item.id} className="side-item" href={item.href}>
                    <span className="side-item-label"><Icon name={item.icon} size={15} />{item.label}</span>
                    <Icon name="launch" size={12} />
                  </a>
                ) : (
                  <button
                    key={item.id}
                    className={section === item.id ? 'side-item active' : 'side-item'}
                    onClick={() => setSection(item.id)}
                  >
                    <span className="side-item-label"><Icon name={item.icon} size={15} />{item.label}</span>
                  </button>
                ),
              )}
            </div>
          ))}
        </nav>
        <div className="side-footer">
          <div className="side-user">
            <span className="side-user-icon"><Icon name="users" size={16} /></span>
            <span className="side-user-text">
              <strong>{perms?.system.includes('superadmin') ? 'Platform superadmin' : 'Signed in'}</strong>
              <span className="muted small">{me ? `Tenant ${me.tenantId.slice(0, 8)}…` : '—'}</span>
            </span>
            <button type="button" className="icon-btn" aria-label="Company Setting" title="Company Setting"
              onClick={() => setSection('company')}>
              <Icon name="gear" size={15} />
            </button>
          </div>
          <button className="btn btn-ghost btn-sm side-signout" onClick={signOut}>Sign out</button>
        </div>
      </aside>

      <main className="content">
        {loadError && <p className="error">{loadError}</p>}
        {section === 'overview' && <Overview me={me} go={setSection} />}
        {section === 'tenants' && <Tenants me={me} />}
        {section === 'users' && <Users />}
        {section === 'objects' && <Objects />}
        {section === 'company' && <Company />}
        {section === 'store' && <Store />}
        {section === 'switcher' && <Switcher />}
        {section === 'credentials' && <Credentials />}
        {section === 'studio' && <StudioPage />}
      </main>
    </div>
  )
}
