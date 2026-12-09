// Marketing home page at /. Clean, light, macOS-style. The platform
// itself is not public yet, so the page says Coming Soon.
export default function Marketing({ onLogin }: { onLogin: () => void }) {
  const modules = [
    { n: '1', name: 'Login / Tenant', desc: 'One URL for every tenant. Your email finds your tenant.' },
    { n: '2', name: 'Object Manager', desc: 'Objects, fields and field sets, just like Salesforce. Every object gets its own API.' },
    { n: '3', name: 'App Studio', desc: 'Drag and drop pages, write VB6-style code, save and publish. Coming soon.' },
    { n: '4', name: 'Users & Permissions', desc: 'Roles, permission sets, and a separate permission for every object and field.' },
    { n: '5', name: 'App Store', desc: 'Publish globally, install in one click. Install never deletes anything.' },
    { n: '6', name: 'Company Setting', desc: 'Your company details as @tenant — name, tax number, and any field you add.' },
    { n: '7', name: 'App Switcher', desc: 'One dropdown. Pick a published app and go straight to it.' },
    { n: '8', name: 'Named Credentials', desc: 'Uber, Gmail, Deliveroo — one safe connection, called with @credential.' },
  ]
  return (
    <div className="marketing">
      <header className="mkt-nav">
        <div className="mkt-brand">
          <span className="traffic"><i className="dot red" /><i className="dot amber" /><i className="dot green" /></span>
          <strong>MuseEngine</strong>
        </div>
        <nav>
          <a href="#modules">Modules</a>
          <a href="#how">How it works</a>
          <button className="btn btn-primary btn-sm" onClick={onLogin}>Sign in</button>
        </nav>
      </header>

      <section className="mkt-hero">
        <span className="pill">Coming Soon</span>
        <h1>Build apps.<br />Publish them.<br />Run your business.</h1>
        <p>
          MuseEngine is a multi-tenant platform. Build an app once in App Studio,
          publish it for your own company, or list it on the App Store for other
          companies to install.
        </p>
        <div className="mkt-actions">
          <button className="btn btn-primary" onClick={onLogin}>Sign in to the platform</button>
          <a className="btn btn-ghost" href="#modules">See the modules</a>
        </div>
        <div className="mkt-window">
          <div className="window-bar">
            <span className="traffic"><i className="dot red" /><i className="dot amber" /><i className="dot green" /></span>
            <span className="window-title">MuseEngine — Dashboard</span>
          </div>
          <div className="mkt-window-body">
            <div className="mkt-side"><span>Dashboard</span><span>Objects</span><span>Users</span><span>App Store</span></div>
            <div className="mkt-main">
              <strong>Your apps, in one place.</strong>
              <p>One login, one URL, every tenant kept separate.</p>
              <div className="mkt-cards"><span>Sales</span><span>Customers</span><span>Stock</span></div>
            </div>
          </div>
        </div>
      </section>

      <section id="how" className="mkt-section">
        <h2>How it works</h2>
        <ol className="mkt-steps">
          <li><strong>1. Log in</strong><span>One URL. Your email finds your tenant.</span></li>
          <li><strong>2. Build</strong><span>Drag components, bind data with @, write VB6-style code.</span></li>
          <li><strong>3. Publish</strong><span>Save up to 10 versions. Publish blocks broken links.</span></li>
        </ol>
      </section>

      <section id="modules" className="mkt-section">
        <h2>Everything in one platform</h2>
        <div className="mkt-grid">
          {modules.map((m) => (
            <article key={m.n} className="mkt-card">
              <span className="mkt-num">{m.n}</span>
              <h3>{m.name}</h3>
              <p>{m.desc}</p>
            </article>
          ))}
        </div>
      </section>

      <footer className="mkt-footer">
        <span>MuseEngine — multi-tenant app platform.</span>
        <span>Coming Soon</span>
      </footer>
    </div>
  )
}
