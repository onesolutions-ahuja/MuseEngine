// Dashboard / Overview: real numbers only. Every count comes from a
// real list call; a call that fails shows "—" instead of a made-up
// number. The search box jumps to a page.
import { useEffect, useMemo, useState } from 'react'
import {
  getCompanySetting,
  getHealth,
  getMyPermissions,
  listCredentials,
  listObjects,
  listPackages,
  listSwitcherApps,
  type EffectivePermissions,
  type Me,
} from '../../api'
import { Badge, Icon, PageHeader, SearchField, type IconName } from '../../components/mac'
import { NAV, type Section } from './sections'

export default function Overview({ me, go }: { me: Me | null; go: (s: Section) => void }) {
  const [health, setHealth] = useState<string | null>(null)
  const [perms, setPerms] = useState<EffectivePermissions | null>(null)
  const [company, setCompany] = useState<string | null>(null)
  const [counts, setCounts] = useState<{ objects: number | null; apps: number | null; packages: number | null; credentials: number | null }>({
    objects: null, apps: null, packages: null, credentials: null,
  })
  const [query, setQuery] = useState('')

  useEffect(() => {
    getHealth().then((h) => setHealth(h.status)).catch(() => setHealth(null))
    getMyPermissions().then(setPerms).catch(() => setPerms(null))
    getCompanySetting().then((c) => setCompany(c.name)).catch(() => setCompany(null))
    Promise.allSettled([listObjects(), listSwitcherApps(), listPackages(), listCredentials()]).then(([o, a, p, c]) => {
      setCounts({
        objects: o.status === 'fulfilled' ? o.value.length : null,
        apps: a.status === 'fulfilled' ? a.value.length : null,
        packages: p.status === 'fulfilled' ? p.value.length : null,
        credentials: c.status === 'fulfilled' ? c.value.length : null,
      })
    })
  }, [])

  const matches = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!q) return []
    return NAV.filter((n) => n.label.toLowerCase().includes(q))
  }, [query])

  const stats: { label: string; value: string; icon: IconName; go?: Section }[] = [
    { label: 'Platform API', value: health ? `Up (${health})` : 'Not reachable', icon: 'check' },
    { label: 'Company', value: company ?? (me ? `Tenant ${me.tenantId.slice(0, 8)}…` : '—'), icon: 'building', go: 'company' },
    { label: 'Objects', value: counts.objects == null ? '—' : String(counts.objects), icon: 'table', go: 'objects' },
    { label: 'Published apps', value: counts.apps == null ? '—' : String(counts.apps), icon: 'apps', go: 'switcher' },
    { label: 'App Store packages', value: counts.packages == null ? '—' : String(counts.packages), icon: 'bag', go: 'store' },
    { label: 'Named credentials', value: counts.credentials == null ? '—' : String(counts.credentials), icon: 'key', go: 'credentials' },
  ]

  return (
    <div>
      <PageHeader
        title="Dashboard"
        subtitle="Welcome back. This is your tenant — nothing here can see another tenant's data."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search pages" />}
      />
      {query.trim() && (
        <div className="card search-results">
          {matches.length === 0 && <p className="muted small">No page matches “{query.trim()}”.</p>}
          {matches.map((m) => (
            <button key={m.id} type="button" className="search-result" onClick={() => { setQuery(''); go(m.id) }}>
              <Icon name={m.icon} size={15} />
              <span>{m.label}</span>
              <span className="muted small">{m.group}</span>
            </button>
          ))}
        </div>
      )}

      <div className="stat-grid">
        {stats.map((s) => (
          <button key={s.label} type="button" className="card stat" onClick={s.go ? () => go(s.go as Section) : undefined}>
            <span className="stat-icon"><Icon name={s.icon} size={16} /></span>
            <span className="stat-label">{s.label}</span>
            <strong className="stat-value">{s.value}</strong>
          </button>
        ))}
      </div>

      <div className="two-col">
        <div className="card">
          <h2>Your permissions</h2>
          {perms ? (
            <>
              <p className="small">
                {perms.system.length ? `${perms.system.length} system permissions` : 'No system permissions'} ·{' '}
                {Object.keys(perms.objects).length} objects you can read.
              </p>
              <div className="chip-row">
                {perms.system.map((p) => <Badge key={p} tone="blue">{p}</Badge>)}
                {perms.system.length === 0 && <span className="muted small">None granted yet — ask an admin.</span>}
              </div>
            </>
          ) : (
            <p className="muted small">Permissions could not be loaded.</p>
          )}
          <div className="row">
            <button className="btn btn-primary btn-sm" onClick={() => go('users')}>Open Users &amp; Permissions</button>
          </div>
        </div>

        <div className="card">
          <h2>Go to</h2>
          <div className="quick-links">
            <button type="button" onClick={() => go('objects')}><Icon name="table" size={15} /> Object Manager <span className="muted">Objects, fields, records</span></button>
            <button type="button" onClick={() => go('store')}><Icon name="bag" size={15} /> App Store <span className="muted">Install apps, publish global</span></button>
            <button type="button" onClick={() => go('switcher')}><Icon name="apps" size={15} /> App Switcher <span className="muted">Open a published app</span></button>
            <button type="button" onClick={() => go('credentials')}><Icon name="key" size={15} /> Named Credentials <span className="muted">Safe connections</span></button>
          </div>
        </div>
      </div>
    </div>
  )
}
