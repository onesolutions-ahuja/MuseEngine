// App Studio page (Module 3).
// First screen is My Apps: a list of the tenant's apps, click one to
// open it, + New App to add one. + opens App Settings first (name,
// first page + layout, login lifetime) — Save creates the app, then
// the builder opens. There is no straight jump into a blank builder.
// Inside the builder, App Settings edits the name, landing page and
// login lifetime. Save creates a new version each time (max 10,
// version 0 protected). Save never blocks on diagnostics — they show
// in red on the canvas instead. Publish saves first if there are
// unsaved changes, then starts a publish job and polls it until it
// succeeds or fails; a 409 lists what blocks it and nothing goes live.
import { useCallback, useEffect, useRef, useState } from 'react'
import Builder from '../studio/builder/Builder'
import AppSettingsDialog from '../studio/builder/AppSettingsDialog'
import type { AppSettingsValues } from '../studio/builder/AppSettingsDialog'
import type { DesignDiagnostic, StudioApp } from '../studio/design-model'
import { createEmptyApp, createEmptyPage } from '../studio/design-model'
import {
  PublishBlockedError,
  createStudioApp,
  deleteStudioVersion,
  getPublishJob,
  getStudioApp,
  getStudioVersion,
  listStudioApps,
  listStudioVersions,
  normalizeApp,
  publishStudioApp,
  saveStudioVersion,
  setStudioLandingPage,
  setStudioTokenLifetime,
} from '../studio/studio-api'
import type { StudioAppInfo, StudioVersionInfo } from '../studio/studio-api'
import { ApiError } from '../api'
import '../studio/builder/builder.css'

function mergeDiagnostics(
  prev: DesignDiagnostic[],
  next: DesignDiagnostic[],
): DesignDiagnostic[] {
  const seen = new Set(next.map((d) => `${d.componentId ?? ''}|${d.code}|${d.message}`))
  return [...prev.filter((d) => !seen.has(`${d.componentId ?? ''}|${d.code}|${d.message}`)), ...next]
}

export default function AppStudio() {
  const [apps, setApps] = useState<StudioAppInfo[]>([])
  const [view, setView] = useState<'list' | 'builder'>('list')
  const [appId, setAppId] = useState<string | null>(null)
  const [app, setApp] = useState<StudioApp>(() => createEmptyApp('My App'))
  const [versions, setVersions] = useState<StudioVersionInfo[]>([])
  const [currentVersion, setCurrentVersion] = useState<number | null>(null)
  const [loadVersionNo, setLoadVersionNo] = useState<string>('')
  const [diagnostics, setDiagnostics] = useState<DesignDiagnostic[]>([])
  const [status, setStatus] = useState('')
  const [publishStatus, setPublishStatus] = useState('')
  const [saving, setSaving] = useState(false)
  const [publishing, setPublishing] = useState(false)
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState('')
  const [storedLandingPageId, setStoredLandingPageId] = useState('')
  const [showNewDialog, setShowNewDialog] = useState(false)
  const [showSettingsDialog, setShowSettingsDialog] = useState(false)
  const [creating, setCreating] = useState(false)
  const lastSavedJson = useRef<string>('')
  const dirtyRef = useRef(false)

  const loadVersions = useCallback(async (id: string) => {
    const list = await listStudioVersions(id)
    setVersions(list)
    return list
  }, [])

  const openApp = useCallback(
    async (id: string) => {
      const list = await loadVersions(id)
      const latest = list[list.length - 1]
      if (!latest) return
      const version = await getStudioVersion(id, latest.version)
      const design = normalizeApp(version.design)
      setAppId(id)
      setApp(design)
      setCurrentVersion(latest.version)
      setLoadVersionNo(String(latest.version))
      setDiagnostics([])
      setPublishStatus('')
      setStatus('')
      lastSavedJson.current = JSON.stringify(design)
      dirtyRef.current = false
      const info = await getStudioApp(id)
      setStoredLandingPageId(info.landingPageId)
      setView('builder')
    },
    [loadVersions],
  )

  // First load: list the tenant's apps. A ?app=<id> link opens that app straight into the builder.
  useEffect(() => {
    let cancelled = false
    ;(async () => {
      try {
        const list = await listStudioApps()
        if (cancelled) return
        setApps(list)
        const wanted = new URLSearchParams(window.location.search).get('app')
        const first = list.find((a) => a.id === wanted)
        if (first) await openApp(first.id)
      } catch (err) {
        if (!cancelled) setLoadError(err instanceof Error ? err.message : 'Could not load your apps.')
      } finally {
        if (!cancelled) setLoading(false)
      }
    })()
    return () => {
      cancelled = true
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function handleAppChange(next: StudioApp) {
    setApp(next)
    dirtyRef.current = JSON.stringify(next) !== lastSavedJson.current
  }

  function handleCodeDiagnostics(next: DesignDiagnostic[]) {
    setDiagnostics((prev) => mergeDiagnostics(prev, next))
  }

  /** Saves the given design (default: the current one). Returns the saved version number, or null on failure. */
  async function saveNow(design: StudioApp = app): Promise<number | null> {
    setSaving(true)
    setStatus('')
    try {
      let savedVersion: number
      let id = appId
      if (!id) {
        const created = await createStudioApp(design.name, design)
        id = created.app.id
        setAppId(id)
        setApps((prev) => [...prev, created.app])
        setStoredLandingPageId(created.app.landingPageId)
        savedVersion = created.version.version
        setDiagnostics(created.diagnostics)
      } else {
        const saved = await saveStudioVersion(id, design)
        savedVersion = saved.version.version
        setDiagnostics(saved.diagnostics)
      }
      const landing = design.pages.find((p) => p.isLandingPage)?.id ?? design.landingPageId
      if (landing && landing !== storedLandingPageId && id) {
        try {
          const updated = await setStudioLandingPage(id, landing)
          setStoredLandingPageId(updated.landingPageId)
        } catch {
          // Landing page is also in the design itself, so the app still
          // opens on the right page; the settings row catches up next save.
        }
      }
      const list = await loadVersions(id)
      setVersions(list)
      setCurrentVersion(savedVersion)
      setLoadVersionNo(String(savedVersion))
      lastSavedJson.current = JSON.stringify(design)
      dirtyRef.current = false
      setStatus(`Saved as version ${savedVersion}.`)
      return savedVersion
    } catch (err) {
      setStatus(err instanceof Error ? `Save failed: ${err.message}` : 'Save failed.')
      return null
    } finally {
      setSaving(false)
    }
  }

  /** New app: settings dialog → create on the server → open the builder. */
  async function handleCreateApp(values: AppSettingsValues) {
    setCreating(true)
    try {
      const firstPage = createEmptyPage(values.firstPageName, values.firstPageLayout)
      if (values.firstPageLayout === 'custom') {
        firstPage.width = Math.max(200, values.firstPageWidth ?? 1280)
        firstPage.height = Math.max(200, values.firstPageHeight ?? 800)
      }
      firstPage.isLandingPage = true
      const design: StudioApp = {
        ...createEmptyApp(values.name),
        tokenLifetimeHours: values.tokenLifetimeHours,
        pages: [firstPage],
        landingPageId: firstPage.id,
      }
      const created = await createStudioApp(values.name, design)
      const savedDesign = normalizeApp(created.version.design)
      // Keep the settings the user just picked, even if the server echoed an older shape.
      savedDesign.name = values.name
      savedDesign.tokenLifetimeHours = values.tokenLifetimeHours
      setAppId(created.app.id)
      setApp(savedDesign)
      setApps((prev) => [...prev, created.app])
      setVersions([created.version])
      setCurrentVersion(created.version.version)
      setLoadVersionNo(String(created.version.version))
      setStoredLandingPageId(created.app.landingPageId)
      setDiagnostics(created.diagnostics)
      lastSavedJson.current = JSON.stringify(savedDesign)
      dirtyRef.current = false
      setShowNewDialog(false)
      setStatus(`Created “${values.name}” as version ${created.version.version}.`)
      setView('builder')
    } catch (err) {
      setStatus(err instanceof Error ? `Could not create the app: ${err.message}` : 'Could not create the app.')
    } finally {
      setCreating(false)
    }
  }

  /** Existing app: settings dialog → update the design → save a version, then push landing + token to the server. */
  async function handleSaveSettings(values: AppSettingsValues) {
    const next: StudioApp = {
      ...app,
      name: values.name,
      tokenLifetimeHours: values.tokenLifetimeHours,
      landingPageId: values.landingPageId || app.landingPageId,
      pages: app.pages.map((p) => ({ ...p, isLandingPage: p.id === values.landingPageId })),
    }
    setApp(next)
    setShowSettingsDialog(false)
    const savedVersion = await saveNow(next)
    if (savedVersion === null || !appId) return
    try {
      if (values.tokenLifetimeHours !== null) {
        await setStudioTokenLifetime(appId, values.tokenLifetimeHours)
      }
      if (values.landingPageId) {
        const updated = await setStudioLandingPage(appId, values.landingPageId)
        setStoredLandingPageId(updated.landingPageId)
      }
      setStatus(`Settings saved as version ${savedVersion}.`)
    } catch (err) {
      setStatus(`Settings saved as version ${savedVersion}, but the server settings did not update: ${err instanceof Error ? err.message : 'unknown error'}`)
    }
  }

  async function handlePublish() {
    if (publishing) return
    setPublishing(true)
    setPublishStatus('')
    try {
      let versionNo = currentVersion
      if (dirtyRef.current || versionNo === null) {
        versionNo = await saveNow()
        if (versionNo === null) {
          setPublishStatus('Publish stopped: the design could not be saved first.')
          return
        }
      }
      const id = appId
      if (!id || versionNo === null) return
      let job
      try {
        job = await publishStudioApp(id, versionNo)
      } catch (err) {
        if (err instanceof PublishBlockedError) {
          setDiagnostics((prev) => mergeDiagnostics(prev, err.diagnostics))
          setPublishStatus(
            `Publish is blocked: ${err.diagnostics.map((d) => d.message).join(' ')}`,
          )
          return
        }
        throw err
      }
      setPublishStatus(`Publishing version ${versionNo}…`)
      for (let i = 0; i < 90; i++) {
        await new Promise((r) => setTimeout(r, 2000))
        const current = await getPublishJob(job.id)
        if (current.status === 'succeeded') {
          setPublishStatus(`Published — version ${versionNo} is live. Open it from the App Switcher.`)
          const list = await loadVersions(id)
          setVersions(list)
          return
        }
        if (current.status === 'failed') {
          setPublishStatus(`Publish failed: ${current.error ?? 'unknown error'}`)
          return
        }
      }
      setPublishStatus('Publish is still running — check the job again in a moment.')
    } catch (err) {
      setPublishStatus(err instanceof Error ? `Publish failed: ${err.message}` : 'Publish failed.')
    } finally {
      setPublishing(false)
    }
  }

  async function handleLoadVersion() {
    if (!appId || loadVersionNo === '') return
    try {
      const version = await getStudioVersion(appId, Number(loadVersionNo))
      const design = normalizeApp(version.design)
      setApp(design)
      setCurrentVersion(version.version)
      setDiagnostics([])
      setPublishStatus('')
      lastSavedJson.current = JSON.stringify(design)
      dirtyRef.current = false
      setStatus(`Loaded version ${version.version}.`)
    } catch (err) {
      setStatus(err instanceof Error ? `Could not load that version: ${err.message}` : 'Could not load that version.')
    }
  }

  async function handleDeleteVersion() {
    if (!appId || currentVersion === null) return
    const version = versions.find((v) => v.version === currentVersion)
    if (!version) return
    if (version.isProtected) {
      setStatus('Version 0 is protected and can never be deleted.')
      return
    }
    try {
      await deleteStudioVersion(appId, version.version)
      const list = await loadVersions(appId)
      setVersions(list)
      setStatus(`Deleted version ${version.version}.`)
    } catch (err) {
      setStatus(err instanceof ApiError ? `Could not delete that version: ${err.message}` : 'Could not delete that version.')
    }
  }

  function backToList() {
    setView('list')
    setStatus('')
    setPublishStatus('')
    void listStudioApps().then(setApps).catch(() => undefined)
  }

  async function retryLoad() {
    setLoading(true)
    setLoadError('')
    try {
      const list = await listStudioApps()
      setApps(list)
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : 'Could not load your apps.')
    } finally {
      setLoading(false)
    }
  }

  /** When the API list fails (Request failed 500 on your PC), do not
      leave the user stuck on a blank list: open a local unsaved app
      in the builder, so designing still works. Saving will try the
      API again and say plainly if it is still down. */
  function openBuilderAnyway() {
    setAppId(null)
    setApp(createEmptyApp('My App'))
    setVersions([])
    setCurrentVersion(null)
    setLoadVersionNo('')
    setDiagnostics([])
    setStatus('')
    setPublishStatus('')
    setStoredLandingPageId('')
    lastSavedJson.current = ''
    dirtyRef.current = false
    setView('builder')
  }

  if (loading) return <div className="content"><p>Loading App Studio…</p></div>

  // ---- My Apps list ----
  if (view === 'list') {
    return (
      <div className="content" style={{ maxWidth: 'none' }}>
        <h1>App Studio</h1>
        <p className="muted">
          Build an app the VB6 way — drag components onto a page, make a menu bar for navigation.
          Double-click a component to write its code.
        </p>
        {loadError && (
          <div className="card" role="alert">
            <h2>Could not load your apps — {loadError}</h2>
            <p className="small muted">
              This is the API on your PC, not the list itself. It usually means the API is still
              running the old build, or it was not restarted after pulling the new code. Stop the
              API, start it again, then tap Retry. You can still design in the meantime — Save
              will try the API again.
            </p>
            <div className="row" style={{ gap: 8 }}>
              <button className="btn btn-primary btn-sm" onClick={() => void retryLoad()}>Retry</button>
              <button className="btn btn-sm" onClick={openBuilderAnyway}>Open builder anyway (unsaved app)</button>
            </div>
          </div>
        )}
        {status && <p className="small muted" aria-live="polite">{status}</p>}
        <div className="apps-grid">
          <button type="button" className="app-card app-card-new" onClick={() => setShowNewDialog(true)}>
            <span className="plus" aria-hidden="true">+</span>
            New app
            <span className="small muted">Name it, pick the first page, then build</span>
          </button>
          {apps.map((a) => (
            <button key={a.id} type="button" className="app-card" onClick={() => void openApp(a.id)}>
              <h3>{a.name}</h3>
              <p className="small muted">/apps/{a.slug}</p>
              <p className="small">
                {a.isLive ? <span className="tag">Live</span> : <span className="tag">Draft</span>}{' '}
                <span className="muted">Login lasts {a.tokenLifetimeHours}h</span>
              </p>
              <p className="small muted">Created {new Date(a.createdAt).toLocaleDateString()}</p>
              <span className="small">Open →</span>
            </button>
          ))}
        </div>
        {apps.length === 0 && (
          <p className="muted">No apps yet. Tap + New app to make your first one.</p>
        )}
        <p><a href="/dashboard">← Back to dashboard</a></p>
        {showNewDialog && (
          <AppSettingsDialog mode="new" onCancel={() => setShowNewDialog(false)} onSave={(v) => void handleCreateApp(v)} saving={creating} />
        )}
      </div>
    )
  }

  // ---- Builder ----
  return (
    <div className="content" style={{ maxWidth: 'none' }}>
      <h1>App Studio</h1>
      <p className="muted">
        Build an app the VB6 way — drag components onto a page, put them
        inside containers, make a menu bar for navigation. Double-click a
        component to write its code.
      </p>
      {loadError && <p className="error">{loadError}</p>}
      <div className="row" style={{ flexWrap: 'wrap', gap: 12 }}>
        <button className="btn btn-ghost btn-sm" onClick={backToList}>← My Apps</button>
        <button className="btn btn-ghost btn-sm" onClick={() => setShowSettingsDialog(true)}>App settings</button>
        <label className="small">
          Version{' '}
          <select value={loadVersionNo} onChange={(e) => setLoadVersionNo(e.target.value)} disabled={versions.length === 0}>
            {versions.map((v) => (
              <option key={v.version} value={v.version}>
                Version {v.version}{v.isProtected ? ' (protected)' : ''} — {v.status}
              </option>
            ))}
          </select>
        </label>
        <button className="btn btn-ghost btn-sm" onClick={() => void handleLoadVersion()} disabled={!appId || loadVersionNo === ''}>
          Load version
        </button>
        <button
          className="btn btn-ghost btn-sm"
          onClick={() => void handleDeleteVersion()}
          disabled={!appId || currentVersion === null || versions.find((v) => v.version === currentVersion)?.isProtected}
          title="Version 0 is protected and can never be deleted"
        >
          Delete version
        </button>
        <a href="/dashboard">← Back to dashboard</a>
      </div>
      <Builder
        app={app}
        appId={appId ?? undefined}
        onAppChange={handleAppChange}
        diagnostics={diagnostics}
        onCodeDiagnostics={handleCodeDiagnostics}
        onSave={() => void saveNow()}
        onPublish={() => void handlePublish()}
        saving={saving}
        publishing={publishing}
        saveStatus={[status, publishStatus].filter(Boolean).join(' ')}
      />
      {showSettingsDialog && (
        <AppSettingsDialog
          mode="edit"
          app={app}
          onCancel={() => setShowSettingsDialog(false)}
          onSave={(v) => void handleSaveSettings(v)}
          saving={saving}
        />
      )}
    </div>
  )
}
