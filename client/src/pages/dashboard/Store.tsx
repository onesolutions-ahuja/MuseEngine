// App Store — real packages and real tenant apps. Install does an
// upsert and never deletes anything; the result sheet shows exactly
// what was upserted. Publish Global lists one of your own App Studio
// apps: pick the app, pick the version, and its saved design is the
// package definition. Version 0 is protected and can never be deleted.
import { useCallback, useEffect, useState } from 'react'
import {
  getPackage,
  getStudioVersion,
  installPackage,
  listAppVersions,
  listPackages,
  listStudioApps,
  listStudioVersions,
  listTenantApps,
  publishPackage,
  unlistPackage,
  deleteAppVersion,
  type StoreAppVersion,
  type StorePackage,
  type StudioApp,
  type StudioVersion,
  type TenantApp,
} from '../../api'
import { Badge, EmptyState, Icon, Notice, PageHeader, RowMenu, SearchField, Sheet, fmtDate, tokenLifetime } from '../../components/mac'

export default function Store() {
  const [packages, setPackages] = useState<StorePackage[]>([])
  const [apps, setApps] = useState<TenantApp[]>([])
  const [loading, setLoading] = useState(true)
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [query, setQuery] = useState('')
  const [installFor, setInstallFor] = useState<StorePackage | null>(null)
  const [detailFor, setDetailFor] = useState<StorePackage | null>(null)
  const [versionsFor, setVersionsFor] = useState<TenantApp | null>(null)
  const [showPublish, setShowPublish] = useState(false)
  const [installResult, setInstallResult] = useState<{ label: string; installedVersionNo: number; isNewApp: boolean; objectsUpserted: number; fieldsUpserted: number; recordsUpserted: number; recordsUpdated: number } | null>(null)

  const refresh = useCallback(async () => {
    setLoading(true)
    try {
      const [p, a] = await Promise.all([listPackages(), listTenantApps()])
      setPackages(p)
      setApps(a)
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load the App Store.')
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  const filtered = packages.filter((p) =>
    [p.label, p.name, p.publisherName ?? '', p.description].join(' ').toLowerCase().includes(query.trim().toLowerCase()))

  async function doInstall(pkg: StorePackage) {
    try {
      const r = await installPackage(pkg.id)
      setInstallFor(null)
      setInstallResult({ label: pkg.label, ...r })
      await refresh()
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Install did not work.')
      setInstallFor(null)
    }
  }

  async function doUnlist(pkg: StorePackage) {
    try {
      await unlistPackage(pkg.id)
      setNoticeKind('ok')
      setNotice(`${pkg.label} is unlisted.`)
      await refresh()
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Unlist did not work.')
    }
  }

  if (loading) return <div><PageHeader title="App Store" /><p className="muted">Loading…</p></div>

  return (
    <div>
      <PageHeader title="App Store"
        subtitle="Publish Global lists your app for other tenants. Installing does an upsert of the data it needs and never deletes anything."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search the store" />}
        actions={<button className="btn btn-primary btn-sm" onClick={() => setShowPublish(true)}><Icon name="plus" size={14} /> Publish Global</button>} />
      <Notice kind={noticeKind} text={notice} onDismiss={() => setNotice('')} />

      {installResult && (
        <div className="card created-note">
          <h2>Installed — {installResult.label}</h2>
          <p className="small">
            {installResult.isNewApp ? 'New app installed' : 'Existing app updated'} · version {installResult.installedVersionNo} ·{' '}
            {installResult.objectsUpserted} objects, {installResult.fieldsUpserted} fields,{' '}
            {installResult.recordsUpserted} records added, {installResult.recordsUpdated} updated. Nothing was deleted.
          </p>
          <button className="btn btn-sm" onClick={() => setInstallResult(null)}>Done</button>
        </div>
      )}

      <div className="card table-card">
        <div className="card-head"><h2>Store packages</h2><span className="muted small">{filtered.length} package{filtered.length === 1 ? '' : 's'}</span></div>
        {filtered.length === 0 ? (
          <EmptyState icon="bag" title={packages.length === 0 ? 'No packages in the store yet' : 'No packages match your search'}
            text={packages.length === 0 ? 'Publish one of your App Studio apps globally to list it here.' : undefined}
            action={packages.length === 0 ? <button className="btn btn-primary btn-sm" onClick={() => setShowPublish(true)}>Publish Global</button> : undefined} />
        ) : (
          <table className="mac-table">
            <thead><tr><th>App</th><th>Publisher</th><th>Listed</th><th>Published</th><th aria-label="Actions" /></tr></thead>
            <tbody>
              {filtered.map((p) => (
                <tr key={p.id}>
                  <td>
                    <button type="button" className="link" onClick={() => setDetailFor(p)}><strong>{p.label}</strong></button>
                    <span className="cell-sub">{p.description || p.name}</span>
                  </td>
                  <td>{p.publisherName ?? '—'}</td>
                  <td>{p.isListed ? <Badge tone="green">Listed</Badge> : <Badge>Unlisted</Badge>}</td>
                  <td>{fmtDate(p.createdAt)}</td>
                  <td className="row-actions">
                    <RowMenu items={[
                      { label: 'Details & versions', icon: 'doc', onClick: () => setDetailFor(p) },
                      { label: 'Install', icon: 'plus', onClick: () => setInstallFor(p) },
                      ...(p.isListed ? [{ label: 'Unlist', icon: 'x' as const, onClick: () => void doUnlist(p) }] : []),
                    ]} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      <div className="card table-card">
        <div className="card-head"><h2>My apps</h2><span className="muted small">Installed in this tenant</span></div>
        {apps.length === 0 ? (
          <EmptyState icon="apps" title="No apps installed yet" text="Install a package from the store above." />
        ) : (
          <table className="mac-table">
            <thead><tr><th>App</th><th>Source version</th><th>Live</th><th>Landing page</th><th>Token lifetime</th><th aria-label="Actions" /></tr></thead>
            <tbody>
              {apps.map((a) => (
                <tr key={a.id}>
                  <td><strong>{a.label}</strong><span className="cell-sub">{a.name}</span></td>
                  <td>{a.sourcePackageVersion != null ? `v${a.sourcePackageVersion}` : '—'}</td>
                  <td>{a.isLive ? <Badge tone="green">Live</Badge> : <Badge>Not live</Badge>}</td>
                  <td>{a.landingPage ?? '—'}</td>
                  <td>{tokenLifetime(a.tokenLifetimeSeconds)}</td>
                  <td className="row-actions">
                    <RowMenu items={[
                      { label: 'Versions', icon: 'doc', onClick: () => setVersionsFor(a) },
                    ]} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        <p className="hint">Edited versions run 1 to 10 — when version 11 is saved, version 1 is deleted. Version 0 is protected and never deleted.</p>
      </div>

      {installFor && (
        <Sheet title={`Install ${installFor.label}?`} subtitle="Install upserts the data the app needs and never deletes anything." onClose={() => setInstallFor(null)}>
          <p className="small">Publisher: {installFor.publisherName ?? '—'}</p>
          <div className="row sheet-actions">
            <button className="btn" onClick={() => setInstallFor(null)}>Cancel</button>
            <button className="btn btn-primary" onClick={() => void doInstall(installFor)}>Install</button>
          </div>
        </Sheet>
      )}
      {detailFor && <PackageDetailSheet pkg={detailFor} onClose={() => setDetailFor(null)} onInstall={() => { setDetailFor(null); setInstallFor(detailFor) }} />}
      {versionsFor && <AppVersionsSheet app={versionsFor} onClose={() => setVersionsFor(null)} />}
      {showPublish && <PublishSheet onClose={() => setShowPublish(false)} onPublished={async () => { setShowPublish(false); await refresh() }} />}
    </div>
  )
}

function PackageDetailSheet({ pkg, onClose, onInstall }: { pkg: StorePackage; onClose: () => void; onInstall: () => void }) {
  const [versions, setVersions] = useState<StoreAppVersion[]>([])
  const [loading, setLoading] = useState(true)
  useEffect(() => {
    getPackage(pkg.id).then((d) => setVersions(d.versions)).catch(() => setVersions([])).finally(() => setLoading(false))
  }, [pkg.id])
  return (
    <Sheet title={pkg.label} subtitle={pkg.description || pkg.name} onClose={onClose}>
      <dl className="detail-list">
        <div><dt>Publisher</dt><dd>{pkg.publisherName ?? '—'}</dd></div>
        <div><dt>Listed</dt><dd>{pkg.isListed ? 'Yes' : 'No'}</dd></div>
        <div><dt>Published</dt><dd>{fmtDate(pkg.createdAt)}</dd></div>
      </dl>
      <h3>Versions</h3>
      {loading ? <p className="muted small">Loading…</p> : versions.length === 0 ? (
        <p className="muted small">No versions yet.</p>
      ) : (
        <table className="mac-table plain">
          <thead><tr><th>Version</th><th>Created</th></tr></thead>
          <tbody>
            {versions.map((v) => (
              <tr key={v.id}><td><strong>v{v.versionNo}</strong> {v.isProtected && <Badge tone="blue">Protected</Badge>}</td><td>{fmtDate(v.createdAt)}</td></tr>
            ))}
          </tbody>
        </table>
      )}
      <div className="row sheet-actions">
        <button className="btn" onClick={onClose}>Close</button>
        <button className="btn btn-primary" onClick={onInstall}>Install</button>
      </div>
    </Sheet>
  )
}

function AppVersionsSheet({ app, onClose }: { app: TenantApp; onClose: () => void }) {
  const [versions, setVersions] = useState<StoreAppVersion[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const load = useCallback(async () => {
    setLoading(true)
    try {
      setVersions(await listAppVersions(app.id))
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not load versions.')
    } finally { setLoading(false) }
  }, [app.id])
  useEffect(() => { void load() }, [load])
  return (
    <Sheet title={`Versions — ${app.label}`} subtitle="Version 0 is protected and never deleted. Edited versions run 1 to 10." onClose={onClose} wide>
      {error && <p className="error small">{error}</p>}
      {loading ? <p className="muted small">Loading…</p> : versions.length === 0 ? (
        <EmptyState icon="doc" title="No versions yet" />
      ) : (
        <table className="mac-table plain">
          <thead><tr><th>Version</th><th>Created</th><th aria-label="Actions" /></tr></thead>
          <tbody>
            {versions.map((v) => (
              <tr key={v.id}>
                <td><strong>v{v.versionNo}</strong> {v.isProtected && <Badge tone="blue">Protected</Badge>}</td>
                <td>{fmtDate(v.createdAt)}</td>
                <td className="row-actions">
                  {!v.isProtected && (
                    <button className="btn btn-danger btn-sm" onClick={async () => {
                      try {
                        await deleteAppVersion(app.id, v.versionNo)
                        await load()
                      } catch (e) {
                        setError(e instanceof Error ? e.message : 'Delete did not work.')
                      }
                    }}>Delete</button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <div className="row sheet-actions"><button className="btn" onClick={onClose}>Close</button></div>
    </Sheet>
  )
}

function PublishSheet({ onClose, onPublished }: { onClose: () => void; onPublished: () => void }) {
  const [apps, setApps] = useState<StudioApp[]>([])
  const [appId, setAppId] = useState('')
  const [versions, setVersions] = useState<StudioVersion[]>([])
  const [versionNo, setVersionNo] = useState('')
  const [label, setLabel] = useState('')
  const [description, setDescription] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    listStudioApps().then(setApps).catch(() => setApps([]))
  }, [])

  useEffect(() => {
    if (!appId) { setVersions([]); setVersionNo(''); return }
    listStudioVersions(appId).then((v) => {
      setVersions(v)
      const latest = [...v].sort((a, b) => b.version - a.version)[0]
      setVersionNo(latest ? String(latest.version) : '')
    }).catch(() => setVersions([]))
    const app = apps.find((a) => a.id === appId)
    if (app) {
      setLabel(app.label || app.name)
      setDescription('')
    }
  }, [appId, apps])

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    const app = apps.find((a) => a.id === appId)
    if (!app || !versionNo) return
    setBusy(true); setError('')
    try {
      const version = await getStudioVersion(appId, Number(versionNo))
      await publishPackage(app.name, label.trim() || app.label, description.trim(), version.design)
      onPublished()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Publish did not work.')
    } finally { setBusy(false) }
  }

  return (
    <Sheet title="Publish Global" subtitle="List one of your App Studio apps on the store for other tenants to install." onClose={onClose}>
      <form onSubmit={submit}>
        <label>App
          <select value={appId} onChange={(e) => setAppId(e.target.value)} required>
            <option value="">Choose an app…</option>
            {apps.map((a) => <option key={a.id} value={a.id}>{a.label || a.name}</option>)}
          </select>
        </label>
        {apps.length === 0 && <p className="hint">No App Studio apps yet — build one in App Studio first.</p>}
        <label>Version
          <select value={versionNo} onChange={(e) => setVersionNo(e.target.value)} required disabled={!appId}>
            <option value="">Choose a version…</option>
            {versions.map((v) => <option key={v.id} value={v.version}>v{v.version}{v.isProtected ? ' (protected)' : ''} — {v.status}</option>)}
          </select>
        </label>
        <label>Store label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Till App" required /></label>
        <label>Description<input value={description} onChange={(e) => setDescription(e.target.value)} placeholder="What this app does" /></label>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy || !appId || !versionNo}>{busy ? 'Publishing…' : 'Publish Global'}</button>
        </div>
      </form>
    </Sheet>
  )
}
