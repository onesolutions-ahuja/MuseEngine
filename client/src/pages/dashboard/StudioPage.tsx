// App Studio — the dashboard side of Module 3. The builder itself
// lives at /studio (another job is wiring Save / Publish / the code
// editor there); this page only links to it and lists the apps that
// already exist, from GET /api/studio/apps.
import { useEffect, useState } from 'react'
import { listStudioApps, type StudioApp } from '../../api'
import { Badge, EmptyState, Icon, PageHeader, fmtDate } from '../../components/mac'

export default function StudioPage() {
  const [apps, setApps] = useState<StudioApp[]>([])
  const [loading, setLoading] = useState(true)

  useEffect(() => {
    listStudioApps().then(setApps).catch(() => setApps([])).finally(() => setLoading(false))
  }, [])

  return (
    <div>
      <PageHeader title="App Studio"
        subtitle="Drag and drop components, nest them, set X and Y by hand, and double-click a component to write VB6-style code. Save keeps up to 10 versions; Publish turns the design into a real app and blocks broken links."
        actions={<a className="btn btn-primary btn-sm" href="/studio"><Icon name="window" size={14} /> Open App Studio</a>} />
      <div className="card">
        <h2>Your apps</h2>
        {loading ? (
          <p className="muted small">Loading…</p>
        ) : apps.length === 0 ? (
          <EmptyState icon="window" title="No apps yet"
            text="Open App Studio and create your first app."
            action={<a className="btn btn-primary btn-sm" href="/studio">Open App Studio</a>} />
        ) : (
          <table className="mac-table plain">
            <thead><tr><th>App</th><th>Live</th><th>Created</th><th aria-label="Actions" /></tr></thead>
            <tbody>
              {apps.map((a) => (
                <tr key={a.id}>
                  <td><strong>{a.label || a.name}</strong><span className="cell-sub">{a.name}</span></td>
                  <td>{a.isLive ? <Badge tone="green">Live</Badge> : <Badge>Not live</Badge>}</td>
                  <td>{fmtDate(a.createdAt)}</td>
                  <td className="row-actions"><a className="btn btn-sm" href="/studio">Open</a></td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </div>
  )
}
