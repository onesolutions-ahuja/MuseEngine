// App Switcher — a real list of published apps, not one empty
// dropdown. Click an app to launch it at its own URL. The landing
// app is picked from the same real list.
import { useCallback, useEffect, useState } from 'react'
import { listSwitcherApps, type SwitcherApp } from '../../api'
import { Badge, EmptyState, Icon, LandingAppPicker, Notice, PageHeader, SearchField } from '../../components/mac'

export default function Switcher() {
  const [apps, setApps] = useState<SwitcherApp[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [query, setQuery] = useState('')

  const refresh = useCallback(async () => {
    setLoading(true)
    try {
      setApps(await listSwitcherApps())
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not load your apps.')
    } finally { setLoading(false) }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  const filtered = apps.filter((a) =>
    [a.label, a.slug, a.description ?? '', a.source].join(' ').toLowerCase().includes(query.trim().toLowerCase()))

  function launch(app: SwitcherApp) {
    window.location.assign(app.url)
  }

  return (
    <div>
      <PageHeader title="App Switcher"
        subtitle="Your published apps. Click one to open it — if it is your landing app, login takes you straight there instead of the setup page."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search apps" />} />
      <Notice kind={error ? 'error' : ''} text={error} onDismiss={() => setError('')} />

      <div className="card table-card">
        {loading ? (
          <p className="muted small">Loading apps…</p>
        ) : filtered.length === 0 ? (
          <EmptyState icon="apps" title={apps.length === 0 ? 'No published apps yet' : 'No apps match your search'}
            text={apps.length === 0 ? 'Publish an app from App Studio, or install one from the App Store.' : undefined} />
        ) : (
          <table className="mac-table">
            <thead><tr><th>App</th><th>Source</th><th>Landing page</th><th aria-label="Actions" /></tr></thead>
            <tbody>
              {filtered.map((a) => (
                <tr key={a.id}>
                  <td>
                    <button type="button" className="link" onClick={() => launch(a)}><strong>{a.label}</strong></button>
                    <span className="cell-sub">{a.description || a.slug}</span>
                    {a.isLandingApp && <Badge tone="blue">Landing app</Badge>}
                  </td>
                  <td>{a.source}</td>
                  <td>{a.landingPage ?? '—'}</td>
                  <td className="row-actions">
                    <button className="btn btn-primary btn-sm" onClick={() => launch(a)}>
                      Open <Icon name="launch" size={12} />
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      <div className="card">
        <h2>Landing app</h2>
        <p className="small muted">If you set a landing app, login takes you straight there instead of the setup page.</p>
        <LandingAppPicker onSaved={() => void refresh()} />
      </div>
    </div>
  )
}
