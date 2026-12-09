// Code editor, VB6-style: a popup code window, not a panel buried
// below the builder. Top bar has the two VB6 dropdowns:
//   Object  — (General), the page itself, then every component on
//             that page, grouped by page
//   Event   — for a component: OnClick, OnLoad, OnChange, OnSubmit,
//             OnFocus, OnBlur. For the page: Load, Activate, Unload,
//             Click (VB6 Form_Load, Form_Activate, Form_Unload).
//             For (General): (Declarations) only.
// Picking an object or an event switches the code shown below.
//
// Where the code lives, exactly like VB6:
// - A component's code lives on the component. Delete the component
//   and its code goes with it — there is nothing else to delete.
// - A page's code lives on the page. Delete the page and its page code
//   and all its components' code go with it.
// - (General) / (Declarations) is Dim and Const lines for the page's
//   own code (Load, Activate, Unload, Click). A component's code does
//   not see them: in the published app each component handler runs on
//   its own, and in C# it is its own class — so a component that needs
//   a variable declares it with Dim in its own event.
// Code is stored per event in the component's `events` map (contract),
// and per page in the page's `events` map + `declarations` (contract
// 1.1.0). Clearing an event's code removes that event from the map, so
// an empty event is not saved. This panel never calls an API: problems
// come from the `diagnostics` prop (server compile results) plus the
// local checks in diagnostics.ts.

import { useEffect, useMemo, useState } from 'react'
import type {
  ComponentEvents,
  DesignDiagnostic,
  EventName,
  PageEventName,
  PageEvents,
  StudioApp,
  StudioComponent,
  StudioPage,
} from '../design-model'
import { checkCode } from './diagnostics'
import { CodeEditor } from './CodeEditor'
import './editor.css'

export const ALL_EVENTS: readonly EventName[] = [
  'OnClick',
  'OnLoad',
  'OnChange',
  'OnSubmit',
  'OnFocus',
  'OnBlur',
]

export const PAGE_EVENTS: readonly PageEventName[] = [
  'OnLoad',
  'OnActivate',
  'OnUnload',
  'OnClick',
]

/** What the code window is showing: a component, the page, or (General). */
export type CodeTarget =
  | { kind: 'component'; id: string }
  | { kind: 'page' }
  | { kind: 'general' }

const EVENT_HINTS: Record<EventName, string> = {
  OnClick: 'Runs when the user taps or clicks this.',
  OnLoad: 'Runs when the page opens.',
  OnChange: 'Runs when the value changes.',
  OnSubmit: 'Runs when the form is sent.',
  OnFocus: 'Runs when the user taps into this.',
  OnBlur: 'Runs when the user leaves this.',
}

const PAGE_EVENT_HINTS: Record<PageEventName, string> = {
  OnLoad: 'Runs when this page opens — VB6 Form_Load.',
  OnActivate: 'Runs when this page comes to the front.',
  OnUnload: 'Runs when you leave this page — VB6 Form_Unload.',
  OnClick: 'Runs when the page background is tapped.',
}

const EVENT_EXAMPLES: Record<EventName, string> = {
  OnClick: 'ShowPage "Checkout"',
  OnLoad: 'Set @sale.total = 0',
  OnChange: 'Set @sale.qty = This.Text',
  OnSubmit: 'SaveRecord @sale',
  OnFocus: 'Set This.BorderColor = "#007aff"',
  OnBlur: 'Set This.BorderColor = "transparent"',
}

interface CodeEditorPanelProps {
  app: StudioApp
  /** The page this code window is about (VB6: one form at a time). */
  page: StudioPage
  component: StudioComponent | null
  initialTarget: CodeTarget
  diagnostics: DesignDiagnostic[]
  onEventsChange: (componentId: string, events: ComponentEvents) => void
  onPageEventsChange: (pageId: string, events: PageEvents) => void
  onPageDeclarationsChange: (pageId: string, declarations: string) => void
  /** VB6 Object dropdown: switch to another target in this window. */
  onSelectTarget?: (target: CodeTarget) => void
  readOnly?: boolean
}

export function CodeEditorPanel({
  app,
  page,
  component,
  initialTarget,
  diagnostics,
  onEventsChange,
  onPageEventsChange,
  onPageDeclarationsChange,
  onSelectTarget,
  readOnly,
}: CodeEditorPanelProps) {
  const [target, setTarget] = useState<CodeTarget>(initialTarget)
  const [selectedEvent, setSelectedEvent] = useState<EventName>('OnClick')
  const [selectedPageEvent, setSelectedPageEvent] = useState<PageEventName>('OnLoad')
  const [focusRequest, setFocusRequest] = useState<{ line: number; nonce: number } | null>(null)

  // When the window opens on a different component or page, start fresh.
  useEffect(() => {
    setTarget(initialTarget)
    setSelectedEvent('OnClick')
    setSelectedPageEvent('OnLoad')
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initialTarget.kind, initialTarget.kind === 'component' ? initialTarget.id : '', page.id])

  const pageNames = useMemo(() => new Set(app.pages.map((p) => p.name)), [app.pages])
  const componentNames = useMemo(
    () =>
      new Set(
        app.pages.flatMap((p) =>
          p.components.flatMap((c) => [c.name, c.name.replace(/\s+/g, '')]),
        ),
      ),
    [app.pages],
  )
  const pageComponentNames = useMemo(
    () => page.components.map((c) => c.name),
    [page],
  )
  // Names declared in the page's (General) / (Declarations) section —
  // VB6 lets every event on the page use those, so they are never
  // flagged as undeclared in a component's code.
  const declaredFromDeclarations = useMemo(() => {
    const names = new Set<string>()
    for (const line of (page.declarations ?? '').split('\n')) {
      const dim = line.match(/\bDim\s+([A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*)/i)
      if (dim) for (const n of dim[1].split(',')) names.add(n.trim())
      const con = line.match(/\bConst\s+([A-Za-z_][A-Za-z0-9_]*)/i)
      if (con) names.add(con[1])
    }
    return names
  }, [page.declarations])

  const serverProblems = useMemo(
    () =>
      target.kind === 'component' && component
        ? diagnostics.filter((d) => d.componentId === component.id)
        : diagnostics.filter((d) => d.pageId === page.id && !d.componentId),
    [diagnostics, component, target.kind, page.id],
  )

  // --- The code shown, by target ---
  const targetComponent =
    target.kind === 'component'
      ? page.components.find((c) => c.id === target.id) ?? component ?? null
      : null

  const localProblemsByEvent = new Map<EventName, ReturnType<typeof checkCode>>()
  if (targetComponent) {
    // Component code does NOT see the page's declarations: in the
    // published app each component handler runs on its own, and in C#
    // it is its own class. A component that needs a variable declares
    // it with Dim in its own event. Page code (below) does see them.
    for (const ev of ALL_EVENTS) {
      localProblemsByEvent.set(ev, checkCode(targetComponent.events[ev] ?? '', pageNames, componentNames))
    }
  }
  const localPageProblems = new Map<PageEventName, ReturnType<typeof checkCode>>()
  for (const ev of PAGE_EVENTS) {
    localPageProblems.set(ev, checkCode(page.events?.[ev] ?? '', pageNames, componentNames, declaredFromDeclarations))
  }
  // (Declarations) is checked the same way: a bad Dim shows red here,
  // even when the server is down.
  const declarationProblems = checkCode(page.declarations ?? '', pageNames, componentNames)

  const isGeneral = target.kind === 'general'
  const isPage = target.kind === 'page'
  const title = isGeneral
    ? `(General) — ${page.name}`
    : isPage
      ? `${page.name} (Page)`
      : (targetComponent?.name ?? 'Code')
  const currentCode = isGeneral
    ? (page.declarations ?? '')
    : isPage
      ? (page.events?.[selectedPageEvent] ?? '')
      : (targetComponent?.events[selectedEvent] ?? '')
  const currentProblems = isGeneral
    ? declarationProblems
    : isPage
      ? (localPageProblems.get(selectedPageEvent) ?? [])
      : (localProblemsByEvent.get(selectedEvent) ?? [])
  const totalLocalProblems =
    [...localProblemsByEvent.values()].reduce((n, ps) => n + ps.length, 0) +
    [...localPageProblems.values()].reduce((n, ps) => n + ps.length, 0) +
    declarationProblems.length

  const setCode = (code: string) => {
    if (isGeneral) {
      onPageDeclarationsChange(page.id, code)
      return
    }
    if (isPage) {
      const next: PageEvents = { ...(page.events ?? {}) }
      if (code.trim() === '') delete next[selectedPageEvent]
      else next[selectedPageEvent] = code
      onPageEventsChange(page.id, next)
      return
    }
    if (!targetComponent) return
    const next: ComponentEvents = { ...targetComponent.events }
    if (code.trim() === '') delete next[selectedEvent]
    else next[selectedEvent] = code
    onEventsChange(targetComponent.id, next)
  }

  const switchTarget = (next: CodeTarget) => {
    setTarget(next)
    onSelectTarget?.(next)
  }

  const objectValue =
    target.kind === 'general' ? 'general' : target.kind === 'page' ? 'page' : target.id

  return (
    <div className="ce-panel">
      <header className="ce-header">
        <div>
          <h2 className="ce-title">Code — {title}</h2>
          <p className="ce-subtitle">
            {isGeneral
              ? 'Declarations for this page’s own code · the page’s Load, Activate, Unload and Click can use these variables'
              : isPage
                ? 'Page code · VB6 Form code — runs when the page opens, comes to the front, or closes'
                : `${targetComponent?.type ?? ''} · VB6-style code · ${totalLocalProblems + serverProblems.length} problem${totalLocalProblems + serverProblems.length === 1 ? '' : 's'}`}
          </p>
        </div>
        <span className="ce-badge">C# / VB6 only — never TypeScript</span>
      </header>

      {/* VB6 top bars: Object on the left, Event on the right. */}
      <div className="ce-topbars" role="group" aria-label="Code window: pick an object and an event">
        <label className="ce-topbar">
          Object
          <select
            value={objectValue}
            onChange={(e) => {
              const v = e.target.value
              if (v === 'general') switchTarget({ kind: 'general' })
              else if (v === 'page') switchTarget({ kind: 'page' })
              else switchTarget({ kind: 'component', id: v })
            }}
            aria-label="Object — pick (General), the page, or a component"
          >
            <option value="general">(General) — Declarations</option>
            <option value="page">{page.name} (Page)</option>
            <optgroup label={page.name}>
              {page.components.map((c) => (
                <option key={c.id} value={c.id}>
                  {c.name} ({c.type})
                </option>
              ))}
            </optgroup>
          </select>
        </label>
        <label className="ce-topbar">
          {isGeneral ? 'Procedure' : 'Event'}
          {isGeneral ? (
            <select value="(Declarations)" aria-label="Procedure — Declarations" disabled>
              <option>(Declarations)</option>
            </select>
          ) : isPage ? (
            <select
              value={selectedPageEvent}
              onChange={(e) => setSelectedPageEvent(e.target.value as PageEventName)}
              aria-label="Event — pick a page event"
            >
              {PAGE_EVENTS.map((ev) => {
                const hasCode = (page.events?.[ev] ?? '').trim() !== ''
                const count = (localPageProblems.get(ev) ?? []).length
                return (
                  <option key={ev} value={ev}>
                    {ev}{hasCode ? ' •' : ''}{count > 0 ? ` (${count} problem${count === 1 ? '' : 's'})` : ''}
                  </option>
                )
              })}
            </select>
          ) : (
            <select
              value={selectedEvent}
              onChange={(e) => setSelectedEvent(e.target.value as EventName)}
              aria-label="Event — pick an event"
            >
              {ALL_EVENTS.map((ev) => {
                const hasCode = (targetComponent?.events[ev] ?? '').trim() !== ''
                const count = (localProblemsByEvent.get(ev) ?? []).length
                return (
                  <option key={ev} value={ev}>
                    {ev}{hasCode ? ' •' : ''}{count > 0 ? ` (${count} problem${count === 1 ? '' : 's'})` : ''}
                  </option>
                )
              })}
            </select>
          )}
        </label>
      </div>

      <div className="ce-main">
        <section className="ce-code-area">
          <div className="ce-event-head">
            <span className="ce-event-title">
              {isGeneral
                ? `${page.name} — (Declarations)`
                : isPage
                  ? `${page.name} — ${selectedPageEvent}`
                  : `${targetComponent?.name ?? ''} — ${selectedEvent}`}
            </span>
            <span className="ce-event-hint">
              {isGeneral
                ? 'Dim and Const lines for the whole page, e.g. Dim Total As Integer'
                : isPage
                  ? PAGE_EVENT_HINTS[selectedPageEvent]
                  : EVENT_HINTS[selectedEvent]}
            </span>
          </div>
          <CodeEditor
            value={currentCode}
            onChange={setCode}
            problems={currentProblems}
            placeholder={
              isGeneral
                ? `' Dim Total As Integer\n' Const VatRate = 0.2`
                : isPage
                  ? `' Runs when the page opens`
                  : `' ${EVENT_EXAMPLES[selectedEvent]}`
            }
            readOnly={readOnly}
            label={`${title} code`}
            focusRequest={focusRequest}
            componentNames={pageComponentNames}
            pageNames={[...pageNames]}
          />
          <div className="ce-problems" aria-live="polite">
            {currentProblems.length === 0 && serverProblems.length === 0 && (
              <p className="ce-problems-ok">No problems in this code.</p>
            )}
            {currentProblems.map((p, i) => (
              <button
                key={`local-${i}`}
                type="button"
                className="ce-problem"
                onClick={() => setFocusRequest({ line: p.line, nonce: Date.now() })}
                title="Tap to go to this line"
              >
                <span className="ce-problem-line">Line {p.line}</span>
                <span>{p.message}</span>
              </button>
            ))}
            {serverProblems.map((d, i) => (
              <p key={`server-${i}`} className="ce-problem ce-problem-server">
                <span className="ce-problem-line">
                  {d.kind === 'broken-link' ? 'Broken link' : d.kind === 'incomplete-formula' ? 'Formula' : 'Error'}
                </span>
                <span>
                  {d.message} <span className="ce-problem-code">({d.code})</span>
                </span>
              </p>
            ))}
          </div>
          <p className="ce-events-note">
            {isPage || isGeneral
              ? 'Page code is saved with the app version. Deleting this page deletes its page code and all its components’ code.'
              : 'Code is saved with the app version. Deleting this component deletes its code too. Save never blocks; Publish blocks broken links.'}
          </p>
        </section>
      </div>
    </div>
  )
}
