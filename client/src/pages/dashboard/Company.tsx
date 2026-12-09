// Company Setting — @tenant as a proper Settings page. Values are
// saved with PUT /api/company-setting/ (keyed by field API name:
// name, tax_number, plus any custom field). The tenant object can
// never be deleted, and tenant_id can never be changed. Custom
// fields are added through the Object Manager on the tenant object.
import { useCallback, useEffect, useState } from 'react'
import {
  FIELD_TYPES,
  createField,
  getCompanySetting,
  updateCompanySetting,
  type CompanySetting,
  type TenantFieldInfo,
} from '../../api'
import { Badge, EmptyState, Icon, Notice, PageHeader, Sheet, Toggle } from '../../components/mac'

const BUILT_IN = new Set(['name', 'tenant_id', 'tax_number'])

export default function Company() {
  const [setting, setSetting] = useState<CompanySetting | null>(null)
  const [values, setValues] = useState<Record<string, string>>({})
  const [loading, setLoading] = useState(true)
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [busy, setBusy] = useState(false)
  const [showAddField, setShowAddField] = useState(false)

  const refresh = useCallback(async () => {
    setLoading(true)
    try {
      const s = await getCompanySetting()
      setSetting(s)
      const v: Record<string, string> = {}
      for (const f of s.fields) {
        const raw = s.values[f.apiName]
        v[f.apiName] = raw == null ? '' : String(raw)
      }
      setValues(v)
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load Company Setting.')
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  async function save(e: React.FormEvent) {
    e.preventDefault()
    if (!setting) return
    setBusy(true)
    setNotice('')
    try {
      const body: Record<string, unknown> = {}
      for (const f of setting.fields) {
        if (f.apiName === 'tenant_id') continue
        body[f.apiName] = values[f.apiName] ?? ''
      }
      const updated = await updateCompanySetting(body)
      setSetting(updated)
      setNoticeKind('ok')
      setNotice('Company Setting saved.')
    } catch (err) {
      setNoticeKind('error')
      setNotice(err instanceof Error ? err.message : 'Save did not work.')
    } finally {
      setBusy(false)
    }
  }

  if (loading) return <div><PageHeader title="Company Setting" /><p className="muted">Loading…</p></div>
  if (!setting) {
    return (
      <div>
        <PageHeader title="Company Setting" />
        <Notice kind={noticeKind} text={notice} />
        <div className="card"><EmptyState icon="gear" title="Company Setting could not be loaded" text="Check the API is running and try again." /></div>
      </div>
    )
  }

  const customFields: TenantFieldInfo[] = setting.fields.filter((f) => !BUILT_IN.has(f.apiName))

  return (
    <div>
      <PageHeader title="Company Setting"
        subtitle="Your company details live as the @tenant object. Call any field in App Studio as @tenant.fieldname."
        actions={<button type="submit" form="company-form" className="btn btn-primary btn-sm" disabled={busy}>Save</button>} />
      <Notice kind={noticeKind} text={notice} onDismiss={() => setNotice('')} />

      <form id="company-form" onSubmit={save}>
        <div className="card settings-card">
          <div className="settings-head"><Icon name="gear" size={18} /><h2>Company</h2></div>
          <label>Company name
            <input value={values.name ?? ''} onChange={(e) => setValues((v) => ({ ...v, name: e.target.value }))} placeholder="Meta Technologies" />
          </label>
          <p className="hint">Called in App Studio as <code>@tenant.name</code>.</p>
          <label>Tax number
            <input value={values.tax_number ?? ''} onChange={(e) => setValues((v) => ({ ...v, tax_number: e.target.value }))} placeholder="GB 123 4567 89" />
          </label>
          <p className="hint">Called in App Studio as <code>@tenant.tax_number</code>.</p>
          <label>Tenant ID
            <input value={values.tenant_id ?? setting.tenantId} readOnly disabled />
          </label>
          <p className="hint">Set by the platform. It can never be changed.</p>
        </div>

        {customFields.length > 0 && (
          <div className="card settings-card">
            <div className="settings-head"><Icon name="doc" size={18} /><h2>Custom fields</h2></div>
            {customFields.map((f) => (
              <label key={f.id}>{f.label} <span className="muted small">(@tenant.{f.apiName})</span>
                <input
                  type={f.secret ? 'password' : 'text'}
                  value={values[f.apiName] ?? ''}
                  onChange={(e) => setValues((v) => ({ ...v, [f.apiName]: e.target.value }))}
                  placeholder={f.label}
                  autoComplete="off"
                />
              </label>
            ))}
          </div>
        )}

        <div className="row">
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Saving…' : 'Save changes'}</button>
        </div>
      </form>

      <div className="card">
        <div className="card-head">
          <h2>Fields on @tenant</h2>
          <button className="btn btn-sm" onClick={() => setShowAddField(true)}><Icon name="plus" size={13} /> Add field</button>
        </div>
        <table className="mac-table plain">
          <thead><tr><th>Field</th><th>API name</th><th>Use in App Studio</th><th>Type</th><th>Flags</th></tr></thead>
          <tbody>
            {setting.fields.map((f) => (
              <tr key={f.id}>
                <td><strong>{f.label}</strong></td>
                <td><code>{f.apiName}</code></td>
                <td><code>@tenant.{f.apiName}</code></td>
                <td>{f.type}</td>
                <td>
                  {f.required && <Badge>Required</Badge>}
                  {f.secret && <Badge tone="amber">Secret</Badge>}
                  {!f.required && !f.secret && <span className="muted">—</span>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        <p className="hint">The tenant object can never be deleted. Rename and delete of its fields work from Object Manager, with the same unsafe-delete lock.</p>
      </div>

      {showAddField && (
        <AddTenantFieldSheet onClose={() => setShowAddField(false)} onCreated={async () => { setShowAddField(false); await refresh() }} />
      )}
    </div>
  )
}

function AddTenantFieldSheet({ onClose, onCreated }: { onClose: () => void; onCreated: () => Promise<void> }) {
  const [label, setLabel] = useState('')
  const [type, setType] = useState('text')
  const [required, setRequired] = useState(false)
  const [secret, setSecret] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      await createField('tenant', { label: label.trim(), type, required, unique: false, indexed: false, secret })
      await onCreated()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not add the field.')
    } finally { setBusy(false) }
  }
  return (
    <Sheet title="Add a field to @tenant" subtitle="Use it in App Studio as @tenant.newfield." onClose={onClose}>
      <form onSubmit={submit}>
        <label>Field label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Logo URL" required autoFocus /></label>
        <label>Type
          <select value={type} onChange={(e) => setType(e.target.value)}>
            {FIELD_TYPES.map((t) => <option key={t} value={t}>{t}</option>)}
          </select>
        </label>
        <div className="toggle-rows">
          <div><span>Required</span><Toggle checked={required} onChange={setRequired} label="Required" /></div>
          <div><span>Secret</span><Toggle checked={secret} onChange={setSecret} label="Secret" /></div>
        </div>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Adding…' : 'Add field'}</button>
        </div>
      </form>
    </Sheet>
  )
}
