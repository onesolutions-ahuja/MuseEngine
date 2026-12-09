// App Settings dialog — the step before the builder.
// New app: name, first page name + layout, token lifetime. Save creates
// the app, then the builder opens.
// Existing app: name, landing page (pick one of its pages), token lifetime.
import { useState } from 'react'
import type { Layout, StudioApp } from '../design-model'

export interface AppSettingsValues {
  name: string
  firstPageName: string
  firstPageLayout: Layout
  firstPageWidth?: number
  firstPageHeight?: number
  landingPageId: string
  tokenLifetimeHours: number | null
}

export const TOKEN_OPTIONS: { hours: number; label: string }[] = [
  { hours: 4, label: '4 hours (main app token)' },
  { hours: 24, label: '1 day' },
  { hours: 168, label: '1 week' },
]

function slugify(name: string): string {
  const slug = name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '')
  return slug || 'my-app'
}

interface Props {
  mode: 'new' | 'edit'
  app?: StudioApp
  onCancel: () => void
  onSave: (values: AppSettingsValues) => void
  saving?: boolean
}

export default function AppSettingsDialog({ mode, app, onCancel, onSave, saving }: Props) {
  const [name, setName] = useState(app?.name ?? '')
  const [firstPageName, setFirstPageName] = useState('Home')
  const [firstPageLayout, setFirstPageLayout] = useState<Layout>('desktop')
  const [firstPageWidth, setFirstPageWidth] = useState(1280)
  const [firstPageHeight, setFirstPageHeight] = useState(800)
  const [landingPageId, setLandingPageId] = useState(
    app?.landingPageId ?? app?.pages.find((p) => p.isLandingPage)?.id ?? app?.pages[0]?.id ?? '',
  )
  const [tokenHours, setTokenHours] = useState<string>(
    app?.tokenLifetimeHours ? String(app.tokenLifetimeHours) : '4',
  )

  const canSave = name.trim() !== '' && (mode === 'edit' || firstPageName.trim() !== '')

  return (
    <div className="modal-overlay" role="dialog" aria-modal="true" aria-label={mode === 'new' ? 'New app settings' : 'App settings'} onClick={onCancel}>
      <div className="modal-card" onClick={(e) => e.stopPropagation()}>
        <h2>{mode === 'new' ? 'New app' : 'App settings'}</h2>
        <p className="small muted">
          {mode === 'new'
            ? 'Set up the app first. Save, and the builder opens.'
            : 'Change the app name, its landing page, or how long its login lasts.'}
        </p>

        <label>
          App name
          <input value={name} onChange={(e) => setName(e.target.value)} placeholder="e.g. Till App" autoFocus />
        </label>
        {mode === 'new' && (
          <p className="small muted">Address will be /apps/{slugify(name)}</p>
        )}

        {mode === 'new' ? (
          <>
            <label>
              First page name
              <input value={firstPageName} onChange={(e) => setFirstPageName(e.target.value)} placeholder="Home" />
            </label>
            <label>
              First page layout
              <select value={firstPageLayout} onChange={(e) => setFirstPageLayout(e.target.value as Layout)}>
                <option value="mobile">Mobile — 390 × 844</option>
                <option value="desktop">Desktop — 1280 × 800</option>
                <option value="tablet">Tablet — 820 × 1180</option>
                <option value="custom">Custom size</option>
              </select>
            </label>
            {firstPageLayout === 'custom' && (
              <div className="prop-grid">
                <label>
                  Width (px)
                  <input type="number" value={firstPageWidth} onChange={(e) => setFirstPageWidth(Math.max(200, Number(e.target.value) || 200))} />
                </label>
                <label>
                  Height (px)
                  <input type="number" value={firstPageHeight} onChange={(e) => setFirstPageHeight(Math.max(200, Number(e.target.value) || 200))} />
                </label>
              </div>
            )}
          </>
        ) : (
          <label>
            Landing page — the page the app opens on
            <select value={landingPageId} onChange={(e) => setLandingPageId(e.target.value)}>
              {(app?.pages ?? []).map((p) => (
                <option key={p.id} value={p.id}>{p.name}</option>
              ))}
            </select>
          </label>
        )}

        <label>
          App login lasts
          <select
            value={tokenHours}
            onChange={(e) => setTokenHours(e.target.value)}
          >
            {TOKEN_OPTIONS.map((o) => (
              <option key={o.label} value={String(o.hours)}>
                {o.label}
              </option>
            ))}
          </select>
        </label>

        <div className="modal-actions">
          <button className="btn" onClick={onCancel}>Cancel</button>
          <button
            className="btn btn-primary"
            disabled={!canSave || saving}
            onClick={() =>
              onSave({
                name: name.trim(),
                firstPageName: firstPageName.trim() || 'Home',
                firstPageLayout,
                firstPageWidth: firstPageLayout === 'custom' ? firstPageWidth : undefined,
                firstPageHeight: firstPageLayout === 'custom' ? firstPageHeight : undefined,
                landingPageId,
                tokenLifetimeHours: Number(tokenHours),
              })
            }
          >
            {saving ? 'Saving…' : mode === 'new' ? 'Save & open builder' : 'Save settings'}
          </button>
        </div>
      </div>
    </div>
  )
}
