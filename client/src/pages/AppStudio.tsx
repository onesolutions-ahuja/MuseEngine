// App Studio page (Module 3) — the drag-drop builder shell.
// In-memory design only: no save/publish API exists yet, so nothing
// here calls the server. Routing is a merge step: App.tsx does not
// yet route to this page (see MERGE-NOTES.md).
import Builder from '../studio/builder/Builder'
import { createEmptyApp } from '../studio/design-model'

export default function AppStudio() {
  return (
    <div className="content" style={{ maxWidth: 'none' }}>
      <h1>App Studio</h1>
      <p className="muted">
        Build an app the VB6 way — drag components onto a page, put them
        inside containers, make a menu bar for navigation. This is a
        design in progress; it is not saved until Save is wired up.
      </p>
      <p>
        <a href="/dashboard">← Back to dashboard</a>
      </p>
      <Builder initialApp={createEmptyApp('My App')} />
    </div>
  )
}
