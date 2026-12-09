import { useState } from 'react'
import { ApiError, loginStep1, loginStep2 } from '../api'

// Login page at /login. Two-step login, exactly like Module 1:
// step 1 takes the email, step 2 takes the password. A wrong email,
// a wrong password and a disabled user all get the same message,
// "Invalid email or password", so nothing leaks which one it was.
export default function Login({ onDone }: { onDone: () => void }) {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [step, setStep] = useState<1 | 2>(1)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function submitStep1(e: React.FormEvent) {
    e.preventDefault()
    setError(null)
    setBusy(true)
    try {
      await loginStep1(email.trim())
      setStep(2)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not reach the platform. Is the API running?')
    } finally {
      setBusy(false)
    }
  }

  async function submitStep2(e: React.FormEvent) {
    e.preventDefault()
    setError(null)
    setBusy(true)
    try {
      await loginStep2(email.trim(), password)
      onDone()
    } catch (err) {
      // Same message for unknown email, wrong password and disabled
      // user — this is by design in Module 1.
      if (err instanceof ApiError && err.status === 401) {
        setError('Invalid email or password.')
      } else {
        setError(err instanceof Error ? err.message : 'Could not sign in.')
      }
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="login-page">
      <div className="login-card">
        <span className="traffic"><i className="dot red" /><i className="dot amber" /><i className="dot green" /></span>
        <h1>MuseEngine</h1>
        <p className="muted">Sign in to your tenant</p>

        {step === 1 ? (
          <form onSubmit={submitStep1}>
            <label>
              Email
              <input type="email" required autoFocus value={email} onChange={(e) => setEmail(e.target.value)} placeholder="you@company.co.uk" />
            </label>
            <p className="hint">One URL for all tenants — your email finds your tenant.</p>
            {error && <p className="error">{error}</p>}
            <button className="btn btn-primary btn-block" disabled={busy}>{busy ? 'Checking…' : 'Continue'}</button>
          </form>
        ) : (
          <form onSubmit={submitStep2}>
            <p className="login-email">{email}</p>
            <label>
              Password
              <input type="password" required autoFocus value={password} onChange={(e) => setPassword(e.target.value)} placeholder="Your password" />
            </label>
            {error && <p className="error">{error}</p>}
            <button className="btn btn-primary btn-block" disabled={busy}>{busy ? 'Signing in…' : 'Sign in'}</button>
            <button type="button" className="btn btn-ghost btn-block" onClick={() => { setStep(1); setPassword(''); setError(null) }}>
              Use a different email
            </button>
          </form>
        )}
        <p className="fineprint">Your password is never stored in plain text. Tokens last 4 hours.</p>
      </div>
    </div>
  )
}
