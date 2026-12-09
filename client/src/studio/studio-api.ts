// App Studio (Module 3) server calls. Every call matches an endpoint
// in src/Modules/Studio/Backend/StudioEndpoints.cs. Save never blocks:
// it saves the version and returns the diagnostics for the canvas to
// show in red. Publish blocks broken links with a 409 that lists the
// diagnostics — publishStudioApp throws PublishBlockedError with them.
import { ApiError, api, getToken } from '../api'
import type {
  DesignDiagnostic,
  StudioApp,
  StudioAppVersion,
} from './design-model'
import { createEmptyApp, createEmptyComponent, createEmptyPage } from './design-model'

export interface StudioAppInfo {
  id: string
  name: string
  slug: string
  label: string
  landingPageId: string
  tokenLifetimeHours: number
  isLive: boolean
  createdAt: string
}

export interface StudioVersionInfo {
  id: string
  appId: string
  version: number
  isProtected: boolean
  status: 'draft' | 'published' | 'live'
  design: unknown
  createdBy: string | null
  createdAt: string
}

export interface StudioPublishJob {
  id: string
  appId: string
  version: number
  versionId: string
  status: 'queued' | 'running' | 'succeeded' | 'failed'
  error: string | null
  bundleUri: string
  createdAt: string
  startedAt: string | null
  finishedAt: string | null
}

export class PublishBlockedError extends Error {
  diagnostics: DesignDiagnostic[]
  constructor(diagnostics: DesignDiagnostic[]) {
    super(
      diagnostics.length > 0
        ? `Publish is blocked: ${diagnostics[0].message}`
        : 'Publish is blocked.',
    )
    this.diagnostics = diagnostics
  }
}

export const listStudioApps = () => api<StudioAppInfo[]>('/api/studio/apps')

export const getStudioApp = (appId: string) => api<StudioAppInfo>(`/api/studio/apps/${appId}`)

export const createStudioApp = (name: string, design: StudioApp) =>
  api<{ app: StudioAppInfo; version: StudioVersionInfo; diagnostics: DesignDiagnostic[] }>(
    '/api/studio/apps',
    { method: 'POST', body: JSON.stringify({ name, label: name, design }) },
  )

export const saveStudioVersion = (appId: string, design: StudioApp) =>
  api<{ version: StudioVersionInfo; diagnostics: DesignDiagnostic[] }>(
    `/api/studio/apps/${appId}/versions`,
    { method: 'POST', body: JSON.stringify({ design }) },
  )

export const listStudioVersions = (appId: string) =>
  api<StudioVersionInfo[]>(`/api/studio/apps/${appId}/versions`)

export const getStudioVersion = (appId: string, versionNo: number) =>
  api<StudioVersionInfo>(`/api/studio/apps/${appId}/versions/${versionNo}`)

export const deleteStudioVersion = (appId: string, versionNo: number) =>
  api<{ deleted: boolean; versionNo: number }>(
    `/api/studio/apps/${appId}/versions/${versionNo}`,
    { method: 'DELETE' },
  )

export const setStudioLandingPage = (appId: string, pageId: string) =>
  api<StudioAppInfo>(`/api/studio/apps/${appId}/landing-page`, {
    method: 'PUT',
    body: JSON.stringify({ pageId }),
  })

export const setStudioTokenLifetime = (appId: string, hours: number) =>
  api<StudioAppInfo>(`/api/studio/apps/${appId}/token-lifetime`, {
    method: 'PUT',
    body: JSON.stringify({ hours }),
  })

/** Publish one saved version. Throws PublishBlockedError (409) when the design has problems. */
export async function publishStudioApp(appId: string, versionNo: number): Promise<StudioPublishJob> {
  const token = getToken()
  const res = await fetch(`/api/studio/apps/${appId}/publish`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: JSON.stringify({ versionNo }),
  })
  const data = await res.json().catch(() => ({}))
  if (res.status === 409) {
    throw new PublishBlockedError(
      Array.isArray(data?.diagnostics) ? (data.diagnostics as DesignDiagnostic[]) : [],
    )
  }
  if (!res.ok) {
    throw new ApiError(res.status, typeof data?.error === 'string' ? data.error : `Publish failed (${res.status})`)
  }
  return data as StudioPublishJob
}

export const getPublishJob = (jobId: string) =>
  api<StudioPublishJob>(`/api/studio/publish-jobs/${jobId}`)

/**
 * Turn a saved version's design JSON back into a StudioApp. The server
 * stores exactly what the client sent, but an old or hand-made design
 * may miss a field, so every page and component is filled with the
 * same defaults createEmptyPage / createEmptyComponent use.
 */
export function normalizeApp(design: unknown): StudioApp {
  const base = createEmptyApp('My App')
  if (!design || typeof design !== 'object') return base
  const d = design as Record<string, unknown>
  const pagesRaw = Array.isArray(d.pages) ? d.pages : []
  const pages = pagesRaw.map((raw) => {
    const p = (raw ?? {}) as Record<string, unknown>
    const page = createEmptyPage(
      typeof p.name === 'string' && p.name ? p.name : 'Page',
      p.layout === 'mobile' || p.layout === 'desktop' || p.layout === 'tablet' || p.layout === 'custom'
        ? p.layout
        : 'desktop',
    )
    page.id = typeof p.id === 'string' && p.id ? p.id : page.id
    page.isLandingPage = p.isLandingPage === true
    page.width = typeof p.width === 'number' ? p.width : page.width
    page.height = typeof p.height === 'number' ? p.height : page.height
    // Page code (VB6 Form code, contract 1.1.0): keep only the four
    // page events, and declarations as plain text. Old designs have
    // neither — they load with empty page code.
    const pageEventsRaw = p.events && typeof p.events === 'object' ? (p.events as Record<string, unknown>) : {}
    const pageEvents: Record<string, string> = {}
    for (const ev of ['OnLoad', 'OnActivate', 'OnUnload', 'OnClick']) {
      if (typeof pageEventsRaw[ev] === 'string' && pageEventsRaw[ev].trim() !== '') pageEvents[ev] = pageEventsRaw[ev] as string
    }
    page.events = pageEvents
    page.declarations = typeof p.declarations === 'string' ? p.declarations : ''
    const compsRaw = Array.isArray(p.components) ? p.components : []
    page.components = compsRaw.map((cRaw) => {
      const c = (cRaw ?? {}) as Record<string, unknown>
      const comp = createEmptyComponent(
        c.type === 'button' || c.type === 'text' || c.type === 'input' || c.type === 'list' ||
        c.type === 'table' || c.type === 'image' || c.type === 'menubar' || c.type === 'menuitem' ||
        c.type === 'container'
          ? c.type
          : 'text',
        typeof c.x === 'number' ? c.x : 0,
        typeof c.y === 'number' ? c.y : 0,
      )
      comp.id = typeof c.id === 'string' && c.id ? c.id : comp.id
      comp.parentId = typeof c.parentId === 'string' ? c.parentId : null
      comp.name = typeof c.name === 'string' && c.name ? c.name : comp.name
      comp.width = typeof c.width === 'number' ? c.width : comp.width
      comp.height = typeof c.height === 'number' ? c.height : comp.height
      if (c.style && typeof c.style === 'object') {
        comp.style = { ...comp.style, ...(c.style as Record<string, unknown>) }
      }
      comp.props = c.props && typeof c.props === 'object' ? (c.props as Record<string, unknown>) : {}
      comp.bindings = c.bindings && typeof c.bindings === 'object' ? (c.bindings as Record<string, string>) : {}
      comp.events = c.events && typeof c.events === 'object' ? (c.events as Record<string, string>) : {}
      return comp
    })
    return page
  })
  if (pages.length === 0) return base
  if (!pages.some((p) => p.isLandingPage)) pages[0].isLandingPage = true
  const landing = pages.find((p) => p.isLandingPage) ?? pages[0]
  return {
    id: typeof d.id === 'string' && d.id ? d.id : base.id,
    name: typeof d.name === 'string' && d.name ? d.name : 'My App',
    slug: typeof d.slug === 'string' && d.slug ? d.slug : base.slug,
    landingPageId:
      typeof d.landingPageId === 'string' && d.landingPageId ? d.landingPageId : landing.id,
    tokenLifetimeHours: typeof d.tokenLifetimeHours === 'number' ? d.tokenLifetimeHours : null,
    pages,
  }
}

/** A saved version as the client stores it (design-model contract). */
export type { StudioAppVersion }
