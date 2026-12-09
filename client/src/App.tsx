import { useEffect, useState } from 'react'

type Health = { status: string; time: string } | null

// Phase 1 skeleton: the platform home page. It checks that the Platform
// API is up and shows the modules registered so far. Login, App Studio,
// App Switcher and the rest arrive in later phases.
export default function App() {
  const [health, setHealth] = useState<Health>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    fetch('/health')
      .then((response) => {
        if (!response.ok) {
          throw new Error(`API answered ${response.status}`)
        }
        return response.json()
      })
      .then((data: Health) => setHealth(data))
      .catch((err: unknown) => {
        setError(err instanceof Error ? err.message : 'Could not reach the API')
      })
  }, [])

  return (
    <main className="page">
      <h1>MuseEngine</h1>
      <p>
        Multi-tenant platform. Phase 1 — Foundations. App Studio, login and
        published apps arrive in later phases.
      </p>
      {health ? (
        <p className="ok">Platform API is up ({health.status}).</p>
      ) : error ? (
        <p className="error">
          Platform API is not reachable: {error}. Start it with{' '}
          <code>dotnet run --project src/Platform.Api</code>.
        </p>
      ) : (
        <p>Checking the Platform API…</p>
      )}
    </main>
  )
}
