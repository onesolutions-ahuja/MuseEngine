// Users & Permissions — macOS Users & Groups plus a Salesforce-style
// permission matrix. No UUID is ever typed: roles, permission sets,
// objects and fields all come from real lists, and "assign" always
// targets the signed-in user (from /api/me).
//
// Honest gaps, shown on the page, not hidden: the API has NO
// list-permission-sets and NO list-users endpoint, so permission sets
// you create are kept in this browser (so you can keep editing them),
// and assigning a set or a role to another user is not possible from
// this screen yet. A set's current permissions are also not returned
// by the API, so editor switches start off — turn on what the set
// should have.
import { useCallback, useEffect, useMemo, useState } from 'react'
import {
  SYSTEM_PERMISSIONS,
  assignPermissionSet,
  createPermissionSet,
  createRole,
  getMe,
  getMyPermissions,
  getRoles,
  listFields,
  listObjects,
  setFieldPermissions,
  setObjectPermissions,
  setSystemPermission,
  setUserRole,
  type EffectivePermissions,
  type FieldDef,
  type Me,
  type Obj,
  type Role,
} from '../../api'
import { Badge, EmptyState, Icon, LandingAppPicker, Notice, PageHeader, SearchField, Sheet, Toggle } from '../../components/mac'

interface SavedSet { id: string; name: string; isBaseProfile: boolean; createdAt: string }
const SETS_KEY = 'museengine_permission_sets'

function loadSavedSets(): SavedSet[] {
  try {
    const raw = localStorage.getItem(SETS_KEY)
    return raw ? (JSON.parse(raw) as SavedSet[]) : []
  } catch {
    return []
  }
}

type ObjPerms = { read: boolean; create: boolean; edit: boolean; delete: boolean; viewAll: boolean; modifyAll: boolean }
const EMPTY_OBJ: ObjPerms = { read: false, create: false, edit: false, delete: false, viewAll: false, modifyAll: false }
const OBJ_COLS: { key: keyof ObjPerms; label: string }[] = [
  { key: 'read', label: 'Read' },
  { key: 'create', label: 'Create' },
  { key: 'edit', label: 'Edit' },
  { key: 'delete', label: 'Delete' },
  { key: 'viewAll', label: 'View all' },
  { key: 'modifyAll', label: 'Modify all' },
]

export default function Users() {
  const [me, setMe] = useState<Me | null>(null)
  const [myPerms, setMyPerms] = useState<EffectivePermissions | null>(null)
  const [roles, setRoles] = useState<Role[]>([])
  const [objects, setObjects] = useState<Obj[]>([])
  const [sets, setSets] = useState<SavedSet[]>(() => loadSavedSets())
  const [selectedSetId, setSelectedSetId] = useState<string | null>(null)
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [roleQuery, setRoleQuery] = useState('')
  const [showNewRole, setShowNewRole] = useState(false)
  const [showNewSet, setShowNewSet] = useState(false)

  const refresh = useCallback(async () => {
    try {
      const [m, p, r, o] = await Promise.all([getMe(), getMyPermissions(), getRoles(), listObjects()])
      setMe(m); setMyPerms(p); setRoles(r); setObjects(o)
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load users data.')
    }
  }, [])

  useEffect(() => { void refresh() }, [refresh])

  function saveSets(next: SavedSet[]) {
    setSets(next)
    localStorage.setItem(SETS_KEY, JSON.stringify(next))
  }

  const selectedSet = sets.find((s) => s.id === selectedSetId) ?? null
  const filteredRoles = roles.filter((r) => r.name.toLowerCase().includes(roleQuery.trim().toLowerCase()))

  return (
    <div>
      <PageHeader title="Users & Permissions"
        subtitle="Roles, permission sets, and a separate permission for every object and field. No sharing rules — all records are visible, and filters are used instead." />
      <Notice kind={noticeKind} text={notice} onDismiss={() => setNotice('')} />
      <p className="card small note-card">
        The API has no list-users or list-permission-sets endpoint yet. Permission sets you create
        are kept in this browser so you can keep editing them, and assigning a set or a role works
        for your own account. Listing other users still needs a backend endpoint.
      </p>

      <MyPermissionsCard perms={myPerms} />

      <div className="two-col">
        <div className="card">
          <div className="card-head">
            <h2>Roles</h2>
            <button className="btn btn-sm" onClick={() => setShowNewRole(true)}><Icon name="plus" size={13} /> New role</button>
          </div>
          <SearchField value={roleQuery} onChange={setRoleQuery} placeholder="Search roles" />
          {filteredRoles.length === 0 ? (
            <EmptyState icon="users" title={roles.length === 0 ? 'No roles yet' : 'No roles match'} text={roles.length === 0 ? 'Create the first role.' : undefined} />
          ) : (
            <table className="mac-table plain">
              <thead><tr><th>Role</th><th>Description</th></tr></thead>
              <tbody>
                {filteredRoles.map((r) => (
                  <tr key={r.id}><td><strong>{r.name}</strong></td><td className="muted">{r.description || '—'}</td></tr>
                ))}
              </tbody>
            </table>
          )}
        </div>

        <div className="card">
          <div className="card-head">
            <h2>Permission sets</h2>
            <button className="btn btn-sm" onClick={() => setShowNewSet(true)}><Icon name="plus" size={13} /> New set</button>
          </div>
          {sets.length === 0 ? (
            <EmptyState icon="lock" title="No permission sets yet"
              text="Create one, then edit its switches below. Sets are saved in this browser because the API has no list endpoint yet." />
          ) : (
            <table className="mac-table plain">
              <thead><tr><th>Name</th><th>Type</th><th /></tr></thead>
              <tbody>
                {sets.map((s) => (
                  <tr key={s.id} className={selectedSetId === s.id ? 'selected' : undefined} onClick={() => setSelectedSetId(s.id)}>
                    <td><strong>{s.name}</strong></td>
                    <td>{s.isBaseProfile ? <Badge tone="blue">Base profile</Badge> : <Badge>Set</Badge>}</td>
                    <td><button className="btn btn-ghost btn-sm" onClick={() => setSelectedSetId(s.id)}>Edit</button></td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>
      </div>

      {selectedSet ? (
        <PermissionSetEditor
          set={selectedSet}
          objects={objects}
          onError={(msg) => { setNoticeKind('error'); setNotice(msg) }}
          onSaved={(msg) => { setNoticeKind('ok'); setNotice(msg) }}
        />
      ) : (
        <div className="card">
          <EmptyState icon="lock" title="Pick a permission set to edit it"
            text="Create a set above, or pick one from the list. Its switches open here — system permissions, object permissions and field permissions, all as toggles." />
        </div>
      )}

      <div className="two-col">
        <AssignCard me={me} sets={sets} onDone={(msg, ok) => { setNoticeKind(ok ? 'ok' : 'error'); setNotice(msg) }} />
        <div className="card">
          <h2>Landing app</h2>
          <p className="small muted">The app you land on after login. Empty means the setup page.</p>
          <LandingAppPicker />
        </div>
      </div>

      {showNewRole && <NewRoleSheet onClose={() => setShowNewRole(false)} onCreated={async () => { setShowNewRole(false); await refresh() }} />}
      {showNewSet && (
        <NewSetSheet onClose={() => setShowNewSet(false)} onCreated={(s) => { saveSets([...sets, s]); setSelectedSetId(s.id); setShowNewSet(false) }} />
      )}
    </div>
  )
}

function MyPermissionsCard({ perms }: { perms: EffectivePermissions | null }) {
  const [open, setOpen] = useState(false)
  const objectNames = useMemo(() => (perms ? Object.keys(perms.objects).sort() : []), [perms])
  if (!perms) return <div className="card"><h2>My permissions</h2><p className="muted small">Loading…</p></div>
  return (
    <div className="card">
      <div className="card-head">
        <h2>My permissions</h2>
        <button className="btn btn-ghost btn-sm" onClick={() => setOpen((v) => !v)}>{open ? 'Hide detail' : 'Show detail'}</button>
      </div>
      <div className="chip-row">
        {perms.system.map((p) => <Badge key={p} tone="blue">{p}</Badge>)}
        {perms.system.length === 0 && <span className="muted small">No system permissions yet.</span>}
      </div>
      {open && (
        objectNames.length === 0 ? (
          <p className="muted small">No object permissions.</p>
        ) : (
          <table className="mac-table plain">
            <thead><tr><th>Object</th><th>Read</th><th>Create</th><th>Edit</th><th>Delete</th></tr></thead>
            <tbody>
              {objectNames.map((name) => {
                const o = perms.objects[name]
                return (
                  <tr key={name}>
                    <td><code>@{name}</code></td>
                    <td><Toggle checked={o.read} onChange={() => undefined} label={`${name} read`} disabled /></td>
                    <td><Toggle checked={o.create} onChange={() => undefined} label={`${name} create`} disabled /></td>
                    <td><Toggle checked={o.edit} onChange={() => undefined} label={`${name} edit`} disabled /></td>
                    <td><Toggle checked={o.delete} onChange={() => undefined} label={`${name} delete`} disabled /></td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        )
      )}
    </div>
  )
}

function PermissionSetEditor({ set, objects, onError, onSaved }: {
  set: SavedSet
  objects: Obj[]
  onError: (msg: string) => void
  onSaved: (msg: string) => void
}) {
  const [sysOn, setSysOn] = useState<Record<string, boolean>>({})
  const [objPerms, setObjPerms] = useState<Record<string, ObjPerms>>({})
  const [fieldObj, setFieldObj] = useState('')
  const [fields, setFields] = useState<FieldDef[]>([])
  const [fieldPerms, setFieldPerms] = useState<Record<string, { read: boolean; edit: boolean }>>({})

  useEffect(() => {
    setSysOn({})
    setObjPerms({})
    setFieldObj('')
    setFields([])
    setFieldPerms({})
  }, [set.id])

  useEffect(() => {
    if (!fieldObj) { setFields([]); return }
    listFields(fieldObj).then((f) => setFields(f)).catch(() => setFields([]))
  }, [fieldObj])

  async function toggleSystem(perm: string, next: boolean) {
    setSysOn((prev) => ({ ...prev, [perm]: next }))
    try {
      await setSystemPermission(set.id, perm, next)
      onSaved(`System permission ${perm} ${next ? 'granted' : 'removed'} on ${set.name}.`)
    } catch (e) {
      setSysOn((prev) => ({ ...prev, [perm]: !next }))
      onError(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  async function toggleObject(apiName: string, key: keyof ObjPerms, next: boolean) {
    const current = objPerms[apiName] ?? EMPTY_OBJ
    const updated = { ...current, [key]: next }
    setObjPerms((prev) => ({ ...prev, [apiName]: updated }))
    try {
      await setObjectPermissions(set.id, apiName, updated)
    } catch (e) {
      setObjPerms((prev) => ({ ...prev, [apiName]: current }))
      onError(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  async function toggleField(objApi: string, fieldApi: string, key: 'read' | 'edit', next: boolean) {
    const k = `${objApi}.${fieldApi}`
    const current = fieldPerms[k] ?? { read: false, edit: false }
    const updated = { ...current, [key]: next }
    setFieldPerms((prev) => ({ ...prev, [k]: updated }))
    try {
      await setFieldPermissions(set.id, objApi, fieldApi, updated.read, updated.edit)
    } catch (e) {
      setFieldPerms((prev) => ({ ...prev, [k]: current }))
      onError(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  const sysList = useMemo(() => {
    const all = [...SYSTEM_PERMISSIONS]
    return all
  }, [])

  return (
    <div className="card">
      <div className="card-head">
        <h2>{set.name} {set.isBaseProfile && <Badge tone="blue">Base profile</Badge>}</h2>
        <span className="muted small">Switches save as you flip them.</span>
      </div>
      <p className="hint">The API does not return this set&apos;s current permissions, so switches start off. Turn on the permissions this set should have.</p>

      <h3>System permissions</h3>
      <table className="mac-table plain">
        <tbody>
          {sysList.map((p) => (
            <tr key={p}>
              <td><strong>{p}</strong></td>
              <td className="toggle-cell"><Toggle checked={!!sysOn[p]} onChange={(v) => void toggleSystem(p, v)} label={p} /></td>
            </tr>
          ))}
        </tbody>
      </table>

      <h3>Object permissions</h3>
      {objects.length === 0 ? (
        <p className="muted small">No objects yet — create one in Object Manager first.</p>
      ) : (
        <table className="mac-table plain">
          <thead><tr><th>Object</th>{OBJ_COLS.map((c) => <th key={c.key}>{c.label}</th>)}</tr></thead>
          <tbody>
            {objects.map((o) => {
              const p = objPerms[o.apiName] ?? EMPTY_OBJ
              return (
                <tr key={o.id}>
                  <td><strong>{o.label}</strong> <span className="muted small">@{o.apiName}</span></td>
                  {OBJ_COLS.map((c) => (
                    <td key={c.key} className="toggle-cell">
                      <Toggle checked={p[c.key]} onChange={(v) => void toggleObject(o.apiName, c.key, v)} label={`${o.apiName} ${c.label}`} />
                    </td>
                  ))}
                </tr>
              )
            })}
          </tbody>
        </table>
      )}

      <h3>Field permissions</h3>
      <label>Object
        <select value={fieldObj} onChange={(e) => setFieldObj(e.target.value)}>
          <option value="">Choose an object…</option>
          {objects.map((o) => <option key={o.id} value={o.apiName}>{o.label} (@{o.apiName})</option>)}
        </select>
      </label>
      {fieldObj && fields.length === 0 && <p className="muted small">No fields on this object yet.</p>}
      {fields.length > 0 && (
        <table className="mac-table plain">
          <thead><tr><th>Field</th><th>Read</th><th>Edit</th></tr></thead>
          <tbody>
            {fields.map((f) => {
              const p = fieldPerms[`${fieldObj}.${f.apiName}`] ?? { read: false, edit: false }
              return (
                <tr key={f.id}>
                  <td><strong>{f.label}</strong> <span className="muted small">@{f.apiName} · {f.type}</span></td>
                  <td className="toggle-cell"><Toggle checked={p.read} onChange={(v) => void toggleField(fieldObj, f.apiName, 'read', v)} label={`${f.apiName} read`} /></td>
                  <td className="toggle-cell"><Toggle checked={p.edit} onChange={(v) => void toggleField(fieldObj, f.apiName, 'edit', v)} label={`${f.apiName} edit`} /></td>
                </tr>
              )
            })}
          </tbody>
        </table>
      )}
    </div>
  )
}

function AssignCard({ me, sets, onDone }: {
  me: Me | null
  sets: SavedSet[]
  onDone: (msg: string, ok: boolean) => void
}) {
  const [roles, setRoles] = useState<Role[]>([])
  const [setId, setSetId] = useState('')
  const [roleId, setRoleId] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => { getRoles().then(setRoles).catch(() => setRoles([])) }, [])

  async function assign() {
    if (!me || !setId) return
    setBusy(true)
    try {
      await assignPermissionSet(setId, me.userId)
      onDone('Permission set assigned to your account.', true)
    } catch (e) {
      onDone(e instanceof Error ? e.message : 'That did not work.', false)
    } finally { setBusy(false) }
  }

  async function saveRole() {
    if (!me) return
    setBusy(true)
    try {
      await setUserRole(me.userId, roleId || null)
      onDone('Your role is saved.', true)
    } catch (e) {
      onDone(e instanceof Error ? e.message : 'That did not work.', false)
    } finally { setBusy(false) }
  }

  return (
    <div className="card">
      <h2>My assignment</h2>
      <p className="small muted">No list-users API exists yet, so this screen assigns to your own account.</p>
      <label>Permission set
        <select value={setId} onChange={(e) => setSetId(e.target.value)}>
          <option value="">Choose a set…</option>
          {sets.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
        </select>
      </label>
      <button className="btn btn-primary btn-sm" disabled={busy || !setId || !me} onClick={() => void assign()}>
        Assign this set to me
      </button>
      <label>Role
        <select value={roleId} onChange={(e) => setRoleId(e.target.value)}>
          <option value="">No role</option>
          {roles.map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
        </select>
      </label>
      <button className="btn btn-primary btn-sm" disabled={busy || !me} onClick={() => void saveRole()}>Save my role</button>
      <p className="hint">Landing app for another user also needs a user list — it is set per user from the same missing endpoint.</p>
    </div>
  )
}

function NewRoleSheet({ onClose, onCreated }: { onClose: () => void; onCreated: () => void }) {
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      await createRole(name.trim(), description.trim(), null)
      onCreated()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not create the role.')
    } finally { setBusy(false) }
  }
  return (
    <Sheet title="New role" onClose={onClose}>
      <form onSubmit={submit}>
        <label>Role name<input value={name} onChange={(e) => setName(e.target.value)} placeholder="Sales manager" required autoFocus /></label>
        <label>Description<input value={description} onChange={(e) => setDescription(e.target.value)} placeholder="What this role is for" /></label>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Creating…' : 'Create role'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function NewSetSheet({ onClose, onCreated }: { onClose: () => void; onCreated: (s: SavedSet) => void }) {
  const [name, setName] = useState('')
  const [isBase, setIsBase] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      const created = await createPermissionSet(name.trim(), '', isBase)
      onCreated({ id: created.id, name: name.trim(), isBaseProfile: isBase, createdAt: new Date().toISOString() })
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not create the permission set.')
    } finally { setBusy(false) }
  }
  return (
    <Sheet title="New permission set" subtitle="The set is created on the server; this browser remembers it so you can keep editing it." onClose={onClose}>
      <form onSubmit={submit}>
        <label>Set name<input value={name} onChange={(e) => setName(e.target.value)} placeholder="Shop staff" required autoFocus /></label>
        <label className="check"><input type="checkbox" checked={isBase} onChange={(e) => setIsBase(e.target.checked)} /> Base profile (one per user)</label>
        <p className="hint">The superadmin permission set gives access to everything, including any new object or field.</p>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Creating…' : 'Create permission set'}</button>
        </div>
      </form>
    </Sheet>
  )
}
