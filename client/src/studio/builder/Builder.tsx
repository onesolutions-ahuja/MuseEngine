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
  PageEvents,
  StudioApp,
  StudioComponent,
} from '../design-model'
import { createEmptyApp, createEmptyComponent, createEmptyPage, pageSize } from '../design-model'
import { compileStudioCode } from '../../api'
import { CodeEditorPanel, type CodeTarget } from '../editor/CodeEditorPanel'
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
  // VB6 code window target: a component, the page, or (General).
  // The window is about one page at a time (VB6: one form at a time).
  const [codeTarget, setCodeTarget] = useState<CodeTarget | null>(null)
  const [codePageId, setCodePageId] = useState<string | null>(null)
  const [codeDiagnostics, setCodeDiagnostics] = useState<DesignDiagnostic[]>([])
  const codeDiagnosticsRef = useRef<DesignDiagnostic[]>([])

  // A different app loaded: show its landing page, clear the selection.
  useEffect(() => {
    const landing = app.pages.find((p) => p.isLandingPage) ?? app.pages[0]
    setActivePageId(landing.id)
    setSelectedId(null)
    setCodeTarget(null)
    setCodePageId(null)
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
  const codePage = useMemo(
    () => (codePageId ? (app.pages.find((p) => p.id === codePageId) ?? page) : page),
    [app, codePageId, page],
  )
  const codeComponent = useMemo(
    () =>
      codeTarget?.kind === 'component'
        ? (codePage.components.find((c) => c.id === codeTarget.id) ?? null)
        : null,
    [codePage, codeTarget],
  )

  // Server compile, debounced: when the open code changes, ask
  // POST /api/studio/compile for each event that has code — the
  // component's events, and the page's own events when the window is
  // on the page. (Declarations are checked locally only: they are not
  // one event.) It never blocks Save — the result just shows in red
  // in the panel (and, via onCodeDiagnostics, on the canvas).
  const codeEventsJson = JSON.stringify({
    component: codeComponent?.events ?? {},
    page: codePage.events ?? {},
  })
  useEffect(() => {
    // Only while the code window is open — otherwise every builder
    // edit would re-compile the whole page.
    if (!codeTarget) {
      setCodeDiagnostics([])
      codeDiagnosticsRef.current = []
      return
    }
    const parsed = JSON.parse(codeEventsJson) as { component: Record<string, string>; page: Record<string, string> }
    // Page and component events are compiled separately: a page and a
    // component can both have an OnLoad, and only the page's code may
    // use the page's (General)/(Declarations) variables.
    const jobs: { event: string; code: string; id: string; declarations?: string }[] = []
    for (const [event, code] of Object.entries(parsed.page)) {
      if (code?.trim()) jobs.push({ event, code, id: codePage.id, declarations: codePage.declarations ?? '' })
    }
    for (const [event, code] of Object.entries(parsed.component)) {
      if (code?.trim()) jobs.push({ event, code, id: codeComponent?.id ?? codePage.id })
    }
    if (jobs.length === 0) {
      setCodeDiagnostics([])
      codeDiagnosticsRef.current = []
      return
    }
    const timer = setTimeout(() => {
      void (async () => {
        const all: DesignDiagnostic[] = []
        for (const job of jobs) {
          try {
            const result = await compileStudioCode(props.appId ?? 'new', job.id, job.event, job.code, job.declarations)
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
  }, [codeEventsJson, codeComponent?.id, codePage.id, codeTarget])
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
    // VB6 names have no spaces: Button1, Text1, MenuBar1 — not
    // "button 1". Code refers to a component by this name.
    const baseName =
      type === 'menubar' ? 'MenuBar' : type === 'menuitem' ? 'MenuItem' : type.charAt(0).toUpperCase() + type.slice(1)
    comp.name = `${baseName}${page.components.filter((c) => c.type === type).length + 1}`
    // A new component must look like what it is, in Design AND in
    // Preview (both read comp.style, so these defaults show in both).
    // The old transparent default made a new button invisible in
    // Preview while Design painted it blue with its own CSS.
    switch (type) {
      case 'button':
        comp.style = { ...comp.style, backgroundColor: '#007aff', color: '#ffffff', borderRadius: 8 }
        break
      case 'input':
        comp.style = { ...comp.style, backgroundColor: '#ffffff', borderColor: '#d2d2d7', borderWidth: 1, borderRadius: 8 }
        break
      case 'list':
      case 'table':
      case 'menubar':
        comp.style = { ...comp.style, backgroundColor: '#ffffff', borderColor: '#e5e5ea', borderWidth: 1, borderRadius: 8 }
        break
      case 'container':
        comp.style = { ...comp.style, backgroundColor: '#f5f5f7', borderColor: '#e5e5ea', borderWidth: 1, borderRadius: 8 }
        break
      default:
        break
    }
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
    if (codeTarget?.kind === 'component' && codeTarget.id === id) setCodeTarget(null)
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

  function addPage(name: string, layout: Layout, width?: number, height?: number) {
    const p = createEmptyPage(name, layout)
    if (layout === 'custom') {
      p.width = Math.max(200, width ?? 1280)
      p.height = Math.max(200, height ?? 800)
    }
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
    // A component's code lives on the component: deleting the
    // component deletes its code, so there is nothing else to clean up.
    setCodePageId(page.id)
    setCodeTarget({ kind: 'component', id })
  }

  function openPageCode(pageId: string, target: CodeTarget = { kind: 'page' }) {
    setActivePageId(pageId)
    setCodePageId(pageId)
    setCodeTarget(target)
  }

  function handleCodeEventsChange(componentId: string, events: ComponentEvents) {
    updateComponent(componentId, { events })
  }

  function handlePageEventsChange(pageId: string, events: PageEvents) {
    updatePage(pageId, (p) => ({ ...p, events }))
  }

  function handlePageDeclarationsChange(pageId: string, declarations: string) {
    updatePage(pageId, (p) => ({ ...p, declarations }))
  }

  return (
    <div className="studio">
      <div className="studio-top">
        {/* The app is already chosen on the My Apps screen, and its
            name is changed in App Settings — not typed again here.
            Pages belong to this app; there is no app dropdown here. */}
        <span className="studio-name" title={app.name}>{app.name}</span>
        <span className="small muted">
          {app.pages.length} page{app.pages.length === 1 ? '' : 's'} · {page.components.length} components on this page
        </span>
        <span className="studio-actions">
          {selected && (
            <button className="btn" onClick={() => openCode(selected.id)}>
              Write code
            </button>
          )}
          <button className="btn" onClick={() => openPageCode(page.id)} title="This page's own code — Load, Activate, Unload — like a VB6 Form">
            Page code
          </button>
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
          {/* Components FIRST, at the top — the old layout buried them
              below Pages, so you had to scroll to find how to add
              anything to the canvas. */}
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
            onOpenPageCode={(pageId) => openPageCode(pageId)}
          />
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

      {/* VB6 code window: a popup in the middle of the screen, not a
          panel buried below the builder. Double-click (or Write code)
          opens a component's code; Page code opens the page's own code.
          Esc or Close shuts it. */}
      {codeTarget && (
        <div
          className="code-modal-overlay"
          role="dialog"
          aria-modal="true"
          aria-label={`Code for ${codePage.name}`}
          onClick={() => setCodeTarget(null)}
          onKeyDown={(e) => {
            if (e.key === 'Escape') setCodeTarget(null)
          }}
        >
          <div className="code-modal" onClick={(e) => e.stopPropagation()}>
            <div className="row" style={{ justifyContent: 'flex-end', marginBottom: 8 }}>
              <button className="btn btn-ghost btn-sm" onClick={() => setCodeTarget(null)}>Close code ✕</button>
            </div>
            <CodeEditorPanel
              app={app}
              page={codePage}
              component={codeComponent}
              initialTarget={codeTarget}
              diagnostics={codeDiagnostics}
              onEventsChange={handleCodeEventsChange}
              onPageEventsChange={handlePageEventsChange}
              onPageDeclarationsChange={handlePageDeclarationsChange}
              onSelectTarget={(t) => setCodeTarget(t)}
            />
          </div>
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
