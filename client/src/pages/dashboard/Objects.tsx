// Object Manager — proper tables all the way down: objects, fields,
// field sets and records. Delete and rename are refused with a 409
// when an app version uses the field; the error names the apps.
import { useCallback, useEffect, useState } from 'react'
import {
  FIELD_TYPES,
  createField,
  createFieldSet,
  createObject,
  createRecord,
  deleteField,
  deleteObject,
  deleteRecord,
  listFieldSets,
  listFields,
  listObjects,
  listRecords,
  renameField,
  type FieldDef,
  type FieldSet,
  type Obj,
  type RecordItem,
} from '../../api'
import { Badge, EmptyState, Icon, Notice, PageHeader, RowMenu, SearchField, Sheet, Toggle } from '../../components/mac'

export default function Objects() {
  const [objects, setObjects] = useState<Obj[]>([])
  const [fieldCounts, setFieldCounts] = useState<Record<string, number>>({})
  const [selected, setSelected] = useState<Obj | null>(null)
  const [fields, setFields] = useState<FieldDef[]>([])
  const [fieldSets, setFieldSets] = useState<FieldSet[]>([])
  const [records, setRecords] = useState<RecordItem[]>([])
  const [notice, setNotice] = useState('')
  const [noticeKind, setNoticeKind] = useState<'ok' | 'error' | ''>('')
  const [query, setQuery] = useState('')
  const [fieldQuery, setFieldQuery] = useState('')
  const [showNewObject, setShowNewObject] = useState(false)
  const [showNewField, setShowNewField] = useState(false)
  const [showNewFieldSet, setShowNewFieldSet] = useState(false)
  const [showNewRecord, setShowNewRecord] = useState(false)
  const [renameFieldDef, setRenameFieldDef] = useState<FieldDef | null>(null)
  const [deleteFieldDef, setDeleteFieldDef] = useState<FieldDef | null>(null)

  const refreshObjects = useCallback(async () => {
    try {
      const list = await listObjects()
      setObjects(list)
      const counts = await Promise.all(list.map(async (o) => {
        try {
          const f = await listFields(o.apiName)
          return [o.apiName, f.length] as const
        } catch {
          return [o.apiName, 0] as const
        }
      }))
      setFieldCounts(Object.fromEntries(counts))
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load objects.')
    }
  }, [])

  const loadSelected = useCallback(async (obj: Obj) => {
    setSelected(obj)
    try {
      const [f, s, r] = await Promise.all([
        listFields(obj.apiName),
        listFieldSets(obj.apiName),
        listRecords(obj.apiName),
      ])
      setFields(f)
      setFieldSets(s)
      setRecords(r.records)
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'Could not load that object.')
    }
  }, [])

  useEffect(() => { void refreshObjects() }, [refreshObjects])

  async function run(p: Promise<unknown>, ok: string, after?: () => Promise<void>) {
    setNotice('')
    try {
      await p
      setNoticeKind('ok')
      setNotice(ok)
      if (after) await after()
    } catch (e) {
      setNoticeKind('error')
      setNotice(e instanceof Error ? e.message : 'That did not work.')
    }
  }

  const filteredObjects = objects.filter((o) =>
    [o.label, o.apiName].join(' ').toLowerCase().includes(query.trim().toLowerCase()))
  const filteredFields = fields.filter((f) =>
    [f.label, f.apiName, f.type].join(' ').toLowerCase().includes(fieldQuery.trim().toLowerCase()))

  return (
    <div>
      <PageHeader title="Object Manager"
        subtitle="Objects, fields and field sets — like Salesforce. The API name is made from the label, and it is locked once anything uses the field."
        search={<SearchField value={query} onChange={setQuery} placeholder="Search objects" />}
        actions={<button className="btn btn-primary btn-sm" onClick={() => setShowNewObject(true)}><Icon name="plus" size={14} /> New object</button>} />
      <Notice kind={noticeKind} text={notice} onDismiss={() => setNotice('')} />

      <div className="card table-card">
        {filteredObjects.length === 0 ? (
          <EmptyState icon="table" title={objects.length === 0 ? 'No objects yet' : 'No objects match your search'}
            text={objects.length === 0 ? 'Create your first object.' : undefined}
            action={objects.length === 0 ? <button className="btn btn-primary btn-sm" onClick={() => setShowNewObject(true)}>New object</button> : undefined} />
        ) : (
          <table className="mac-table">
            <thead><tr><th>Object</th><th>API name</th><th>Fields</th><th /><th aria-label="Actions" /></tr></thead>
            <tbody>
              {filteredObjects.map((o) => (
                <tr key={o.id} className={selected?.id === o.id ? 'selected' : undefined} onClick={() => void loadSelected(o)}>
                  <td><strong>{o.label}</strong></td>
                  <td><code>@{o.apiName}</code></td>
                  <td>{fieldCounts[o.apiName] ?? '—'}</td>
                  <td>
                    {o.isSystem && <Badge>System</Badge>}
                    {o.isDeletable === false && <Badge>Cannot delete</Badge>}
                  </td>
                  <td className="row-actions">
                    <RowMenu items={[
                      { label: 'Open', icon: 'doc', onClick: () => void loadSelected(o) },
                      ...(o.isDeletable !== false
                        ? [{ label: 'Delete object', icon: 'trash' as const, danger: true, onClick: () => void run(deleteObject(o.apiName), 'Object deleted.', async () => { setSelected(null); await refreshObjects() }) }]
                        : []),
                    ]} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>

      {!selected && (
        <div className="card"><EmptyState icon="table" title="Pick an object to see its fields" text="Fields, field sets and records open below." /></div>
      )}

      {selected && (
        <>
          <div className="card">
            <div className="card-head">
              <h2>Fields — {selected.label}</h2>
              <div className="row">
                <SearchField value={fieldQuery} onChange={setFieldQuery} placeholder="Search fields" />
                <button className="btn btn-sm" onClick={() => setShowNewField(true)}><Icon name="plus" size={13} /> Add field</button>
              </div>
            </div>
            {filteredFields.length === 0 ? (
              <EmptyState icon="table" title={fields.length === 0 ? 'No fields yet' : 'No fields match'}
                text={fields.length === 0 ? 'Add the first field to this object.' : undefined} />
            ) : (
              <table className="mac-table plain">
                <thead><tr><th>Field</th><th>API name</th><th>Type</th><th>Flags</th><th aria-label="Actions" /></tr></thead>
                <tbody>
                  {filteredFields.map((f) => (
                    <tr key={f.id}>
                      <td><strong>{f.label}</strong></td>
                      <td><code>@{f.apiName}</code></td>
                      <td>{f.type}</td>
                      <td>
                        {f.required && <Badge>Required</Badge>}
                        {f.unique && <Badge>Unique</Badge>}
                        {f.secret && <Badge tone="amber">Secret</Badge>}
                        {!f.required && !f.unique && !f.secret && <span className="muted">—</span>}
                      </td>
                      <td className="row-actions">
                        <RowMenu items={[
                          { label: 'Rename', icon: 'pencil', onClick: () => setRenameFieldDef(f) },
                          { label: 'Delete field', icon: 'trash', danger: true, onClick: () => setDeleteFieldDef(f) },
                        ]} />
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
            <p className="hint">Delete and rename are refused with a 409 if any app version uses the field — the error names the apps and versions.</p>
          </div>

          <div className="two-col">
            <div className="card">
              <div className="card-head">
                <h2>Field sets</h2>
                <button className="btn btn-sm" onClick={() => setShowNewFieldSet(true)}><Icon name="plus" size={13} /> New field set</button>
              </div>
              {fieldSets.length === 0 ? (
                <EmptyState icon="doc" title="No field sets yet" text="Group fields into a set for a form or list." />
              ) : (
                <table className="mac-table plain">
                  <thead><tr><th>Field set</th><th>Fields</th></tr></thead>
                  <tbody>
                    {fieldSets.map((s) => (
                      <tr key={s.id}><td><strong>{s.label}</strong></td><td>{s.fields.length}</td></tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>

            <div className="card">
              <div className="card-head">
                <h2>Records</h2>
                <button className="btn btn-sm" onClick={() => setShowNewRecord(true)}><Icon name="plus" size={13} /> New record</button>
              </div>
              {records.length === 0 ? (
                <EmptyState icon="inbox" title="No data" text="Empty lists show “No data”, like a normal table." />
              ) : (
                <table className="mac-table plain">
                  <thead><tr><th>Name</th><th>Values</th><th aria-label="Actions" /></tr></thead>
                  <tbody>
                    {records.map((r) => (
                      <tr key={r.id}>
                        <td><strong>{r.name || r.id.slice(0, 8)}</strong></td>
                        <td className="muted small record-values">{summariseValues(r.values)}</td>
                        <td className="row-actions">
                          <RowMenu items={[
                            { label: 'Delete record', icon: 'trash', danger: true, onClick: () => void run(deleteRecord(selected.apiName, r.id), 'Record deleted.', () => loadSelected(selected)) },
                          ]} />
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          </div>
        </>
      )}

      {showNewObject && (
        <NewObjectSheet onClose={() => setShowNewObject(false)} onCreated={async () => { setShowNewObject(false); await refreshObjects() }} />
      )}
      {showNewField && selected && (
        <NewFieldSheet
          objectLabel={selected.label}
          onClose={() => setShowNewField(false)}
          onCreated={async (body) => {
            await run(createField(selected.apiName, body), 'Field created.', async () => { await loadSelected(selected); await refreshObjects() })
            setShowNewField(false)
          }}
        />
      )}
      {showNewFieldSet && selected && (
        <NewFieldSetSheet onClose={() => setShowNewFieldSet(false)} onCreated={async (label) => {
          await run(createFieldSet(selected.apiName, label), 'Field set created.', () => loadSelected(selected))
          setShowNewFieldSet(false)
        }} />
      )}
      {showNewRecord && selected && (
        <NewRecordSheet fields={fields} onClose={() => setShowNewRecord(false)} onCreated={async (values) => {
          await run(createRecord(selected.apiName, values), 'Record created.', () => loadSelected(selected))
          setShowNewRecord(false)
        }} />
      )}
      {renameFieldDef && selected && (
        <RenameFieldSheet field={renameFieldDef} onClose={() => setRenameFieldDef(null)} onSaved={async (label) => {
          await run(renameField(selected.apiName, renameFieldDef.apiName, label), 'Field label changed.', () => loadSelected(selected))
          setRenameFieldDef(null)
        }} />
      )}
      {deleteFieldDef && selected && (
        <Sheet title={`Delete field ${deleteFieldDef.label}?`} subtitle={`@${deleteFieldDef.apiName} on ${selected.label}`} onClose={() => setDeleteFieldDef(null)}>
          <p className="small">If any app version uses this field, the API refuses with a 409 and names the apps.</p>
          <div className="row sheet-actions">
            <button className="btn" onClick={() => setDeleteFieldDef(null)}>Cancel</button>
            <button className="btn btn-danger" onClick={async () => {
              await run(deleteField(selected.apiName, deleteFieldDef.apiName), 'Field deleted.', async () => { await loadSelected(selected); await refreshObjects() })
              setDeleteFieldDef(null)
            }}>Delete field</button>
          </div>
        </Sheet>
      )}
    </div>
  )
}

function summariseValues(values: Record<string, unknown>): string {
  const parts = Object.entries(values).map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`)
  const text = parts.join(', ')
  return text.length > 80 ? `${text.slice(0, 80)}…` : text || '—'
}

function NewObjectSheet({ onClose, onCreated }: { onClose: () => void; onCreated: () => void }) {
  const [label, setLabel] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true); setError('')
    try {
      await createObject(label.trim())
      onCreated()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not create the object.')
    } finally { setBusy(false) }
  }
  return (
    <Sheet title="New object" subtitle="The API name is made from the label automatically." onClose={onClose}>
      <form onSubmit={submit}>
        <label>Object label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Sale Item" required autoFocus /></label>
        {error && <p className="error small">{error}</p>}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Creating…' : 'Create object'}</button>
        </div>
      </form>
    </Sheet>
  )
}

type NewFieldBody = { label: string; type: string; required: boolean; unique: boolean; indexed: boolean; secret: boolean }

function NewFieldSheet({ objectLabel, onClose, onCreated }: {
  objectLabel: string
  onClose: () => void
  onCreated: (body: NewFieldBody) => Promise<void>
}) {
  const [label, setLabel] = useState('')
  const [type, setType] = useState('text')
  const [required, setRequired] = useState(false)
  const [unique, setUnique] = useState(false)
  const [indexed, setIndexed] = useState(false)
  const [secret, setSecret] = useState(false)
  const [busy, setBusy] = useState(false)
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    await onCreated({ label: label.trim(), type, required, unique, indexed, secret })
    setBusy(false)
  }
  return (
    <Sheet title={`Add field — ${objectLabel}`} onClose={onClose}>
      <form onSubmit={submit}>
        <label>Field label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Category" required autoFocus /></label>
        <label>Type
          <select value={type} onChange={(e) => setType(e.target.value)}>
            {FIELD_TYPES.map((t) => <option key={t} value={t}>{t}</option>)}
          </select>
        </label>
        <div className="toggle-rows">
          <div><span>Required</span><Toggle checked={required} onChange={setRequired} label="Required" /></div>
          <div><span>Unique</span><Toggle checked={unique} onChange={setUnique} label="Unique" /></div>
          <div><span>Indexed</span><Toggle checked={indexed} onChange={setIndexed} label="Indexed" /></div>
          <div><span>Secret</span><Toggle checked={secret} onChange={setSecret} label="Secret" /></div>
        </div>
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Adding…' : 'Add field'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function NewFieldSetSheet({ onClose, onCreated }: { onClose: () => void; onCreated: (label: string) => Promise<void> }) {
  const [label, setLabel] = useState('')
  const [busy, setBusy] = useState(false)
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    await onCreated(label.trim())
    setBusy(false)
  }
  return (
    <Sheet title="New field set" onClose={onClose}>
      <form onSubmit={submit}>
        <label>Field set label<input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Till line" required autoFocus /></label>
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Creating…' : 'Create field set'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function NewRecordSheet({ fields, onClose, onCreated }: {
  fields: FieldDef[]
  onClose: () => void
  onCreated: (values: Record<string, unknown>) => Promise<void>
}) {
  const [values, setValues] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)
  const editable = fields.filter((f) => !f.secret)
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    const out: Record<string, unknown> = {}
    for (const f of editable) {
      if (values[f.apiName] !== undefined && values[f.apiName] !== '') out[f.apiName] = values[f.apiName]
    }
    await onCreated(out)
    setBusy(false)
  }
  return (
    <Sheet title="New record" subtitle="One field per row — values are saved under the field's API name." onClose={onClose}>
      <form onSubmit={submit}>
        {editable.length === 0 && <p className="muted small">This object has no fields yet — add a field first.</p>}
        {editable.map((f) => (
          <label key={f.id}>{f.label}
            {f.type === 'picklist' && f.picklistValues ? (
              <select value={values[f.apiName] ?? ''} onChange={(e) => setValues((v) => ({ ...v, [f.apiName]: e.target.value }))}>
                <option value="">Choose…</option>
                {f.picklistValues.map((p) => <option key={p} value={p}>{p}</option>)}
              </select>
            ) : (
              <input
                type={f.type === 'number' || f.type === 'currency' || f.type === 'percent' ? 'number' : f.type === 'date' ? 'date' : f.type === 'datetime' ? 'datetime-local' : f.type === 'email' ? 'email' : f.type === 'url' ? 'url' : 'text'}
                value={values[f.apiName] ?? ''}
                onChange={(e) => setValues((v) => ({ ...v, [f.apiName]: e.target.value }))}
                required={f.required}
              />
            )}
          </label>
        ))}
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy || editable.length === 0}>{busy ? 'Saving…' : 'Save record'}</button>
        </div>
      </form>
    </Sheet>
  )
}

function RenameFieldSheet({ field, onClose, onSaved }: {
  field: FieldDef
  onClose: () => void
  onSaved: (label: string) => Promise<void>
}) {
  const [label, setLabel] = useState(field.label)
  const [busy, setBusy] = useState(false)
  async function submit(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    await onSaved(label.trim())
    setBusy(false)
  }
  return (
    <Sheet title={`Rename ${field.label}`} subtitle="Only the label changes — the API name stays the same." onClose={onClose}>
      <form onSubmit={submit}>
        <label>Field label<input value={label} onChange={(e) => setLabel(e.target.value)} required autoFocus /></label>
        <div className="row sheet-actions">
          <button type="button" className="btn" onClick={onClose}>Cancel</button>
          <button className="btn btn-primary" disabled={busy}>{busy ? 'Saving…' : 'Save'}</button>
        </div>
      </form>
    </Sheet>
  )
}
