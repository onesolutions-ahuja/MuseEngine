// Events list + code editor panel for the selected component.
// Code is stored per event in the component's `events` map (contract).
// Clearing an event's code removes that event from the map, so an empty
// event is not saved. This panel never calls an API: problems come from
// the `diagnostics` prop (server compile results) plus the local checks
// in diagnostics.ts. The expected server compile API shape is defined
// in MERGE-NOTES.md — do not invent a client call to it here.

import { useMemo, useState } from 'react'
import type {
  ComponentEvents,
  DesignDiagnostic,
  EventName,
  StudioApp,
  StudioComponent,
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

const EVENT_HINTS: Record<EventName, string> = {
  OnClick: 'Runs when the user taps or clicks this.',
  OnLoad: 'Runs when the page opens.',
  OnChange: 'Runs when the value changes.',
  OnSubmit: 'Runs when the form is sent.',
  OnFocus: 'Runs when the user taps into this.',
  OnBlur: 'Runs when the user leaves this.',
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
  component: StudioComponent | null
  diagnostics: DesignDiagnostic[]
  onEventsChange: (componentId: string, events: ComponentEvents) => void
  readOnly?: boolean
}

export function CodeEditorPanel({ app, component, diagnostics, onEventsChange, readOnly }: CodeEditorPanelProps) {
  const [selectedEvent, setSelectedEvent] = useState<EventName>('OnClick')
  const [focusRequest, setFocusRequest] = useState<{ line: number; nonce: number } | null>(null)

  const pageNames = useMemo(() => new Set(app.pages.map((p) => p.name)), [app.pages])

  const serverProblems = useMemo(
    () =>
      component
        ? diagnostics.filter((d) => d.componentId === component.id)
        : [],
    [diagnostics, component],
  )

  if (!component) {
    return (
      <div className="ce-panel ce-panel-empty">
        <p className="ce-empty-title">No component selected</p>
        <p className="ce-empty-text">Select a component on the canvas to write its code.</p>
      </div>
    )
  }

  const localProblemsByEvent = new Map<EventName, ReturnType<typeof checkCode>>()
  for (const ev of ALL_EVENTS) {
    localProblemsByEvent.set(ev, checkCode(component.events[ev] ?? '', pageNames))
  }
  const currentCode = component.events[selectedEvent] ?? ''
  const currentProblems = localProblemsByEvent.get(selectedEvent) ?? []
  const totalLocalProblems = [...localProblemsByEvent.values()].reduce((n, ps) => n + ps.length, 0)

  const setCode = (code: string) => {
    const next: ComponentEvents = { ...component.events }
    if (code.trim() === '') delete next[selectedEvent]
    else next[selectedEvent] = code
    onEventsChange(component.id, next)
  }

  return (
    <div className="ce-panel">
      <header className="ce-header">
        <div>
          <h2 className="ce-title">Code — {component.name}</h2>
          <p className="ce-subtitle">
            {component.type} · VB6-style code · {totalLocalProblems + serverProblems.length} problem
            {totalLocalProblems + serverProblems.length === 1 ? '' : 's'}
          </p>
        </div>
        <span className="ce-badge">C# / VB6 only — never TypeScript</span>
      </header>

      <div className="ce-main">
        <aside className="ce-events" aria-label="Events">
          {ALL_EVENTS.map((ev) => {
            const count = (localProblemsByEvent.get(ev) ?? []).length
            const hasCode = (component.events[ev] ?? '').trim() !== ''
            return (
              <button
                key={ev}
                type="button"
                className={ev === selectedEvent ? 'ce-event ce-event-active' : 'ce-event'}
                onClick={() => setSelectedEvent(ev)}
              >
                <span className="ce-event-name">{ev}</span>
                {hasCode && <span className="ce-event-dot" title="Has code" />}
                {count > 0 && (
                  <span className="ce-event-count" title={`${count} problem${count === 1 ? '' : 's'}`}>
                    {count}
                  </span>
                )}
              </button>
            )
          })}
          <p className="ce-events-note">Code is saved with the app version. Save never blocks; Publish blocks broken links.</p>
        </aside>

        <section className="ce-code-area">
          <div className="ce-event-head">
            <span className="ce-event-title">{selectedEvent}</span>
            <span className="ce-event-hint">{EVENT_HINTS[selectedEvent]}</span>
          </div>
          <CodeEditor
            value={currentCode}
            onChange={setCode}
            problems={currentProblems}
            placeholder={`' ${EVENT_EXAMPLES[selectedEvent]}`}
            readOnly={readOnly}
            label={`${component.name} ${selectedEvent} code`}
            focusRequest={focusRequest}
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
        </section>
      </div>
    </div>
  )
}
