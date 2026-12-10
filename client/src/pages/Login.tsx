import { useState } from 'react'
import { ApiError, changePassword, loginStep1, loginStep2 } from '../api'
import { Icon } from '../components/mac'

// Login page at /login. Two-step login, exactly like Module 1:
// step 1 takes the email, step 2 takes the password. A wrong email,
// a wrong password and a disabled user all get the same message,
// "Invalid email or password", so nothing leaks which one it was.
export default function Login({ onDone }: { onDone: () => void }) {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [newPassword, setNewPassword] = useState('')
  const [confirmPassword, setConfirmPassword] = useState('')
  const [step, setStep] = useState<1 | 2 | 3>(1)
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
      // A correct temporary password gets a 401 whose message says
      // the password must be changed — that goes to step 3 instead
      // of the generic message. Same generic message for unknown
      // email, wrong password and disabled user — this is by design
      // in Module 1.
      if (err instanceof ApiError && err.status === 401 && err.message.includes('Password change required')) {
        setError(null)
        setStep(3)
      } else if (err instanceof ApiError && err.status === 401) {
        setError('Invalid email or password.')
      } else {
        setError(err instanceof Error ? err.message : 'Could not sign in.')
      }
    } finally {
      setBusy(false)
    }
  }

  async function submitStep3(e: React.FormEvent) {
    e.preventDefault()
    setError(null)
    if (newPassword !== confirmPassword) {
      setError('The new passwords do not match.')
      return
    }
    if (newPassword.length < 8) {
      setError('The new password must be at least 8 characters long.')
      return
    }
    setBusy(true)
    try {
      await changePassword(email.trim(), password, newPassword)
      await loginStep2(email.trim(), newPassword)
      onDone()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not change your password.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="login-page">
      <div className="login-card">
        <div className="login-brand"><Icon name="logo" size={22} /><strong>MuseEngine</strong></div>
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
        ) : step === 2 ? (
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
        ) : (
          <form onSubmit={submitStep3}>
            <p className="login-email">{email}</p>
            <p className="hint">That was your temporary password — choose a new one to sign in.</p>
            <label>
              New password
              <input type="password" required autoFocus value={newPassword} onChange={(e) => setNewPassword(e.target.value)} placeholder="At least 8 characters" />
            </label>
            <label>
              Confirm new password
              <input type="password" required value={confirmPassword} onChange={(e) => setConfirmPassword(e.target.value)} placeholder="Type it again" />
            </label>
            {error && <p className="error">{error}</p>}
            <button className="btn btn-primary btn-block" disabled={busy}>{busy ? 'Changing…' : 'Change password and sign in'}</button>
            <button type="button" className="btn btn-ghost btn-block" onClick={() => { setStep(2); setNewPassword(''); setConfirmPassword(''); setError(null) }}>
              Back to sign in
            </button>
          </form>
        )}
        <p className="fineprint">Your password is never stored in plain text. Tokens last 4 hours.</p>
      </div>
    </div>
  )
}
