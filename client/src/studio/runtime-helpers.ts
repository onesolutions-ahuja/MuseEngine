// Runtime helpers for published apps (Module 3 App Studio).
// The code-to-TypeScript converter emits calls to these three helpers,
// in exactly these shapes (see the TS converter's MERGE-NOTES):
//   resolveData(path)   — one @ path, e.g. @sale.item.categoryname
//   navigateTo(pageName) — go to another page of the same published app
//   showMessage(message) — the browser form of MsgBox
//
// resolveData is real: it calls POST /api/studio/resolve with the
// platform token (the published app is launched from the App Switcher
// using the main login). navigateTo hands the page name to the
// published-app renderer, which registers itself with
// registerPageNavigator when it starts; until a renderer registers,
// the call is a warning, not a silent no-op. showMessage shows the
// message in the browser; a renderer may replace it with its own
// dialog later.
import { api } from '../api'

export async function resolveData(path: string): Promise<unknown> {
  const data = await api<{ path: string; value: unknown }>('/api/studio/resolve', {
    method: 'POST',
    body: JSON.stringify({ path }),
  })
  return data.value
}

let pageNavigator: ((pageName: string) => void) | null = null

export function registerPageNavigator(navigate: (pageName: string) => void): void {
  pageNavigator = navigate
}

export function navigateTo(pageName: string): void {
  if (pageNavigator) {
    pageNavigator(pageName)
    return
  }
  console.warn(`navigateTo('${pageName}'): no page navigator registered yet.`)
}

export function showMessage(message: string): void {
  window.alert(message)
}
