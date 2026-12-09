import { useCallback, useEffect, useState } from 'react'
import Dashboard from './pages/Dashboard'
import Login from './pages/Login'
import Marketing from './pages/Marketing'
import { getToken } from './api'

// Routes: / is the marketing site, /login is the login page, and
// /dashboard is the signed-in admin area. The API stays at /api.
type Route = '/' | '/login' | '/dashboard'

function routeFromPath(path: string): Route {
  if (path === '/login') return '/login'
  if (path === '/dashboard') return '/dashboard'
  return '/'
}

export default function App() {
  const [route, setRoute] = useState<Route>(() => routeFromPath(window.location.pathname))
  const [signedIn, setSignedIn] = useState<boolean>(() => getToken() !== null)

  const navigate = useCallback((next: Route) => {
    window.history.pushState(null, '', next)
    setRoute(next)
  }, [])

  useEffect(() => {
    const onPop = () => setRoute(routeFromPath(window.location.pathname))
    window.addEventListener('popstate', onPop)
    return () => window.removeEventListener('popstate', onPop)
  }, [])

  // Signed-in users who land on / or /login go to the dashboard.
  useEffect(() => {
    if (signedIn && route !== '/dashboard') navigate('/dashboard')
    if (!signedIn && route === '/dashboard') navigate('/login')
  }, [signedIn, route, navigate])

  if (route === '/login') {
    return (
      <Login
        onDone={() => {
          setSignedIn(true)
          navigate('/dashboard')
        }}
      />
    )
  }

  if (route === '/dashboard') {
    return (
      <Dashboard
        onLogout={() => {
          setSignedIn(false)
          navigate('/login')
        }}
      />
    )
  }

  return <Marketing onLogin={() => navigate('/login')} />
}
