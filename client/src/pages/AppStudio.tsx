// App Studio page (Module 3) — the drag-drop builder shell, wired up.
// Save creates the app on the server the first time, then saves a new
// version each time (max 10, version 0 protected). Save never blocks on
// diagnostics — they show in red on the canvas instead. Publish saves
// first if there are unsaved changes, then starts a publish job and
// polls it until it succeeds or fails; a 409 lists what blocks it and
// nothing goes live. Reloading /studio loads the last saved design.
import { useCallback, useEffect, useRef, useState } from 'react'
import Builder from '../studio/builder/Builder'
import type { DesignDiagnostic, StudioApp } from '../studio/design-model'
import { createEmptyApp } from '../studio/design-model'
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
} from '../studio/studio-api'
import type { StudioAppInfo, StudioVersionInfo } from '../studio/studio-api'
import { ApiError } from '../api'

function mergeDiagnostics(
  prev: DesignDiagnostic[],
  next: DesignDiagnostic[],
): DesignDiagnostic[] {
  const seen = new Set(next.map((d) => `${d.componentId ?? ''}|${d.code}|${d.message}`))
  return [...prev.filter((d) => !seen.has(`${d.componentId ?? ''}|${d.code}|${d.message}`)), ...next]
}

export default function AppStudio() {
  const [apps, setApps] = useState<StudioAppInfo[]>([])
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
      lastSavedJson.current = JSON.stringify(design)
      dirtyRef.current = false
      const info = await getStudioApp(id)
      setStoredLandingPageId(info.landingPageId)
    },
    [loadVersions],
  )

  // First load: list the tenant's apps and open the first one's latest version.
  useEffect(() => {
    let cancelled = false
    ;(async () => {
      try {
        const list = await listStudioApps()
        if (cancelled) return
        setApps(list)
        const wanted = new URLSearchParams(window.location.search).get('app')
        const first = list.find((a) => a.id === wanted) ?? list[0]
        if (first) {
          await openApp(first.id)
        } else {
          setApp(createEmptyApp('My App'))
        }
      } catch (err) {
        if (!cancelled) setLoadError(err instanceof Error ? err.message : 'Could not load your apps.')
      } finally {
        if (!cancelled) setLoading(false)
      }
    })()
    return () => {
      cancelled = true
    }
    // openApp changes with `apps`; run once on mount only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function handleAppChange(next: StudioApp) {
    setApp(next)
    dirtyRef.current = JSON.stringify(next) !== lastSavedJson.current
  }

  function handleCodeDiagnostics(next: DesignDiagnostic[]) {
    // Code errors from the editor's server compile: show them on the
    // canvas too, next to the Save diagnostics.
    setDiagnostics((prev) => mergeDiagnostics(prev, next))
  }

  /** Saves the current design. Returns the saved version number, or null on failure. */
  async function saveNow(): Promise<number | null> {
    setSaving(true)
    setStatus('')
    try {
      let savedVersion: number
      let id = appId
      if (!id) {
        const created = await createStudioApp(app.name, app)
        id = created.app.id
        setAppId(id)
        setApps((prev) => [...prev, created.app])
        setStoredLandingPageId(created.app.landingPageId)
        savedVersion = created.version.version
        setDiagnostics(created.diagnostics)
      } else {
        const saved = await saveStudioVersion(id, app)
        savedVersion = saved.version.version
        setDiagnostics(saved.diagnostics)
      }
      // Keep the server's landing page in step with the design.
      const landing = app.pages.find((p) => p.isLandingPage)?.id ?? app.landingPageId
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
      lastSavedJson.current = JSON.stringify(app)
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
      // Poll the job until it finishes. The worker flips live only
      // after the build passes, so "succeeded" means it is really live.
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

  function newApp() {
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
  }

  if (loading) return <div className="content"><p>Loading App Studio…</p></div>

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
        <label className="small">
          App{' '}
          <select
            value={appId ?? ''}
            onChange={(e) => {
              const id = e.target.value
              if (id) void openApp(id)
            }}
          >
            {apps.map((a) => (
              <option key={a.id} value={a.id}>{a.label}</option>
            ))}
            {!appId && <option value="">New app (not saved yet)</option>}
          </select>
        </label>
        <button className="btn btn-ghost btn-sm" onClick={newApp}>New app</button>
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
    </div>
  )
}
