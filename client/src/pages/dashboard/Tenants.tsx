// Tenants — full CRUD table, wired to the real Superadmin API.
// GET /api/admin/tenants lists tenants (no superadmin email in the
// list, so each row's email comes from GET one tenant). There is no
// rename endpoint, so the Details sheet says so instead of offering
// an edit form that goes nowhere. Only the platform superadmin can
// see this list; anyone else gets a plain explanation, not a fake list.
import { useCallback, useEffect, useState } from 'react'
import {
  ApiError,
  createTenant,
  deleteTenant,
  getTenant,
  listTenants,
  resetTenantSuperadminPassword,
  type Me,
  type Tenant,
} from '../../api'
import { Badge, EmptyState, Icon, Notice, PageHeader, RowMenu, SearchField, Sheet, fmtDate, shortId } from '../../components/mac'

type Row = Tenant & { superadminEmail: string | null }

export default function Tenants({ me }: { me: Me | null }) {
  const [rows, setRows] = useState<Row[]>([])
  const [loading, setLoading] = useState(true)
  const [forbidden, setForbidden] = useState(false)
  const [error, setError] = useState('')
  const [query, setQuery] = useState('')
  const [showNew, setShowNew] = useState(false)
  const [detail, setDetail] = useState<Row | null>(null)
  const [resetFor, setResetFor] = useState<Row | null>(null)
  const [deleteFor, setDeleteFor] = useState<Row | null>(null)
  const [created, setCreated] = useState<{ name: string; superadminEmail: string | null; temporaryPassword: string | null } | null>(null)

  const refresh = useCallback(async () => {
    setLoading(true)
    setError('')
    setForbidden(false)
    try {
      const list = await listTenants()
      // Superadmin email only comes from the detail call.
      const detailed = await Promise.all(list.map(async (t) => {
        try {
          const d = await getTenant(t.id)
          return { ...t, superadminEmail: d.superadminEmail }
        } catch {
          return { ...t, superadminEmail: null }
        }
      }))
      setRows(detailed)
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) setForbidden(true)
      else setError(e instanceof Error ? e.message : 'Could not load tenants.')
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  const filtered = rows.filter((r) => {
    const q = query.trim().toLowerCase()
    if (!q) return true
    return [r.name, r.slug, r.superadminEmail ?? '', r.platformEmail ?? '', r.status, r.plan ?? '']
      .join(' ').toLowerCase().includes(q)
  })

  if (loading) return <div><PageHeader title="Tenants" /><p className="muted">Loading tenants…</p></div>

  if (forbidden) {
    return (
      <div>
        <PageHeader title="Tenants" subtitle="Platform superadmin only. One tenant is one company, kept separate by row-level security." />
        <div className="card">
          <h2>Your tenant</h2>
          <p className="small">Tenant ID: <code>{me?.tenantId ?? '—'}</code></p>
          <p className="muted small">
            Only the platform superadmin can list tenants, create a tenant or reset a tenant
            superadmin&apos;s password. You are signed in as a tenant user, so this list is not
            shown to you.
          </p>
        </div>
      </div>
    )
  }

  return (
    <div>
      <PageHeader
        title="Tenants"
        subtitle="Platform superadmin only. One tenant is one company, kept separate by row-level security."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search tenants" />}
        actions={<button className="btn btn-primary btn-sm" onClick={() => setShowNew(true)}><Icon name="plus" size={14} /> New tenant</button>}
      />
      <Notice kind={error ? 'error' : ''} text={error} onDismiss={() => setError('')} />
      {created && (
        <div className="card created-note">
          <h2>Tenant created — {created.name}</h2>
          <p className="small">Superadmin: <strong>{created.superadminEmail ?? '—'}</strong></p>
          {created.temporaryPassword && (
            <p className="small">Temporary password: <code>{created.temporaryPassword}</code> — it must be changed on first login.</p>
          )}
          <button className="btn btn-sm" onClick={() => setCreated(null)}>Done</button>
        </div>
      )}

      {filtered.length === 0 ? (
        <div className="card">
          <EmptyState icon="building" title={rows.length === 0 ? 'No tenants yet' : 'No tenants match your search'}
            text={rows.length === 0 ? 'Create the first tenant. Its tenant superadmin is created automatically.' : undefined}
            action={rows.length === 0 ? <button className="btn btn-primary btn-sm" onClick={() => setShowNew(true)}>New tenant</button> : undefined} />
        </div>
      ) : (
        <div className="card table-card">
          <table className="mac-table">
            <thead>
              <tr><th>Tenant</th><th>Superadmin</th><th>Platform email</th><th>Plan</th><th>Status</th><th>Created</th><th aria-label="Actions" /></tr>
            </thead>
            <tbody>
              {filtered.map((r) => (
                <tr key={r.id} className={me?.tenantId === r.id ? 'is-you' : undefined}>
                  <td>
                    <button type="button" className="link" onClick={() => setDetail(r)}><strong>{r.name}</strong></button>
                    <span className="cell-sub">@{r.slug}</span>
                    {me?.tenantId === r.id && <Badge tone="blue">Your tenant</Badge>}
                    {r.isPlatform && <Badge>Platform</Badge>}
                  </td>
                  <td>{r.superadminEmail ?? '—'}</td>
                  <td>{r.platformEmail ?? '—'}</td>
                  <td>{r.plan ?? '—'}</td>
                  <td><Badge tone={r.status === 'active' ? 'green' : 'grey'}>{r.status}</Badge></td>
                  <td>{fmtDate(r.createdAt)}</td>
                  <td className="row-actions">
                    <RowMenu items={[
                      { label: 'Details', icon: 'doc', onClick: () => setDetail(r) },
                      { label: 'Reset superadmin password', icon: 'refresh', onClick: () => setResetFor(r) },
                      { label: 'Delete tenant', icon: 'trash', danger: true, onClick: () => setDeleteFor(r) },
                    ]} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <p className="table-foot muted small">{filtered.length} tenant{filtered.length === 1 ? '' : 's'}</p>
        </div>
      )}

      {showNew && <NewTenantSheet onClose={() => setShowNew(false)} onCreated={(c) => { setCreated(c); setShowNew(false); void refresh() }} />}
      {detail && <TenantDetailSheet row={detail} onClose={() => setDetail(null)} />}
      {resetFor && <ResetPasswordSheet row={resetFor} onClose={() => setResetFor(null)} />}
      {deleteFor && (
        <Sheet title={`Delete ${deleteFor.name}?`} subtitle="This soft-deletes the tenant. This cannot be undone from here." onClose={() => setDeleteFor(null)}>
          <p className="small">Tenant ID: <code>{shortId(deleteFor.id)}</code></p>
          <div className="row sheet-actions">
            <button className="btn" onClick={() => setDeleteFor(null)}>Cancel</button>
            <button className="btn btn-danger" onClick={async () => {
              try {
                await deleteTenant(deleteFor.id)
                setDeleteFor(null)
                await refresh()
              } catch (e) {
                setError(e instanceof Error ? e.message : 'Delete did not work.')
                setDeleteFor(null)
              }
            }}>Delete tenant</button>
          </div>
        </Sheet>
      )}
    </div>
  )
}

function NewTenantSheet({ onClose, onCreated }: {
  onClose: () => void
  onCreated: (c: { name: string; superadminEmail: string | null; temporaryPassword: string | null }) => void
}) {
  const [name, setName] = useState('')
  const [plan, setPlan] = useState('')
  const [adminEmail, setAdminEmail] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    setError('')
    try {
      const c = await createTenant(name.trim(), plan || undefined, adminEmail.trim() || undefined)
      onCreated({ name: c.name, superadminEmail: c.superadminEmail, temporaryPassword: c.temporaryPassword })
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not create the tenant.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Sheet title="New tenant" subtitle="Creates the tenant and its tenant superadmin automatically." onClose={onClose}>
      <form onSubmit={submit}>
        <label>Company name<input value={name} onChange={(e) => setName(e.target.value)} placeholder="Meta Technologies" required autoFocus /></label>
        <label>Plan
          <select value={plan} onChange={(e) => setPlan(e.target.value)}>
            <option value="">Standard</option>
            <option value="standard">Standard</option>
            <option value="trial">Trial</option>
            <option value="enterprise">Enterprise</option>
          </select>
        </label>
        <label>Superadmin email (optional)
          <input type="email" value={adminEmail} onChange={(e) => setAdminEmail(e.target.value)} placeholder="admin@company.co.uk" />
        </label>
        <p className="hint">If no email is given, the platform gives the tenant one, e.g. superadmin@meta.</p>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Creating…' : 'Create tenant'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function TenantDetailSheet({ row, onClose }: { row: Row; onClose: () => void }) {
  return (
    <Sheet title={row.name} subtitle={`@${row.slug}`} onClose={onClose}>
      <dl className="detail-list">
        <div><dt>Tenant ID</dt><dd><code>{row.id}</code></dd></div>
        <div><dt>Superadmin</dt><dd>{row.superadminEmail ?? '—'}</dd></div>
        <div><dt>Platform email</dt><dd>{row.platformEmail ?? '—'}</dd></div>
        <div><dt>Plan</dt><dd>{row.plan ?? '—'}</dd></div>
        <div><dt>Status</dt><dd>{row.status}</dd></div>
        <div><dt>Created</dt><dd>{fmtDate(row.createdAt)}</dd></div>
      </dl>
      <p className="hint">Tenant name and plan cannot be changed yet — the API has no edit endpoint for tenants.</p>
      <div className="row sheet-actions">
        <button className="btn" onClick={onClose}>Close</button>
      </div>
    </Sheet>
  )
}

function ResetPasswordSheet({ row, onClose }: { row: Row; onClose: () => void }) {
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [result, setResult] = useState<{ email: string; temporaryPassword: string | null } | null>(null)

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    setError('')
    try {
      const r = await resetTenantSuperadminPassword(row.id, password || undefined)
      setResult({ email: r.email, temporaryPassword: r.temporaryPassword })
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Reset did not work.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Sheet title="Reset superadmin password" subtitle={`${row.name} — ${row.superadminEmail ?? 'superadmin'}`} onClose={onClose}>
      {result ? (
        <>
          <p className="small">Password reset for <strong>{result.email}</strong>.</p>
          {result.temporaryPassword && (
            <p className="small">Temporary password: <code>{result.temporaryPassword}</code> — it must be changed on first login.</p>
          )}
          <div className="row sheet-actions"><button className="btn btn-primary" onClick={onClose}>Done</button></div>
        </>
      ) : (
        <form onSubmit={submit}>
          <label>New password (leave empty and the platform makes a temporary one)
            <input type="password" value={password} onChange={(e) => setPassword(e.target.value)} autoComplete="new-password" />
          </label>
          {error && <p className="error small">{error}</p>}
          <div className="row sheet-actions">
            <button type="button" className="btn" onClick={onClose}>Cancel</button>
            <button className="btn btn-primary" disabled={busy}>{busy ? 'Resetting…' : 'Reset password'}</button>
          </div>
        </form>
      )}
    </Sheet>
  )
}
