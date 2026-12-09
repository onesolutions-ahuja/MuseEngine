// ============================================================================
// FROZEN SHARED CONTRACT — Module 3 App Studio design model
// Version: 1.1.0 — page code added 2026-12-09 (VB6 Form code: page events
// + (General) Declarations). Everything in 1.0.0 is unchanged; pages may
// now also carry `events` and `declarations` (both optional, so old saved
// designs still load). The C# mirror in
// src/Modules/Studio/Converter/CSharp/StudioDesign.cs must match.
// ----------------------------------------------------------------------------
// This file is the single shared contract for all 7 Module 3 agents.
// It is copied byte-for-byte into every agent copy at
// client/src/studio/design-model.ts. No agent may change it.
// If you need a change, do NOT edit it: list the exact change you need
// in MERGE-NOTES.md at the root of your copy, and the merge step decides.
// ----------------------------------------------------------------------------
// Rules the contract encodes (from Vishal, 2026-12-09):
// - VB6 concept, modern React components. Drag-drop, nested components,
//   pages, a coding module, a property panel to set X and Y manually.
// - 4 layouts: mobile, desktop, tablet, custom. If a layout is designed,
//   load that layout, else fit to the screen size.
// - Save saves a version, max 10 versions, version 0 is protected.
//   Publish blocks broken links; Save never blocks.
// - Menubar is a component the user makes; click works for navigation.
//   No preset navigation.
// - Data binding uses @, e.g. @sale.item.categoryname, @tenant.logo,
//   @credential.uber. Reserved roots: tenant, credential.
// - Empty list shows "No data".
// - User writes C# / VB6-style code only. Never TypeScript.
// - Forbidden in user code: Declare, CreateObject, Shell, file I/O,
//   GoTo, reflection, raw SQL, raw HTTP.
// - Main platform token: 4 hours. Per-app token can be set in App
//   Manager, e.g. 1 day, and that app uses that token.
// - Images: refer to the assets library URL or an object field such as
//   user.photo. Never save images in the app folder.
// ============================================================================

/** The four page layouts. `custom` uses the page's own width/height. */
export type Layout = 'mobile' | 'desktop' | 'tablet' | 'custom'

/** Canvas size in px for each designed layout. */
export const LAYOUT_SIZE: Record<Exclude<Layout, 'custom'>, { width: number; height: number }> = {
  mobile: { width: 390, height: 844 },
  desktop: { width: 1280, height: 800 },
  tablet: { width: 820, height: 1180 },
}

/** Component types in the library. `menubar` is a user-made component. */
export type ComponentType =
  | 'button'
  | 'text'
  | 'input'
  | 'list'
  | 'table'
  | 'image'
  | 'menubar'
  | 'menuitem'
  | 'container'

/** Events a component can handle. Value is VB6-style user code. */
export type EventName = 'OnClick' | 'OnLoad' | 'OnChange' | 'OnSubmit' | 'OnFocus' | 'OnBlur'
export type ComponentEvents = Partial<Record<EventName, string>>

/** Events a page itself can handle, like a VB6 Form: Form_Load, Form_Activate, Form_Unload. */
export type PageEventName = 'OnLoad' | 'OnActivate' | 'OnUnload' | 'OnClick'
export type PageEvents = Partial<Record<PageEventName, string>>

/** Every visual property, written out in full. No shortcuts. */
export interface ComponentStyle {
  backgroundColor: string
  borderColor: string
  borderWidth: number
  borderRadius: number
  shadow: string
  color: string
  fontSize: number
  fontWeight: string
  padding: number
  textAlign: 'left' | 'center' | 'right'
}

/** Defaults a human would write when a property is not set. */
export const DEFAULT_STYLE: ComponentStyle = {
  backgroundColor: 'transparent',
  borderColor: 'transparent',
  borderWidth: 0,
  borderRadius: 0,
  shadow: 'none',
  color: '#111111',
  fontSize: 14,
  fontWeight: '400',
  padding: 8,
  textAlign: 'left',
}

/**
 * One component on a page. Flat list; nesting is by parentId.
 * parentId is null for a top-level component.
 * bindings: prop name -> @ path, e.g. { text: '@sale.item.categoryname' }.
 * props: plain values, e.g. { label: 'Pay', targetPage: 'Checkout' }.
 * For an image, props.src is an assets-library URL or an @ field such
 * as @user.photo — never a file saved in the app folder.
 * events: event name -> VB6-style code for that event.
 */
export interface StudioComponent {
  id: string
  type: ComponentType
  parentId: string | null
  name: string
  x: number
  y: number
  width: number
  height: number
  style: ComponentStyle
  props: Record<string, unknown>
  bindings: Record<string, string>
  events: ComponentEvents
}

/** One page of an app. Exactly one page per app is the landing page.
 * Page code, like a VB6 Form's code: `events` is the page's own code
 * (Load runs when the page opens, Activate when it comes to the front,
 * Unload when you leave it, Click when the page background is tapped),
 * and `declarations` is the (General) / (Declarations) section — Dim and
 * Const lines that the page's own events (Load, Activate, Unload, Click)
 * can use. A component's code does not see them. Both are optional.
 * Deleting a page deletes its page code and all its components' code. */
export interface StudioPage {
  id: string
  name: string
  isLandingPage: boolean
  layout: Layout
  /** Only used when layout is 'custom'. */
  width: number
  height: number
  components: StudioComponent[]
  events?: PageEvents
  declarations?: string
}

/** One app design: the whole App Studio document. */
export interface StudioApp {
  id: string
  name: string
  slug: string
  /** The landing page id. Must match a page with isLandingPage true. */
  landingPageId: string | null
  /** Per-app token lifetime in hours. Null = main token (4 hours). */
  tokenLifetimeHours: number | null
  pages: StudioPage[]
}

/** One saved version of an app. Version 0 is protected, never deleted. */
export interface StudioAppVersion {
  version: number
  appId: string
  isProtected: boolean
  status: 'draft' | 'published' | 'live'
  design: StudioApp
  createdAt: string
}

/** A broken link / incomplete formula / code error found in a design. */
export interface DesignDiagnostic {
  pageId: string | null
  componentId: string | null
  code: string
  message: string
  kind: 'broken-link' | 'incomplete-formula' | 'error'
}

/** Shared constants. */
export const MAX_VERSIONS = 10
export const PROTECTED_VERSION = 0
export const MAIN_TOKEN_HOURS = 4
export const NO_DATA_TEXT = 'No data'
export const RESERVED_ROOTS: readonly string[] = ['tenant', 'credential']
export const FORBIDDEN_WORDS: readonly string[] = [
  'Declare',
  'CreateObject',
  'Shell',
  'GoTo',
]

/** The canvas size for a page: its designed layout, or fit-to-screen. */
export function pageSize(page: StudioPage): { width: number; height: number } {
  if (page.layout === 'custom') return { width: page.width, height: page.height }
  return LAYOUT_SIZE[page.layout]
}

export function createEmptyComponent(
  type: ComponentType,
  x: number,
  y: number,
): StudioComponent {
  return {
    id: crypto.randomUUID(),
    type,
    parentId: null,
    name: type,
    x,
    y,
    width: type === 'button' ? 120 : 200,
    height: type === 'text' ? 24 : 40,
    style: { ...DEFAULT_STYLE },
    props: {},
    bindings: {},
    events: {},
  }
}

export function createEmptyPage(name: string, layout: Layout): StudioPage {
  const size = layout === 'custom' ? { width: 1280, height: 800 } : LAYOUT_SIZE[layout]
  return { id: crypto.randomUUID(), name, isLandingPage: false, layout, width: size.width, height: size.height, components: [], events: {}, declarations: '' }
}

export function createEmptyApp(name: string): StudioApp {
  const page = createEmptyPage('Home', 'desktop')
  page.isLandingPage = true
  return {
    id: crypto.randomUUID(),
    name,
    slug: name.toLowerCase().replace(/[^a-z0-9]+/g, '-'),
    landingPageId: page.id,
    tokenLifetimeHours: null,
    pages: [page],
  }
}

/** Find a component by id across all pages of an app. */
export function findComponent(app: StudioApp, componentId: string): StudioComponent | null {
  for (const page of app.pages) {
    const found = page.components.find((c) => c.id === componentId)
    if (found) return found
  }
  return null
}

/** True when a binding value is a well-formed @ path. */
export function isBinding(value: string): boolean {
  return value.startsWith('@') && value.length > 1 && !value.includes(' ')
}
