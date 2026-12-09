// Pages panel: create pages, pick the layout for a page, and choose
// the app's landing page. Exactly one page is the landing page.
import { useState } from 'react'
import type { Layout, StudioApp } from '../design-model'
import { LAYOUT_SIZE } from '../design-model'

interface Props {
  app: StudioApp
  activePageId: string
  onSelectPage: (pageId: string) => void
  onAddPage: (name: string, layout: Layout, width?: number, height?: number) => void
  onDeletePage: (pageId: string) => void
  onSetLanding: (pageId: string) => void
  onLayoutChange: (pageId: string, layout: Layout, width?: number, height?: number) => void
  onOpenPageCode?: (pageId: string) => void
}

const LAYOUT_LABELS: Record<Layout, string> = {
  mobile: 'Mobile',
  desktop: 'Desktop',
  tablet: 'Tablet',
  custom: 'Custom',
}

export default function PagesPanel(props: Props) {
  const { app, activePageId } = props
  const [newName, setNewName] = useState('')
  const [newLayout, setNewLayout] = useState<Layout>('desktop')
  const [newWidth, setNewWidth] = useState(1280)
  const [newHeight, setNewHeight] = useState(800)
  const active = app.pages.find((p) => p.id === activePageId)

  return (
    <aside className="panel pages-panel">
      <h2>Pages</h2>
      <ul className="list">
        {app.pages.map((page) => (
          <li key={page.id} className={page.id === activePageId ? 'page-active' : ''}>
            <button className="link page-name" onClick={() => props.onSelectPage(page.id)}>
              {page.name}
              <span className="tag">{LAYOUT_LABELS[page.layout]}</span>
              {page.isLandingPage && <span className="tag">Landing</span>}
            </button>
            <span className="row">
              {page.id !== activePageId && (
                <button className="btn btn-sm btn-ghost" onClick={() => props.onSelectPage(page.id)}>
                  Open
                </button>
              )}
              <button
                className="btn btn-sm btn-ghost"
                onClick={() => props.onOpenPageCode?.(page.id)}
                title="This page's own code — Load, Activate, Unload — like a VB6 Form"
              >
                Page code
              </button>
              {!page.isLandingPage && (
                <button className="btn btn-sm btn-ghost" onClick={() => props.onSetLanding(page.id)}>
                  Set as landing
                </button>
              )}
              {app.pages.length > 1 && (
                <button
                  className="btn btn-sm btn-ghost btn-danger"
                  onClick={() => props.onDeletePage(page.id)}
                  title="Deletes the page, its components, and all their code — including the page code"
                >
                  Delete
                </button>
              )}
            </span>
          </li>
        ))}
      </ul>

      <h3>Add page</h3>
      <label>
        Page name
        <input
          value={newName}
          onChange={(e) => setNewName(e.target.value)}
          placeholder="e.g. Checkout"
        />
      </label>
      <label>
        Layout
        <select value={newLayout} onChange={(e) => setNewLayout(e.target.value as Layout)}>
          {(Object.keys(LAYOUT_LABELS) as Layout[]).map((l) => (
            <option key={l} value={l}>
              {LAYOUT_LABELS[l]}
              {l !== 'custom' ? ` — ${LAYOUT_SIZE[l].width} × ${LAYOUT_SIZE[l].height}` : ''}
            </option>
          ))}
        </select>
      </label>
      {newLayout === 'custom' && (
        <div className="prop-grid">
          <label>
            Width (px)
            <input type="number" value={newWidth} onChange={(e) => setNewWidth(Math.max(200, Number(e.target.value) || 200))} />
          </label>
          <label>
            Height (px)
            <input type="number" value={newHeight} onChange={(e) => setNewHeight(Math.max(200, Number(e.target.value) || 200))} />
          </label>
        </div>
      )}
      <p className="hint">
        {newLayout === 'custom'
          ? 'Custom size: the canvas will be exactly this size, scaled to fit your screen.'
          : 'The canvas will be this layout size, scaled to fit your screen.'}
      </p>
      <button
        className="btn btn-primary btn-block"
        disabled={newName.trim() === ''}
        onClick={() => {
          props.onAddPage(newName.trim(), newLayout, newLayout === 'custom' ? newWidth : undefined, newLayout === 'custom' ? newHeight : undefined)
          setNewName('')
        }}
      >
        Add page
      </button>

      {active && (
        <>
          <h3>Layout of “{active.name}”</h3>
          <label>
            Layout
            <select
              value={active.layout}
              onChange={(e) => props.onLayoutChange(active.id, e.target.value as Layout)}
            >
              {(Object.keys(LAYOUT_LABELS) as Layout[]).map((l) => (
                <option key={l} value={l}>
                  {LAYOUT_LABELS[l]}
                </option>
              ))}
            </select>
          </label>
          {active.layout === 'custom' && (
            <div className="prop-grid">
              <label>
                Width
                <input
                  type="number"
                  value={active.width}
                  onChange={(e) =>
                    props.onLayoutChange(active.id, 'custom', Math.max(200, Number(e.target.value) || 200), active.height)
                  }
                />
              </label>
              <label>
                Height
                <input
                  type="number"
                  value={active.height}
                  onChange={(e) =>
                    props.onLayoutChange(active.id, 'custom', active.width, Math.max(200, Number(e.target.value) || 200))
                  }
                />
              </label>
            </div>
          )}
          <p className="hint">
            Custom size: the canvas is exactly {active.width} × {active.height} px, scaled to fit your screen.
            Change the numbers above and the canvas changes with them.
          </p>
        </>
      )}
    </aside>
  )
}
