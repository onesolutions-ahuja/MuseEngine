import { useEffect, useState } from 'react'

type AppItem = {
  id: string
  slug: string
  label: string
  description: string
  source: string
  url: string
  isLandingApp: boolean
}

type LandingApp = {
  appId: string
  slug: string
  label: string
  url: string
  landingPage: string
} | null

type LandingReply = {
  landingApp: LandingApp
  fallback: string
  setupUrl: string
}

// Module 7 — App Switcher. A single dropdown of the tenant's
// published apps; choosing one opens it at /apps/<slug> (served by
// the Platform API from the published-apps folder). After login, the user lands
// directly on their landing app when one is set and openable, and
// on this setup page otherwise.
//
// The redirect only runs from the home page (pathname "/"). The
// app itself also opens at a path this shell serves in local
// development, so redirecting from any other path would loop.
export default function AppSwitcher() {
  const [apps, setApps] = useState<AppItem[]>([])
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(true)

  useEffect(() => {
    const token = localStorage.getItem('museengine_token')
    if (!token) {
      setLoading(false)
      return
    }

    const headers = { Authorization: `Bearer ${token}` }

    fetch('/api/apps/landing', { headers })
      .then((response) => {
        if (!response.ok) {
          throw new Error(`API answered ${response.status}`)
        }
        return response.json() as Promise<LandingReply>
      })
      .then((landing) => {
        if (landing.landingApp && window.location.pathname === '/') {
          window.location.assign(landing.landingApp.url)
          return
        }
        return fetch('/api/apps', { headers })
      })
      .then((response) => {
        if (!response) {
          return
        }
        if (!response.ok) {
          throw new Error(`API answered ${response.status}`)
        }
        return response.json() as Promise<AppItem[]>
      })
      .then((items) => {
        if (items) {
          setApps(items)
        }
        setLoading(false)
      })
      .catch((err: unknown) => {
        setError(err instanceof Error ? err.message : 'Could not load your apps')
        setLoading(false)
      })
  }, [])

  if (loading) {
    return <p>Loading your apps…</p>
  }

  if (!localStorage.getItem('museengine_token')) {
    return (
      <p className="hint">
        Sign in to see your apps. After sign-in, paste your platform
        token as <code>museengine_token</code> in this browser's
        local storage (login UI arrives in a later phase).
      </p>
    )
  }

  if (error) {
    return <p className="error">Could not load your apps: {error}.</p>
  }

  if (apps.length === 0) {
    return (
      <p className="hint">
        No published apps yet. This is the setup page — publish an
        app from App Studio and it will appear here.
      </p>
    )
  }

  return (
    <label className="app-switcher">
      Open an app:
      <select
        defaultValue=""
        onChange={(event) => {
          const chosen = apps.find((app) => app.id === event.target.value)
          if (chosen) {
            window.location.assign(chosen.url)
          }
        }}
      >
        <option value="" disabled>
          Choose an app…
        </option>
        {apps.map((app) => (
          <option key={app.id} value={app.id}>
            {app.label}
            {app.isLandingApp ? ' (landing app)' : ''}
          </option>
        ))}
      </select>
    </label>
  )
}
