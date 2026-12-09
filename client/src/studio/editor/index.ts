// VB6-style code editor UI for Module 3 App Studio.
// Import CodeEditorPanel in the Studio shell and render it beside the
// canvas, passing the selected component, the whole app (for page names),
// the server diagnostics, and an onEventsChange handler that writes the
// updated events map back into the design (see MERGE-NOTES.md).
export { CodeEditorPanel, ALL_EVENTS } from './CodeEditorPanel'
export { CodeEditor } from './CodeEditor'
export { checkCode, isWellFormedBinding, problemLines } from './diagnostics'
export type { LocalProblem, LocalProblemKind } from './diagnostics'
