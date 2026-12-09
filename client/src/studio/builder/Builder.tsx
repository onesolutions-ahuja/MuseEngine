// App Studio builder shell: palette + pages on the left, the canvas
// in the middle, the property panel on the right. All state lives in
// memory using the frozen design-model types — no API calls. Save and
// Publish are owned by other Module 3 agents; this builder only
// designs. See MERGE-NOTES.md for the save/publish endpoint shape.
import { useMemo, useState } from 'react'
import type { ComponentStyle, ComponentType, Layout, StudioApp, StudioComponent } from '../design-model'
import { createEmptyApp, createEmptyComponent, createEmptyPage, pageSize } from '../design-model'
import Canvas from './Canvas'
import PagesPanel from './PagesPanel'
import PropertyPanel from './PropertyPanel'
import { absPosition, containerAtPoint } from './geometry'
import { PALETTE, defaultProps } from './palette'
import './builder.css'

interface Props {
  initialApp?: StudioApp
}

export default function Builder({ initialApp }: Props) {
  const [app, setApp] = useState<StudioApp>(() => initialApp ?? createEmptyApp('My App'))
  const [activePageId, setActivePageId] = useState<string>(app.pages[0].id)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [preview, setPreview] = useState(false)

  const page = useMemo(
    () => app.pages.find((p) => p.id === activePageId) ?? app.pages[0],
    [app, activePageId],
  )
  const selected = useMemo(
    () => page.components.find((c) => c.id === selectedId) ?? null,
    [page, selectedId],
  )

  function updatePage(pageId: string, fn: (p: typeof page) => typeof page) {
    setApp((a) => ({ ...a, pages: a.pages.map((p) => (p.id === pageId ? fn(p) : p)) }))
  }

  function updateComponent(id: string, patch: Partial<StudioComponent>) {
    updatePage(page.id, (p) => ({
      ...p,
      components: p.components.map((c) => (c.id === id ? { ...c, ...patch } : c)),
    }))
  }

  function updateStyle(id: string, patch: Partial<ComponentStyle>) {
    const comp = page.components.find((c) => c.id === id)
    if (!comp) return
    updateComponent(id, { style: { ...comp.style, ...patch } })
  }

  function addComponent(type: ComponentType, x: number, y: number, parentId: string | null) {
    const comp = createEmptyComponent(type, x, y)
    comp.props = defaultProps(type)
    comp.name = `${type} ${page.components.filter((c) => c.type === type).length + 1}`
    if (parentId) {
      const parent = page.components.find((c) => c.id === parentId)
      if (parent) {
        const abs = absPosition(page.components, parent)
        comp.parentId = parentId
        comp.x = Math.max(0, x - abs.x)
        comp.y = Math.max(0, y - abs.y)
      }
    }
    updatePage(page.id, (p) => ({ ...p, components: [...p.components, comp] }))
    setSelectedId(comp.id)
  }

  function deleteComponent(id: string) {
    // Delete the component and everything nested inside it.
    const doomed = new Set<string>([id])
    let grew = true
    while (grew) {
      grew = false
      for (const c of page.components) {
        if (c.parentId && doomed.has(c.parentId) && !doomed.has(c.id)) {
          doomed.add(c.id)
          grew = true
        }
      }
    }
    updatePage(page.id, (p) => ({ ...p, components: p.components.filter((c) => !doomed.has(c.id)) }))
    setSelectedId(null)
  }

  function handleMoveEnd(id: string, absX: number, absY: number) {
    const comp = page.components.find((c) => c.id === id)
    if (!comp) return
    const container = containerAtPoint(page.components, absX + 4, absY + 4, id)
    if (container) {
      if (comp.parentId !== container.id) {
        const abs = absPosition(page.components, container)
        updateComponent(id, { parentId: container.id, x: Math.max(0, absX - abs.x), y: Math.max(0, absY - abs.y) })
      }
    } else if (comp.parentId !== null) {
      // Dragged out of its container: back to the top level.
      updateComponent(id, { parentId: null, x: Math.max(0, Math.round(absX)), y: Math.max(0, Math.round(absY)) })
    }
  }

  function addPage(name: string, layout: Layout) {
    const p = createEmptyPage(name, layout)
    setApp((a) => ({ ...a, pages: [...a.pages, p] }))
    setActivePageId(p.id)
    setSelectedId(null)
  }

  function deletePage(pageId: string) {
    setApp((a) => {
      const pages = a.pages.filter((p) => p.id !== pageId)
      const removed = a.pages.find((p) => p.id === pageId)
      let landingPageId = a.landingPageId
      if (removed?.isLandingPage && pages.length > 0) {
        landingPageId = pages[0].id
        pages[0] = { ...pages[0], isLandingPage: true }
      }
      return { ...a, pages, landingPageId }
    })
    if (activePageId === pageId) {
      const next = app.pages.find((p) => p.id !== pageId)
      if (next) setActivePageId(next.id)
    }
    setSelectedId(null)
  }

  function setLanding(pageId: string) {
    setApp((a) => ({
      ...a,
      landingPageId: pageId,
      pages: a.pages.map((p) => ({ ...p, isLandingPage: p.id === pageId })),
    }))
  }

  function changeLayout(pageId: string, layout: Layout, width?: number, height?: number) {
    updatePage(pageId, (p) => {
      const size = layout === 'custom' ? { width: width ?? p.width, height: height ?? p.height } : pageSize({ ...p, layout })
      return { ...p, layout, width: size.width, height: size.height }
    })
  }

  // Click-to-add fallback: place at a cascade spot on the canvas.
  function addFromPalette(type: ComponentType) {
    const n = page.components.length
    addComponent(type, 40 + (n % 5) * 24, 40 + (n % 5) * 24, null)
  }

  return (
    <div className="studio">
      <div className="studio-top">
        <label className="studio-name">
          App name
          <input
            value={app.name}
            onChange={(e) => setApp((a) => ({ ...a, name: e.target.value }))}
          />
        </label>
        <span className="small muted">
          {app.pages.length} page{app.pages.length === 1 ? '' : 's'} · {page.components.length} components on this page
        </span>
        <span className="studio-actions">
          <button
            className="btn"
            aria-pressed={preview}
            onClick={() => {
              setPreview((v) => !v)
              setSelectedId(null)
            }}
          >
            {preview ? 'Back to editing' : 'Preview'}
          </button>
        </span>
      </div>

      <div className="studio-main">
        <div className="studio-left">
          <PagesPanel
            app={app}
            activePageId={page.id}
            onSelectPage={(id) => {
              setActivePageId(id)
              setSelectedId(null)
            }}
            onAddPage={addPage}
            onDeletePage={deletePage}
            onSetLanding={setLanding}
            onLayoutChange={changeLayout}
          />
          <aside className="panel palette">
            <h2>Components</h2>
            <p className="hint">Drag onto the canvas, or click to add.</p>
            {PALETTE.map((item) => (
              <div
                key={item.type}
                className="palette-item"
                draggable={!preview}
                onDragStart={(e) => {
                  e.dataTransfer.setData('application/x-studio-type', item.type)
                  e.dataTransfer.effectAllowed = 'copy'
                }}
                onClick={() => {
                  if (!preview) addFromPalette(item.type)
                }}
                title={item.hint}
              >
                <span className="palette-label">{item.label}</span>
                <span className="palette-hint">{item.hint}</span>
              </div>
            ))}
          </aside>
        </div>

        <Canvas
          page={page}
          pages={app.pages}
          selectedId={selectedId}
          preview={preview}
          onSelect={setSelectedId}
          onDropPalette={addComponent}
          onMove={(id, x, y) => updateComponent(id, { x, y })}
          onMoveEnd={handleMoveEnd}
          onResize={(id, width, height) => updateComponent(id, { width, height })}
          onNavigate={(pageId) => {
            setActivePageId(pageId)
            setSelectedId(null)
          }}
        />

        <PropertyPanel
          comp={selected}
          page={page}
          pages={app.pages}
          onChange={(patch) => selected && updateComponent(selected.id, patch)}
          onStyleChange={(patch) => selected && updateStyle(selected.id, patch)}
          onDelete={() => selected && deleteComponent(selected.id)}
        />
      </div>

      <p className="studio-foot hint">
        Design only — nothing is saved yet. Save (max 10 versions, version 0 protected) and Publish are wired at
        merge time; see MERGE-NOTES.md.
      </p>
    </div>
  )
}
