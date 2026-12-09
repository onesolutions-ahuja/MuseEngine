// App Studio builder shell: palette + pages on the left, the canvas
// in the middle, the property panel on the right. The design lives in
// the parent (AppStudio) when `app` is passed in — every edit calls
// onAppChange, so Save/Publish in the parent always see the latest
// design. Without `app` it keeps its own in-memory design, as before.
//
// Double-click a component to write its VB6-style code (CodeEditorPanel).
// A component with a diagnostic (broken link, incomplete formula, code
// error) gets a red shadow, on the canvas and in preview. Preview renders
// through the existing StudioRenderer, not a second renderer.
import { useEffect, useMemo, useRef, useState } from 'react'
import type {
  ComponentEvents,
  ComponentStyle,
  ComponentType,
  DesignDiagnostic,
  Layout,
  StudioApp,
  StudioComponent,
} from '../design-model'
import { createEmptyApp, createEmptyComponent, createEmptyPage, pageSize } from '../design-model'
import { compileStudioCode } from '../../api'
import { CodeEditorPanel } from '../editor/CodeEditorPanel'
import Canvas from './Canvas'
import PagesPanel from './PagesPanel'
import PropertyPanel from './PropertyPanel'
import { absPosition, containerAtPoint } from './geometry'
import { PALETTE, defaultProps } from './palette'
import './builder.css'

interface Props {
  initialApp?: StudioApp
  /** Controlled design from the parent. When set, edits call onAppChange. */
  app?: StudioApp
  onAppChange?: (app: StudioApp) => void
  /** Diagnostics from the last Save (and from compile). Broken components get a red shadow. */
  diagnostics?: DesignDiagnostic[]
  /** Server id of the app being edited, for the compile call. */
  appId?: string
  /** Compile diagnostics, so the parent can show code errors on the canvas too. */
  onCodeDiagnostics?: (diagnostics: DesignDiagnostic[]) => void
  onSave?: () => void
  onPublish?: () => void
  saving?: boolean
  publishing?: boolean
  /** One-line status under the buttons, e.g. "Saved as version 3". */
  saveStatus?: string
}

export default function Builder(props: Props) {
  const controlled = props.app !== undefined
  const [localApp, setLocalApp] = useState<StudioApp>(() => props.initialApp ?? createEmptyApp('My App'))
  const app = controlled ? props.app! : localApp

  function setApp(updater: (a: StudioApp) => StudioApp) {
    if (controlled) {
      props.onAppChange?.(updater(app))
    } else {
      setLocalApp(updater)
    }
  }

  const [activePageId, setActivePageId] = useState<string>(app.pages[0].id)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [preview, setPreview] = useState(false)
  const [codeComponentId, setCodeComponentId] = useState<string | null>(null)
  const [codeDiagnostics, setCodeDiagnostics] = useState<DesignDiagnostic[]>([])
  const codeDiagnosticsRef = useRef<DesignDiagnostic[]>([])

  // A different app loaded: show its landing page, clear the selection.
  useEffect(() => {
    const landing = app.pages.find((p) => p.isLandingPage) ?? app.pages[0]
    setActivePageId(landing.id)
    setSelectedId(null)
    setCodeComponentId(null)
    setPreview(false)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [app.id])

  const page = useMemo(
    () => app.pages.find((p) => p.id === activePageId) ?? app.pages[0],
    [app, activePageId],
  )
  const selected = useMemo(
    () => page.components.find((c) => c.id === selectedId) ?? null,
    [page, selectedId],
  )
  const codeComponent = useMemo(
    () =>
      codeComponentId
        ? (app.pages.flatMap((p) => p.components).find((c) => c.id === codeComponentId) ?? null)
        : null,
    [app, codeComponentId],
  )

  // Server compile, debounced: when the open component's code changes,
  // ask POST /api/studio/compile for each event that has code. It never
  // blocks Save — the result just shows in red in the panel (and, via
  // onCodeDiagnostics, on the canvas).
  const codeEventsJson = codeComponent ? JSON.stringify(codeComponent.events) : ''
  useEffect(() => {
    if (!codeComponent) {
      setCodeDiagnostics([])
      codeDiagnosticsRef.current = []
      return
    }
    const componentId = codeComponent.id
    const events = JSON.parse(codeEventsJson) as Record<string, string>
    const timer = setTimeout(() => {
      void (async () => {
        const all: DesignDiagnostic[] = []
        for (const [event, code] of Object.entries(events)) {
          if (!code || !code.trim()) continue
          try {
            const result = await compileStudioCode(props.appId ?? 'new', componentId, event, code)
            all.push(...result.diagnostics)
          } catch {
            // The editor's local checks still run; a failed compile call
            // is not a reason to block anything.
          }
        }
        setCodeDiagnostics(all)
        const prev = codeDiagnosticsRef.current
        const changed =
          all.length !== prev.length ||
          all.some((d, i) => d.message !== prev[i]?.message || d.code !== prev[i]?.code)
        if (changed) {
          codeDiagnosticsRef.current = all
          props.onCodeDiagnostics?.(all)
        }
      })()
    }, 700)
    return () => clearTimeout(timer)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [codeEventsJson, codeComponent?.id])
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
    if (codeComponentId === id) setCodeComponentId(null)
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

  function openCode(id: string) {
    setSelectedId(id)
    setCodeComponentId(id)
  }

  function handleCodeEventsChange(componentId: string, events: ComponentEvents) {
    updateComponent(componentId, { events })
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
          <button className="btn" aria-pressed={preview} onClick={() => { setPreview((v) => !v); setSelectedId(null) }}>
            {preview ? 'Back to editing' : 'Preview'}
          </button>
          {props.onSave && (
            <button className="btn btn-primary" onClick={props.onSave} disabled={props.saving}>
              {props.saving ? 'Saving…' : 'Save'}
            </button>
          )}
          {props.onPublish && (
            <button className="btn" onClick={props.onPublish} disabled={props.publishing}>
              {props.publishing ? 'Publishing…' : 'Publish'}
            </button>
          )}
        </span>
      </div>
      {props.saveStatus && <p className="small muted" aria-live="polite">{props.saveStatus}</p>}
      {(props.diagnostics ?? []).length > 0 && (
        <div className="card" role="alert">
          <h2>{(props.diagnostics ?? []).length} problem{(props.diagnostics ?? []).length === 1 ? '' : 's'} in this design</h2>
          <p className="small muted">Save still saves. Publish is blocked until these are fixed.</p>
          <ul className="list">
            {(props.diagnostics ?? []).map((d, i) => (
              <li key={i}>
                <strong>{d.kind === 'broken-link' ? 'Broken link' : d.kind === 'incomplete-formula' ? 'Formula' : 'Error'}</strong>
                {' — '}
                {d.message}
              </li>
            ))}
          </ul>
        </div>
      )}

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
            <p className="hint">Drag onto the canvas, or click to add. Double-click a component to write its code.</p>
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
          diagnostics={props.diagnostics ?? []}
          onSelect={setSelectedId}
          onDoubleClick={openCode}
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

      {codeComponent && (
        <div className="panel">
          <div className="row" style={{ justifyContent: 'space-between' }}>
            <span className="small muted">Double-click a component to write its code. Code is saved with the app version.</span>
            <button className="btn btn-ghost btn-sm" onClick={() => setCodeComponentId(null)}>Close code</button>
          </div>
          <CodeEditorPanel
            app={app}
            component={codeComponent}
            diagnostics={codeDiagnostics}
            onEventsChange={handleCodeEventsChange}
          />
        </div>
      )}

      <p className="studio-foot hint">
        Save keeps up to 10 versions (version 0 is protected and can never be deleted). Publish turns the design
        into a real app and blocks broken links. Broken components show a red shadow.
      </p>
      {/* Keep the builder's own PropertyPanel: it edits X/Y, style, props, bindings and per-event code.
          The duplicate client/src/studio/property-panel/ panel was removed — it is not used anywhere. */}
    </div>
  )
}
