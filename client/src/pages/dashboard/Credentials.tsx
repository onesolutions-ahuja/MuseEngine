// Named Credentials — a real table, wired to /api/named-credentials.
// Secret VALUES are never returned by the API and never shown: the
// detail sheet lists secret names with masked values only. OAuth
// settings, scopes and the API key header are edited in the sheet.
// "Used by" comes from the real usage endpoint; there is no
// last-used timestamp in the API, so none is shown.
import { useCallback, useEffect, useState } from 'react'
import {
  CREDENTIAL_AUTH_TYPES,
  createCredential,
  deleteCredential,
  deleteCredentialSecret,
  getCredentialUsage,
  listCredentialSecrets,
  listCredentials,
  setCredentialSecret,
  updateCredential,
  type CredentialSecret,
  type CredentialUsage,
  type NamedCredential,
} from '../../api'
import { Badge, EmptyState, Icon, Notice, PageHeader, RowMenu, SearchField, Sheet, fmtDate } from '../../components/mac'

const AUTH_LABELS: Record<string, string> = {
  oauth2_authorization_code: 'OAuth2 — authorisation code',
  oauth2_client_credentials: 'OAuth2 — client credentials',
  api_key: 'API key',
  basic: 'Basic auth',
  bearer: 'Bearer token',
}

export default function Credentials() {
  const [rows, setRows] = useState<NamedCredential[]>([])
  const [loading, setLoading] = useState(true)
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [query, setQuery] = useState('')
  const [showNew, setShowNew] = useState(false)
  const [detail, setDetail] = useState<NamedCredential | null>(null)
  const [edit, setEdit] = useState<NamedCredential | null>(null)
  const [deleteFor, setDeleteFor] = useState<NamedCredential | null>(null)

  const refresh = useCallback(async () => {
    setLoading(true)
    try {
      setRows(await listCredentials())
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load Named Credentials.')
    } finally { setLoading(false) }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  const filtered = rows.filter((r) =>
    [r.label, r.apiName, r.authType, r.endpointUrl].join(' ').toLowerCase().includes(query.trim().toLowerCase()))

  return (
    <div>
      <PageHeader title="Named Credentials"
        subtitle="One safe, reusable connection per provider — Uber, Deliveroo, Gmail. Call it in code as @credential.name. Secrets are encrypted and never shown."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search credentials" />}
        actions={<button className="btn btn-primary btn-sm" onClick={() => setShowNew(true)}><Icon name="plus" size={14} /> New credential</button>} />
      <Notice kind={noticeKind} text={notice} onDismiss={() => setNotice('')} />

      <div className="card table-card">
        {loading ? (
          <p className="muted small">Loading…</p>
        ) : filtered.length === 0 ? (
          <EmptyState icon="key" title={rows.length === 0 ? 'No credentials yet' : 'No credentials match your search'}
            text={rows.length === 0 ? 'Create a reusable connection once, then call it by its API ID.' : undefined}
            action={rows.length === 0 ? <button className="btn btn-primary btn-sm" onClick={() => setShowNew(true)}>New credential</button> : undefined} />
        ) : (
          <table className="mac-table">
            <thead><tr><th>Credential</th><th>API ID</th><th>Auth type</th><th>Endpoint</th><th>Secrets</th><th>Created</th><th aria-label="Actions" /></tr></thead>
            <tbody>
              {filtered.map((c) => (
                <tr key={c.id}>
                  <td>
                    <button type="button" className="link" onClick={() => setDetail(c)}><strong>{c.label}</strong></button>
                    {c.isSystem && <Badge>System</Badge>}
                  </td>
                  <td><code>@credential.{c.apiName}</code></td>
                  <td>{AUTH_LABELS[c.authType] ?? c.authType}</td>
                  <td className="cell-url">{c.endpointUrl}</td>
                  <td>{c.secretNames.length}</td>
                  <td>{fmtDate(c.createdAt)}</td>
                  <td className="row-actions">
                    <RowMenu items={[
                      { label: 'Secrets & usage', icon: 'lock', onClick: () => setDetail(c) },
                      { label: 'Edit', icon: 'pencil', onClick: () => setEdit(c) },
                      ...(c.isDeletable !== false
                        ? [{ label: 'Delete credential', icon: 'trash' as const, danger: true, onClick: () => setDeleteFor(c) }]
                        : []),
                    ]} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      {showNew && (
        <CredentialFormSheet title="New credential" onClose={() => setShowNew(false)} onSaved={async () => { setShowNew(false); await refresh() }} />
      )}
      {edit && (
        <CredentialFormSheet title={`Edit ${edit.label}`} initial={edit} onClose={() => setEdit(null)} onSaved={async () => { setEdit(null); await refresh() }} />
      )}
      {detail && <CredentialDetailSheet credential={detail} onClose={() => setDetail(null)} />}
      {deleteFor && (
        <Sheet title={`Delete ${deleteFor.label}?`} subtitle={`@credential.${deleteFor.apiName}`} onClose={() => setDeleteFor(null)}>
          <p className="small">If an app uses this credential, the API refuses with a 409 and names the apps.</p>
          <div className="row sheet-actions">
            <button className="btn" onClick={() => setDeleteFor(null)}>Cancel</button>
            <button className="btn btn-danger" onClick={async () => {
              try {
                await deleteCredential(deleteFor.apiName)
                setDeleteFor(null)
                await refresh()
              } catch (e) {
                setNoticeKind('error')
                setNotice(e instanceof Error ? e.message : 'Delete did not work.')
                setDeleteFor(null)
              }
            }}>Delete credential</button>
          </div>
        </Sheet>
      )}
    </div>
  )
}

function CredentialFormSheet({ title, initial, onClose, onSaved }: {
  title: string
  initial?: NamedCredential
  onClose: () => void
  onSaved: () => Promise<void>
}) {
  const [label, setLabel] = useState(initial?.label ?? '')
  const [authType, setAuthType] = useState(initial?.authType ?? 'oauth2_authorization_code')
  const [endpointUrl, setEndpointUrl] = useState(initial?.endpointUrl ?? '')
  const [tokenUrl, setTokenUrl] = useState(initial?.tokenUrl ?? '')
  const [authorizationUrl, setAuthorizationUrl] = useState(initial?.authorizationUrl ?? '')
  const [scopes, setScopes] = useState(initial?.scopes ?? '')
  const [apiKeyHeader, setApiKeyHeader] = useState(initial?.apiKeyHeader ?? '')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      if (initial) {
        await updateCredential(initial.apiName, { label: label.trim(), endpointUrl: endpointUrl.trim(), tokenUrl, authorizationUrl, scopes, apiKeyHeader })
      } else {
        await createCredential({ label: label.trim(), authType, endpointUrl: endpointUrl.trim(), tokenUrl, authorizationUrl, scopes, apiKeyHeader })
      }
      await onSaved()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Save did not work.')
    } finally { setBusy(false) }
  }

  return (
    <Sheet title={title} subtitle={initial ? `@credential.${initial.apiName} — the API name never changes.` : 'The API name is made from the label automatically.'} onClose={onClose} wide>
      <form onSubmit={submit}>
        <label>Label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Uber" required autoFocus /></label>
        {!initial && (
          <label>Auth type
            <select value={authType} onChange={(e) => setAuthType(e.target.value)}>
              {CREDENTIAL_AUTH_TYPES.map((t) => <option key={t} value={t}>{AUTH_LABELS[t] ?? t}</option>)}
            </select>
          </label>
        )}
        <label>Endpoint URL<input type="url" value={endpointUrl} onChange={(e) => setEndpointUrl(e.target.value)} placeholder="https://api.uber.com" required /></label>
        <label>Token URL<input type="url" value={tokenUrl} onChange={(e) => setTokenUrl(e.target.value)} placeholder="https://login.uber.com/oauth/v2/token" /></label>
        <label>Authorisation URL<input type="url" value={authorizationUrl} onChange={(e) => setAuthorizationUrl(e.target.value)} placeholder="https://login.uber.com/oauth/v2/authorize" /></label>
        <label>Scopes<input value={scopes} onChange={(e) => setScopes(e.target.value)} placeholder="profile history" /></label>
        <label>API key header<input value={apiKeyHeader} onChange={(e) => setApiKeyHeader(e.target.value)} placeholder="X-Api-Key" /></label>
        <p className="hint">Secrets are added after the credential is created, from its detail sheet. Values are never shown back.</p>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Saving…' : initial ? 'Save changes' : 'Create credential'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function CredentialDetailSheet({ credential, onClose }: { credential: NamedCredential; onClose: () => void }) {
  const [secrets, setSecrets] = useState<CredentialSecret[]>([])
  const [usage, setUsage] = useState<CredentialUsage[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [secretName, setSecretName] = useState('')
  const [secretValue, setSecretValue] = useState('')
  const [busy, setBusy] = useState(false)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const [s, u] = await Promise.all([
        listCredentialSecrets(credential.apiName),
        getCredentialUsage(credential.apiName),
      ])
      setSecrets(s)
      setUsage(u)
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not load secrets.')
    } finally { setLoading(false) }
  }, [credential.apiName])

  useEffect(() => { void load() }, [load])

  async function addSecret(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      await setCredentialSecret(credential.apiName, secretName.trim(), secretValue)
      setSecretName('')
      setSecretValue('')
      await load()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Save did not work.')
    } finally { setBusy(false) }
  }

  return (
    <Sheet title={credential.label} subtitle={`@credential.${credential.apiName}`} onClose={onClose} wide>
      <dl className="detail-list">
        <div><dt>Auth type</dt><dd>{AUTH_LABELS[credential.authType] ?? credential.authType}</dd></div>
        <div><dt>Endpoint</dt><dd>{credential.endpointUrl}</dd></div>
      </dl>
      {loading ? <p className="muted small">Loading secrets…</p> : (
        <>
          <h3>Secrets</h3>
          <p className="hint">Values are never returned by the API, so they are shown masked. Saving a secret overwrites the old value.</p>
          {secrets.length === 0 ? (
            <p className="muted small">No secrets saved yet.</p>
          ) : (
            <table className="mac-table plain">
              <thead><tr><th>Name</th><th>Value</th><th>Updated</th><th aria-label="Actions" /></tr></thead>
              <tbody>
                {secrets.map((s) => (
                  <tr key={s.name}>
                    <td><code>{s.name}</code></td>
                    <td><span className="masked">••••••••</span></td>
                    <td>{fmtDate(s.updatedAt)}</td>
                    <td className="row-actions">
                      <button className="btn btn-danger btn-sm" onClick={async () => {
                        try {
                          await deleteCredentialSecret(credential.apiName, s.name)
                          await load()
                        } catch (err) {
                          setError(err instanceof Error ? err.message : 'Delete did not work.')
                        }
                      }}>Delete</button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          <form onSubmit={addSecret}>
            <div className="two-col">
              <label>Secret name
                <select value={secretName} onChange={(e) => setSecretName(e.target.value)} required>
                  <option value="">Choose…</option>
                  {['client_id', 'client_secret', 'access_token', 'refresh_token', 'api_key'].map((n) => <option key={n} value={n}>{n}</option>)}
                </select>
              </label>
              <label>Secret value
                <input type="password" value={secretValue} onChange={(e) => setSecretValue(e.target.value)} placeholder="Never shown again" required autoComplete="new-password" />
              </label>
            </div>
            <button className="btn btn-primary btn-sm" disabled={busy}>{busy ? 'Saving…' : 'Save secret'}</button>
          </form>

          <h3>Used by</h3>
          {usage.length === 0 ? (
            <p className="muted small">Nothing uses this credential yet.</p>
          ) : (
            <table className="mac-table plain">
              <thead><tr><th>Used by</th><th>Type</th><th>Version</th></tr></thead>
              <tbody>
                {usage.map((u) => (
                  <tr key={`${u.consumerType}-${u.consumerId}-${u.consumerVersion}`}>
                    <td><strong>{u.consumerLabel}</strong></td>
                    <td>{u.consumerType}</td>
                    <td>v{u.consumerVersion}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </>
      )}
      {error && <p className="error small">{error}</p>}
      <div className="row sheet-actions"><button className="btn" onClick={onClose}>Close</button></div>
    </Sheet>
  )
}
