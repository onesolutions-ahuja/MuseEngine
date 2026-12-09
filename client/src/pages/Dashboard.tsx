import { useCallback, useEffect, useState } from 'react'
import {
  FIELD_TYPES,
  SYSTEM_PERMISSIONS,
  assignPermissionSet,
  createField,
  createFieldSet,
  createObject,
  createPermissionSet,
  createRecord,
  createRole,
  deleteField,
  deleteObject,
  deleteRecord,
  getHealth,
  getLandingApp,
  getMe,
  getMyPermissions,
  getRoles,
  listFieldSets,
  listFields,
  listObjects,
  listRecords,
  logout,
  renameField,
  setFieldPermissions,
  setLandingApp,
  setObjectPermissions,
  setSystemPermission,
  setUserRole,
  type EffectivePermissions,
  type FieldDef,
  type FieldSet,
  type Me,
  type Obj,
  type RecordItem,
  type Role,
} from '../api'

type Section =
  | 'overview'
  | 'tenants'
  | 'users'
  | 'objects'
  | 'company'
  | 'store'
  | 'switcher'
  | 'credentials'
  | 'studio'

const NAV: { id: Section; label: string; module: string }[] = [
  { id: 'overview', label: 'Dashboard', module: 'Home' },
  { id: 'tenants', label: 'Tenants', module: 'Platform' },
  { id: 'users', label: 'Users & Permissions', module: 'Module 4' },
  { id: 'objects', label: 'Object Manager', module: 'Module 2' },
  { id: 'company', label: 'Company Setting', module: 'Module 6' },
  { id: 'store', label: 'App Store', module: 'Module 5' },
  { id: 'switcher', label: 'App Switcher', module: 'Module 7' },
  { id: 'credentials', label: 'Named Credentials', module: 'Module 8' },
  { id: 'studio', label: 'App Studio', module: 'Module 3' },
]

function ComingSoon({ title, text }: { title: string; text: string }) {
  return (
    <div className="card coming-soon">
      <span className="pill">Coming soon in this module</span>
      <h3>{title}</h3>
      <p>{text}</p>
      <p className="muted small">
        This screen is ready in the dashboard, but the API for it is not in this copy yet — it is
        being merged from the Modules 5–8 work. No data is invented here.
      </p>
    </div>
  )
}

function Notice({ kind, text }: { kind: 'ok' | 'error' | ''; text: string }) {
  if (!text) return null
  return <p className={kind === 'ok' ? 'ok' : kind === 'error' ? 'error' : 'muted'}>{text}</p>
}

export default function Dashboard({ onLogout }: { onLogout: () => void }) {
  const [section, setSection] = useState<Section>('overview')
  const [me, setMe] = useState<Me | null>(null)
  const [health, setHealth] = useState<string | null>(null)
  const [perms, setPerms] = useState<EffectivePermissions | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)

  useEffect(() => {
    getMe()
      .then(setMe)
      .catch((e: unknown) => setLoadError(e instanceof Error ? e.message : 'Could not load your account.'))
    getHealth()
      .then((h) => setHealth(h.status))
      .catch(() => setHealth(null))
    getMyPermissions()
      .then(setPerms)
      .catch(() => setPerms(null))
  }, [])

  async function signOut() {
    await logout()
    onLogout()
  }

  return (
    <div className="shell">
      <aside className="sidebar">
        <div className="side-brand">
          <span className="traffic"><i className="dot red" /><i className="dot amber" /><i className="dot green" /></span>
          <strong>MuseEngine</strong>
        </div>
        <nav className="side-nav">
          {NAV.map((item) => (
            <button
              key={item.id}
              className={section === item.id ? 'side-item active' : 'side-item'}
              onClick={() => setSection(item.id)}
            >
              <span>{item.label}</span>
              <span className="side-module">{item.module}</span>
            </button>
          ))}
        </nav>
        <div className="side-footer">
          <p className="small muted">{me ? `Tenant ${me.tenantId.slice(0, 8)}…` : 'Signed in'}</p>
          <button className="btn btn-ghost btn-sm" onClick={signOut}>Sign out</button>
        </div>
      </aside>

      <main className="content">
        {loadError && <p className="error">{loadError}</p>}
        {section === 'overview' && (
          <Overview me={me} health={health} perms={perms} go={setSection} />
        )}
        {section === 'tenants' && <Tenants me={me} />}
        {section === 'users' && <UsersScreen />}
        {section === 'objects' && <ObjectsScreen />}
        {section === 'company' && (
          <ComingSoon
            title="Company Setting — @tenant"
            text="Your company details live as the @tenant object: name, tenant id and tax number, plus any custom field you add, called in App Studio as @tenant.newfield. The tenant object can never be deleted."
          />
        )}
        {section === 'store' && (
          <ComingSoon
            title="App Store"
            text="Publish Global lists your app for other tenants. Installing does an upsert of the data it needs and never deletes anything, and gives you an editable copy — version 0 is protected, edited versions run 1 to 10."
          />
        )}
        {section === 'switcher' && <SwitcherScreen />}
        {section === 'credentials' && (
          <ComingSoon
            title="Named Credentials — @credential"
            text="Create a reusable connection — Uber, Deliveroo, Gmail — with its OAuth settings and secrets saved once. Call it in your code by its API ID, e.g. @credential.uber. Secrets are encrypted and never shown in the browser."
          />
        )}
        {section === 'studio' && (
          <div className="card">
            <span className="pill">Module 3 — live</span>
            <h3>App Studio</h3>
            <p>
              Drag and drop components, nest them, set X and Y by hand, and double-click a component to
              write VB6-style code. Save keeps up to 10 versions (version 0 is protected); Publish turns
              the design into a real app and blocks broken links.
            </p>
            <p className="row">
              <button className="btn btn-primary" onClick={() => { window.location.href = '/studio' }}>
                Open App Studio
              </button>
            </p>
          </div>
        )}
      </main>
    </div>
  )
}

function Overview({
  me,
  health,
  perms,
  go,
}: {
  me: Me | null
  health: string | null
  perms: EffectivePermissions | null
  go: (s: Section) => void
}) {
  const cards = [
    { label: 'Platform API', value: health ? `Up (${health})` : 'Not reachable', onClick: undefined as (() => void) | undefined },
    { label: 'Tenant', value: me ? me.tenantId : '—', onClick: undefined },
    { label: 'Your user', value: me ? me.userId : '—', onClick: undefined },
    { label: 'System permissions', value: perms ? `${perms.system.length} granted` : '—', onClick: () => go('users') },
    { label: 'Objects you can read', value: perms ? `${Object.keys(perms.objects).length}` : '—', onClick: () => go('objects') },
  ]
  return (
    <div>
      <h1>Dashboard</h1>
      <p className="muted">Welcome back. This is your tenant — nothing here can see another tenant&apos;s data.</p>
      <div className="stat-grid">
        {cards.map((c) => (
          <button key={c.label} className="card stat" onClick={c.onClick}>
            <span className="stat-label">{c.label}</span>
            <strong className="stat-value">{c.value}</strong>
          </button>
        ))}
      </div>
      <div className="card">
        <h2>Your permissions</h2>
        {perms ? (
          <p>
            System: {perms.system.length ? perms.system.join(', ') : 'none granted yet'}.{' '}
            {perms.system.includes('manage_users') ? 'You can manage users.' : 'You cannot manage users yet — ask an admin.'}
          </p>
        ) : (
          <p className="muted">Permissions could not be loaded.</p>
        )}
        <div className="row">
          <button className="btn btn-primary btn-sm" onClick={() => go('objects')}>Open Object Manager</button>
          <button className="btn btn-ghost btn-sm" onClick={() => go('users')}>Open Users &amp; Permissions</button>
        </div>
      </div>
      <div className="card">
        <h2>What is live, and what is coming soon</h2>
        <p className="small">
          Live now: Login, Object Manager, Users &amp; Permissions, App Switcher and App Studio. Coming soon:
          App Store, Company Setting and Named Credentials.
        </p>
        <div className="row">
          <button className="btn btn-primary btn-sm" onClick={() => { window.location.href = '/studio' }}>Open App Studio</button>
        </div>
      </div>
    </div>
  )
}

function Tenants({ me }: { me: Me | null }) {
  return (
    <div>
      <h1>Tenants</h1>
      <p className="muted">Platform superadmin only. One tenant is one company, kept separate by row-level security.</p>
      <div className="card">
        <h2>Your tenant</h2>
        <p>Tenant ID: <code>{me?.tenantId ?? '—'}</code></p>
        <p className="small muted">
          Tenant creation, editing and deletion have no API in this copy yet, so this screen does
          not invent a form that goes nowhere. When the platform tenant API lands, this screen
          will list every tenant, create a tenant (which auto-creates its tenant superadmin),
          and let the platform superadmin change a tenant superadmin&apos;s password.
        </p>
      </div>
      <ComingSoon title="Tenant list" text="Every tenant, with its superadmin and its apps. Platform superadmin permission set required." />
    </div>
  )
}

function UsersScreen() {
  const [roles, setRoles] = useState<Role[]>([])
  const [myPerms, setMyPerms] = useState<EffectivePermissions | null>(null)
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [roleName, setRoleName] = useState('')
  const [setName, setSetName] = useState('')
  const [setIsBase, setSetIsBase] = useState(false)
  const [assignSetId, setAssignSetId] = useState('')
  const [assignUserId, setAssignUserId] = useState('')
  const [roleUserId, setRoleUserId] = useState('')
  const [roleId, setRoleId] = useState('')
  const [objSetId, setObjSetId] = useState('')
  const [objApi, setObjApi] = useState('')
  const [fieldSetId, setFieldSetId] = useState('')
  const [fieldObj, setFieldObj] = useState('')
  const [fieldApi, setFieldApi] = useState('')
  const [sysSetId, setSysSetId] = useState('')
  const [sysPerm, setSysPerm] = useState('manage_users')
  const [landing, setLanding] = useState('')

  const refresh = useCallback(async () => {
    try {
      setRoles(await getRoles())
      setMyPerms(await getMyPermissions())
      setLanding((await getLandingApp()).landingAppId ?? '')
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load users data.')
    }
  }, [])

  useEffect(() => {
    void refresh()
  }, [refresh])

  async function run(p: Promise<unknown>, ok: string) {
    setNotice('')
    try {
      await p
      setNoticeKind('ok')
      setNotice(ok)
      await refresh()
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  return (
    <div>
      <h1>Users &amp; Permissions</h1>
      <p className="muted">
        Roles, permission sets, and a separate permission for every object and field. No sharing
        rules — all records are visible, and filters are used instead.
      </p>
      <Notice kind={noticeKind} text={notice} />
      <p className="card small">
        Note: there is no list-users or create-user API in this copy yet — users are still created
        by hand, as in the README. The forms below use the real Module 4 endpoints that do exist:
        roles, permission sets, assignments, object / field / system permissions, and the landing app.
      </p>

      <div className="card">
        <h2>My permissions</h2>
        {myPerms ? (
          <p className="small">System: {myPerms.system.length ? myPerms.system.join(', ') : 'none'}. Objects: {Object.keys(myPerms.objects).join(', ') || 'none'}.</p>
        ) : (
          <p className="muted">Loading…</p>
        )}
      </div>

      <div className="two-col">
        <div className="card">
          <h2>Roles</h2>
          <ul className="list">
            {roles.map((r) => (
              <li key={r.id}><strong>{r.name}</strong> <span className="muted small">{r.description}</span></li>
            ))}
            {roles.length === 0 && <li className="muted">No roles yet.</li>}
          </ul>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(createRole(roleName, '', null), 'Role created.')
              setRoleName('')
            }}
          >
            <input value={roleName} onChange={(e) => setRoleName(e.target.value)} placeholder="New role name" required />
            <button className="btn btn-primary btn-sm">Create role</button>
          </form>
        </div>

        <div className="card">
          <h2>Permission sets</h2>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(createPermissionSet(setName, '', setIsBase), 'Permission set created.')
              setSetName('')
            }}
          >
            <input value={setName} onChange={(e) => setSetName(e.target.value)} placeholder="New permission set name" required />
            <label className="check"><input type="checkbox" checked={setIsBase} onChange={(e) => setSetIsBase(e.target.checked)} /> Base profile (one per user)</label>
            <button className="btn btn-primary btn-sm">Create permission set</button>
          </form>
          <p className="small muted">The superadmin permission set gives access to everything, including any new object or field.</p>
        </div>
      </div>

      <div className="two-col">
        <div className="card">
          <h2>Assign a permission set</h2>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(assignPermissionSet(assignSetId, assignUserId), 'Permission set assigned.')
            }}
          >
            <input value={assignSetId} onChange={(e) => setAssignSetId(e.target.value)} placeholder="Permission set ID" required />
            <input value={assignUserId} onChange={(e) => setAssignUserId(e.target.value)} placeholder="User ID" required />
            <button className="btn btn-primary btn-sm">Assign</button>
          </form>
          <h2>Set a user&apos;s role</h2>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(setUserRole(roleUserId, roleId || null), 'Role saved.')
            }}
          >
            <input value={roleUserId} onChange={(e) => setRoleUserId(e.target.value)} placeholder="User ID" required />
            <input value={roleId} onChange={(e) => setRoleId(e.target.value)} placeholder="Role ID (empty to clear)" />
            <button className="btn btn-primary btn-sm">Save role</button>
          </form>
        </div>

        <div className="card">
          <h2>Object &amp; field permissions</h2>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(
                setObjectPermissions(objSetId, objApi, { read: true, create: true, edit: true, delete: false, viewAll: false, modifyAll: false }),
                'Object permissions saved (read, create, edit).',
              )
            }}
          >
            <input value={objSetId} onChange={(e) => setObjSetId(e.target.value)} placeholder="Permission set ID" required />
            <input value={objApi} onChange={(e) => setObjApi(e.target.value)} placeholder="Object API name, e.g. sale_item" required />
            <button className="btn btn-primary btn-sm">Grant read / create / edit</button>
          </form>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(setFieldPermissions(fieldSetId, fieldObj, fieldApi, true, true), 'Field permissions saved (read, edit).')
            }}
          >
            <input value={fieldSetId} onChange={(e) => setFieldSetId(e.target.value)} placeholder="Permission set ID" required />
            <input value={fieldObj} onChange={(e) => setFieldObj(e.target.value)} placeholder="Object API name" required />
            <input value={fieldApi} onChange={(e) => setFieldApi(e.target.value)} placeholder="Field API name" required />
            <button className="btn btn-primary btn-sm">Grant field read / edit</button>
          </form>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(setSystemPermission(sysSetId, sysPerm, true), `System permission ${sysPerm} granted.`)
            }}
          >
            <input value={sysSetId} onChange={(e) => setSysSetId(e.target.value)} placeholder="Permission set ID" required />
            <select value={sysPerm} onChange={(e) => setSysPerm(e.target.value)}>
              {SYSTEM_PERMISSIONS.map((p) => (
                <option key={p} value={p}>{p}</option>
              ))}
            </select>
            <button className="btn btn-primary btn-sm">Grant system permission</button>
          </form>
        </div>
      </div>

      <div className="card">
        <h2>Landing app</h2>
        <p className="small muted">The app a user lands on after login. Empty means the setup page.</p>
        <form
          onSubmit={(e) => {
            e.preventDefault()
            void run(setLandingApp(landing || null), 'Landing app saved.')
          }}
        >
          <input value={landing} onChange={(e) => setLanding(e.target.value)} placeholder="App ID, or empty for setup page" />
          <button className="btn btn-primary btn-sm">Save landing app</button>
        </form>
      </div>
    </div>
  )
}

function ObjectsScreen() {
  const [objects, setObjects] = useState<Obj[]>([])
  const [selected, setSelected] = useState<Obj | null>(null)
  const [fields, setFields] = useState<FieldDef[]>([])
  const [fieldSets, setFieldSets] = useState<FieldSet[]>([])
  const [records, setRecords] = useState<RecordItem[]>([])
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [objLabel, setObjLabel] = useState('')
  const [fieldLabel, setFieldLabel] = useState('')
  const [fieldType, setFieldType] = useState('text')
  const [fieldRequired, setFieldRequired] = useState(false)
  const [fieldUnique, setFieldUnique] = useState(false)
  const [fieldIndexed, setFieldIndexed] = useState(false)
  const [fieldSecret, setFieldSecret] = useState(false)
  const [fieldSetLabel, setFieldSetLabel] = useState('')
  const [recordJson, setRecordJson] = useState('{"name": ""}')

  const refreshObjects = useCallback(async () => {
    try {
      setObjects(await listObjects())
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load objects.')
    }
  }, [])

  const loadSelected = useCallback(async (obj: Obj) => {
    setSelected(obj)
    try {
      setFields(await listFields(obj.apiName))
      setFieldSets(await listFieldSets(obj.apiName))
      setRecords((await listRecords(obj.apiName)).records)
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load that object.')
    }
  }, [])

  useEffect(() => {
    void refreshObjects()
  }, [refreshObjects])

  async function run(p: Promise<unknown>, ok: string, after?: () => Promise<void>) {
    setNotice('')
    try {
      await p
      setNoticeKind('ok')
      setNotice(ok)
      if (after) await after()
    } catch (e) {
      setNoticeKind('error')
      // 409 from the API names the apps and versions using a field.
      setNotice(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  return (
    <div>
      <h1>Object Manager</h1>
      <p className="muted">
        Objects, fields and field sets — like Salesforce. The API name is made from the label,
        and it is locked once anything uses the field. <code>@tenant</code> and{' '}
        <code>@credential</code> can never be object names.
      </p>
      <Notice kind={noticeKind} text={notice} />

      <div className="two-col">
        <div className="card">
          <h2>Objects</h2>
          <ul className="list">
            {objects.map((o) => (
              <li key={o.id}>
                <button className="link" onClick={() => void loadSelected(o)}>
                  <strong>{o.label}</strong> <span className="muted small">@{o.apiName}</span>
                </button>
                {o.isSystem && <span className="tag">system</span>}
                {o.isDeletable === false && <span className="tag">cannot delete</span>}
              </li>
            ))}
            {objects.length === 0 && <li className="muted">No objects yet.</li>}
          </ul>
          <form
            onSubmit={(e) => {
              e.preventDefault()
              void run(createObject(objLabel), 'Object created.', refreshObjects)
              setObjLabel('')
            }}
          >
            <input value={objLabel} onChange={(e) => setObjLabel(e.target.value)} placeholder="New object label, e.g. Sale Item" required />
            <button className="btn btn-primary btn-sm">Create object</button>
          </form>
          {selected && (
            <button
              className="btn btn-danger btn-sm"
              onClick={() => void run(deleteObject(selected.apiName), 'Object deleted.', refreshObjects)}
            >
              Delete {selected.label}
            </button>
          )}
        </div>

        <div className="card">
          <h2>{selected ? `Fields — ${selected.label}` : 'Fields'}</h2>
          {!selected && <p className="muted">Pick an object to see its fields.</p>}
          {selected && (
            <>
              <ul className="list">
                {fields.map((f) => (
                  <li key={f.id}>
                    <strong>{f.label}</strong> <span className="muted small">@{f.apiName} · {f.type}</span>
                    {f.required && <span className="tag">required</span>}
                    {f.unique && <span className="tag">unique</span>}
                    {f.secret && <span className="tag">secret</span>}
                    <span className="row">
                      <button className="btn btn-ghost btn-sm" onClick={() => void run(renameField(selected.apiName, f.apiName, `${f.label} (renamed)`), 'Field label changed.', () => loadSelected(selected))}>
                        Rename
                      </button>
                      <button className="btn btn-danger btn-sm" onClick={() => void run(deleteField(selected.apiName, f.apiName), 'Field deleted.', () => loadSelected(selected))}>
                        Delete
                      </button>
                    </span>
                  </li>
                ))}
                {fields.length === 0 && <li className="muted">No fields yet.</li>}
              </ul>
              <form
                onSubmit={(e) => {
                  e.preventDefault()
                  void run(
                    createField(selected.apiName, {
                      label: fieldLabel,
                      type: fieldType,
                      required: fieldRequired,
                      unique: fieldUnique,
                      indexed: fieldIndexed,
                      secret: fieldSecret,
                    }),
                    'Field created.',
                    () => loadSelected(selected),
                  )
                  setFieldLabel('')
                }}
              >
                <input value={fieldLabel} onChange={(e) => setFieldLabel(e.target.value)} placeholder="New field label" required />
                <select value={fieldType} onChange={(e) => setFieldType(e.target.value)}>
                  {FIELD_TYPES.map((t) => (
                    <option key={t} value={t}>{t}</option>
                  ))}
                </select>
                <label className="check"><input type="checkbox" checked={fieldRequired} onChange={(e) => setFieldRequired(e.target.checked)} /> Required</label>
                <label className="check"><input type="checkbox" checked={fieldUnique} onChange={(e) => setFieldUnique(e.target.checked)} /> Unique</label>
                <label className="check"><input type="checkbox" checked={fieldIndexed} onChange={(e) => setFieldIndexed(e.target.checked)} /> Indexed</label>
                <label className="check"><input type="checkbox" checked={fieldSecret} onChange={(e) => setFieldSecret(e.target.checked)} /> Secret</label>
                <button className="btn btn-primary btn-sm">Add field</button>
              </form>
              <p className="small muted">Delete and rename are refused with a 409 if any app version uses the field — the error names the apps and versions.</p>

              <h2>Field sets</h2>
              <ul className="list">
                {fieldSets.map((s) => (
                  <li key={s.id}><strong>{s.label}</strong> <span className="muted small">{s.fields.length} fields</span></li>
                ))}
                {fieldSets.length === 0 && <li className="muted">No field sets yet.</li>}
              </ul>
              <form
                onSubmit={(e) => {
                  e.preventDefault()
                  void run(createFieldSet(selected.apiName, fieldSetLabel), 'Field set created.', () => loadSelected(selected))
                  setFieldSetLabel('')
                }}
              >
                <input value={fieldSetLabel} onChange={(e) => setFieldSetLabel(e.target.value)} placeholder="New field set label" required />
                <button className="btn btn-primary btn-sm">Create field set</button>
              </form>

              <h2>Records</h2>
              <ul className="list">
                {records.map((r) => (
                  <li key={r.id}>
                    <strong>{r.name || r.id.slice(0, 8)}</strong>
                    <span className="muted small"> {JSON.stringify(r.values)}</span>
                    <button className="btn btn-danger btn-sm" onClick={() => void run(deleteRecord(selected.apiName, r.id), 'Record deleted.', () => loadSelected(selected))}>
                      Delete
                    </button>
                  </li>
                ))}
                {records.length === 0 && <li className="muted">No data — empty lists show “No data”, as a normal table does.</li>}
              </ul>
              <form
                onSubmit={(e) => {
                  e.preventDefault()
                  try {
                    const values = JSON.parse(recordJson) as Record<string, unknown>
                    void run(createRecord(selected.apiName, values), 'Record created.', () => loadSelected(selected))
                  } catch {
                    setNoticeKind('error')
                    setNotice('Record values must be valid JSON, e.g. {"name": "Acme"}.')
                  }
                }}
              >
                <input value={recordJson} onChange={(e) => setRecordJson(e.target.value)} placeholder='{"name": "Acme"}' />
                <button className="btn btn-primary btn-sm">Add record (JSON)</button>
              </form>
            </>
          )}
        </div>
      </div>
    </div>
  )
}

function SwitcherScreen() {
  const [landing, setLanding] = useState('')
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')

  useEffect(() => {
    getLandingApp()
      .then((l) => setLanding(l.landingAppId ?? ''))
      .catch(() => setLanding(''))
  }, [])

  return (
    <div>
      <h1>App Switcher</h1>
      <p className="muted">One dropdown. Pick a published app and go straight to it.</p>
      <Notice kind={noticeKind} text={notice} />
      <div className="card">
        <h2>Your apps</h2>
        <div className="app-dropdown">
          <select aria-label="Published apps" defaultValue="">
            <option value="" disabled>No published apps yet</option>
          </select>
        </div>
        <p className="small muted">
          The published-apps list has no endpoint in this copy yet — it arrives with the App
          Switcher merge, which also adds the <code>/apps/&lt;slug&gt;</code> launch links.
        </p>
      </div>
      <div className="card">
        <h2>Landing app</h2>
        <p className="small muted">If you set a landing app, login takes you straight there instead of the setup page.</p>
        <form
          onSubmit={async (e) => {
            e.preventDefault()
            try {
              await setLandingApp(landing || null)
              setNoticeKind('ok')
              setNotice('Landing app saved.')
            } catch (err) {
              setNoticeKind('error')
              setNotice(err instanceof Error ? err.message : 'That did not work.')
            }
          }}
        >
          <input value={landing} onChange={(e) => setLanding(e.target.value)} placeholder="App ID, or empty for setup page" />
          <button className="btn btn-primary btn-sm">Save landing app</button>
        </form>
      </div>
    </div>
  )
}
