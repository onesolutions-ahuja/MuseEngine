// Shared macOS-style pieces: grey inline-SVG icons, toggle switches,
// search field, sheet (modal), row-action menu, badges, empty states
// and page headers. Light theme only, system font, 13px text.
// Nothing here invents data — every list comes from a real API call.
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { getLandingApp, listSwitcherApps, setLandingApp, type SwitcherApp } from '../api'

// Grey line icons, drawn with simple shapes (no colour, no emoji).
const PATHS: Record<string, ReactNode> = {
  grid: (<><rect x="3" y="3" width="7" height="7" rx="1.5" /><rect x="14" y="3" width="7" height="7" rx="1.5" /><rect x="3" y="14" width="7" height="7" rx="1.5" /><rect x="14" y="14" width="7" height="7" rx="1.5" /></>),
  building: (<><rect x="4" y="3" width="16" height="18" rx="1" /><path d="M9 7h2M13 7h2M9 11h2M13 11h2M9 15h2M13 15h2M10 21v-3h4v3" /></>),
  users: (<><circle cx="9" cy="8" r="3.5" /><path d="M2.5 20c.8-3.5 3.4-5 6.5-5s5.7 1.5 6.5 5" /><circle cx="17" cy="9" r="2.5" /><path d="M16.5 14.6c2.3.3 4.2 1.6 5 4.4" /></>),
  table: (<><rect x="3" y="4" width="18" height="16" rx="2" /><path d="M3 9h18M3 14h18M9 9v11M15 9v11" /></>),
  gear: (<><circle cx="12" cy="12" r="3.2" /><path d="M12 2.8v3M12 18.2v3M2.8 12h3M18.2 12h3M5.5 5.5l2.1 2.1M16.4 16.4l2.1 2.1M18.5 5.5l-2.1 2.1M7.6 16.4l-2.1 2.1" /></>),
  bag: (<><path d="M5 8h14l-1.2 12.2a1.5 1.5 0 0 1-1.5 1.3H7.7a1.5 1.5 0 0 1-1.5-1.3L5 8z" /><path d="M8.5 10V6.5a3.5 3.5 0 0 1 7 0V10" /></>),
  apps: (<><rect x="3" y="3" width="8" height="8" rx="2" /><rect x="13" y="3" width="8" height="8" rx="2" /><rect x="3" y="13" width="8" height="8" rx="2" /><path d="M17 13v8M13 17h8" /></>),
  key: (<><circle cx="8" cy="15" r="4.5" /><path d="M11.5 11.5 20 3M16 5l2.5 2.5M13.5 7.5 16 10" /></>),
  window: (<><rect x="3" y="4" width="18" height="16" rx="2" /><path d="M3 9h18M6 6.5h.01M9 6.5h.01" /></>),
  search: (<><circle cx="11" cy="11" r="6.5" /><path d="m16 16 5 5" /></>),
  plus: (<path d="M12 5v14M5 12h14" />),
  x: (<path d="M6 6l12 12M18 6 6 18" />),
  check: (<path d="m4.5 12.5 5 5 10-11" />),
  launch: (<><path d="M14 4h6v6M20 4 11 13M9 5H5a1 1 0 0 0-1 1v13a1 1 0 0 0 1 1h13a1 1 0 0 0 1-1v-4" /></>),
  dots: (<><circle cx="5" cy="12" r="1.4" fill="currentColor" stroke="none" /><circle cx="12" cy="12" r="1.4" fill="currentColor" stroke="none" /><circle cx="19" cy="12" r="1.4" fill="currentColor" stroke="none" /></>),
  pencil: (<><path d="M4 20h4L20.5 7.5a2.1 2.1 0 0 0-3-3L5 17v3z" /><path d="m14.5 6.5 3 3" /></>),
  trash: (<><path d="M4 7h16M9 7V5a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2M6.5 7l1 13h9l1-13" /></>),
  refresh: (<><path d="M20 12a8 8 0 1 1-2.3-5.6M20 3v5h-5" /></>),
  lock: (<><rect x="5" y="11" width="14" height="9" rx="2" /><path d="M8 11V8a4 4 0 0 1 8 0v3" /></>),
  doc: (<><path d="M6 2.5h8L19 8v13.5H6z" /><path d="M13.5 2.5V8H19" /></>),
  inbox: (<><path d="M3 13.5 5.5 4h13L21 13.5V19a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 19z" /><path d="M3 13.5h6l1.5 2h3l1.5-2h6" /></>),
  logo: (<><rect x="3" y="3" width="18" height="18" rx="5" /><path d="M8 16V8.5h2.4L12 13l1.6-4.5H16V16" /></>),
}

export type IconName = keyof typeof PATHS

export function Icon({ name, size = 16 }: { name: IconName; size?: number }) {
  return (
    <svg className="mac-icon" width={size} height={size} viewBox="0 0 24 24" fill="none"
      stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      {PATHS[name]}
    </svg>
  )
}

// macOS switch: a real button, keyboard accessible.
export function Toggle({ checked, onChange, label, disabled }: {
  checked: boolean
  onChange: (next: boolean) => void
  label: string
  disabled?: boolean
}) {
  return (
    <button type="button" role="switch" aria-checked={checked} aria-label={label}
      className={checked ? 'toggle on' : 'toggle'} disabled={disabled}
      onClick={() => onChange(!checked)}>
      <span className="toggle-knob" />
    </button>
  )
}

export function SearchField({ value, onChange, placeholder }: {
  value: string
  onChange: (v: string) => void
  placeholder?: string
}) {
  return (
    <label className="search-field">
      <Icon name="search" size={14} />
      <input type="search" value={value} placeholder={placeholder ?? 'Search'}
        onChange={(e) => onChange(e.target.value)} aria-label={placeholder ?? 'Search'} />
      {value && (
        <button type="button" className="search-clear" aria-label="Clear search" onClick={() => onChange('')}>
          <Icon name="x" size={12} />
        </button>
      )}
    </label>
  )
}

export function Badge({ tone, children }: { tone?: 'grey' | 'blue' | 'green' | 'red' | 'amber'; children: ReactNode }) {
  return <span className={`badge ${tone ?? 'grey'}`}>{children}</span>
}

export function EmptyState({ icon, title, text, action }: {
  icon: IconName
  title: string
  text?: string
  action?: ReactNode
}) {
  return (
    <div className="empty-state">
      <span className="empty-icon"><Icon name={icon} size={26} /></span>
      <strong>{title}</strong>
      {text && <p className="muted">{text}</p>}
      {action}
    </div>
  )
}

export function Notice({ kind, text, onDismiss }: { kind: 'ok' | 'error' | ''; text: string; onDismiss?: () => void }) {
  if (!text) return null
  return (
    <div className={`notice ${kind}`}>
      <span>{text}</span>
      {onDismiss && <button type="button" className="icon-btn" aria-label="Dismiss" onClick={onDismiss}><Icon name="x" size={13} /></button>}
    </div>
  )
}

export function PageHeader({ title, subtitle, actions, search }: {
  title: string
  subtitle?: string
  actions?: ReactNode
  search?: ReactNode
}) {
  return (
    <div className="page-header">
      <div>
        <h1>{title}</h1>
        {subtitle && <p className="muted page-subtitle">{subtitle}</p>}
      </div>
      <div className="page-header-right">
        {search}
        {actions}
      </div>
    </div>
  )
}

// Sheet: a centred macOS-style modal. Closes on Escape or backdrop click.
export function Sheet({ title, subtitle, onClose, children, wide }: {
  title: string
  subtitle?: string
  onClose: () => void
  children: ReactNode
  wide?: boolean
}) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onClose])
  return (
    <div className="sheet-backdrop" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose() }}>
      <div className={wide ? 'sheet wide' : 'sheet'} role="dialog" aria-modal="true" aria-label={title}>
        <div className="sheet-head">
          <div>
            <h2>{title}</h2>
            {subtitle && <p className="muted small">{subtitle}</p>}
          </div>
          <button type="button" className="icon-btn" aria-label="Close" onClick={onClose}><Icon name="x" size={15} /></button>
        </div>
        <div className="sheet-body">{children}</div>
      </div>
    </div>
  )
}

// Row action menu: the "•••" button at the end of a table row.
export function RowMenu({ items }: { items: { label: string; icon?: IconName; danger?: boolean; onClick: () => void }[] }) {
  const [open, setOpen] = useState(false)
  const ref = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!open) return
    const onDoc = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) setOpen(false)
    }
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') setOpen(false) }
    document.addEventListener('mousedown', onDoc)
    window.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('mousedown', onDoc)
      window.removeEventListener('keydown', onKey)
    }
  }, [open ])
  return (
    <div className="row-menu" ref={ref}>
      <button type="button" className="icon-btn" aria-label="Row actions" aria-haspopup="menu"
        onClick={() => setOpen((v) => !v)}>
        <Icon name="dots" size={16} />
      </button>
      {open && (
        <div className="menu-pop" role="menu">
          {items.map((item) => (
            <button key={item.label} type="button" role="menuitem"
              className={item.danger ? 'menu-item danger' : 'menu-item'}
              onClick={() => { setOpen(false); item.onClick() }}>
              {item.icon && <Icon name={item.icon} size={14} />}
              {item.label}
            </button>
          ))}
        </div>
      )}
    </div>
  )
}

// Landing app picker, shared by Users & Permissions and App Switcher.
// The list is real (GET /api/apps); the value is saved with the real
// PUT /api/security/me/landing-app. "Setup page" means no landing app.
export function LandingAppPicker({ onSaved }: { onSaved?: () => void }) {
  const [apps, setApps] = useState<SwitcherApp[]>([])
  const [value, setValue] = useState('')
  const [busy, setBusy] = useState(false)
  const [msg, setMsg] = useState('')
  const [loaded, setLoaded] = useState(false)

  useEffect(() => {
    Promise.all([listSwitcherApps(), getLandingApp()])
      .then(([list, landing]) => {
        setApps(list)
        setValue(landing.landingAppId ?? '')
      })
      .catch(() => setApps([]))
      .finally(() => setLoaded(true))
  }, [])

  async function save(e: React.FormEvent) {
    e.preventDefault()
    setBusy(true)
    setMsg('')
    try {
      await setLandingApp(value || null)
      setMsg('Landing app saved.')
      onSaved?.()
    } catch (err) {
      setMsg(err instanceof Error ? err.message : 'That did not work.')
    } finally {
      setBusy(false)
    }
  }

  if (!loaded) return <p className="muted small">Loading apps…</p>
  return (
    <form onSubmit={save}>
      <label>
        Open this app right after login
        <select value={value} onChange={(e) => setValue(e.target.value)}>
          <option value="">Setup page (no landing app)</option>
          {apps.map((a) => (
            <option key={a.id} value={a.id}>{a.label}</option>
          ))}
        </select>
      </label>
      {apps.length === 0 && (
        <p className="hint">No published apps yet, so the setup page is the only choice.</p>
      )}
      <div className="row">
        <button className="btn btn-primary btn-sm" disabled={busy}>Save landing app</button>
        {msg && <span className="small muted">{msg}</span>}
      </div>
    </form>
  )
}

export function shortId(id: string | null | undefined): string {
  if (!id) return '—'
  return id.length > 13 ? `${id.slice(0, 8)}…` : id
}

export function fmtDate(iso: string | null | undefined): string {
  if (!iso) return '—'
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' })
}

export function tokenLifetime(seconds: number | null | undefined): string {
  if (seconds == null) return '—'
  if (seconds % 86400 === 0) return `${seconds / 86400} day${seconds === 86400 ? '' : 's'}`
  if (seconds % 3600 === 0) return `${seconds / 3600} hour${seconds === 3600 ? '' : 's'}`
  return `${seconds}s`
}
