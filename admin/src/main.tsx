import { StrictMode, useCallback, useEffect, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { api, ApiError, Config, langName, Me } from './api';
import { App, AppCtx, bindModal, confirmLeave, hasUnsaved, useToast } from './ui';
import { Tree } from './components/Tree';
import { ItemView } from './components/ItemView';
import { UsersView } from './components/UsersView';
import { TemplatesView } from './components/TemplatesView';
import { AnalyticsView } from './components/AnalyticsView';
import { IntegrationsView } from './components/IntegrationsView';
import { SitesView } from './components/SitesView';
import { SchedulesView } from './components/Structure';
import { DictionaryView } from './components/DictionaryView';
import { PublishDialog } from './components/Dialogs';
import './styles.css';

type View = { kind: 'item'; id: string | null } | { kind: 'users' } | { kind: 'templates' } | { kind: 'sites' } | { kind: 'publishing' } | { kind: 'dictionary' } | { kind: 'integrations' } | { kind: 'analytics'; section: import('./components/AnalyticsView').Section };

const parseHash = (): View => {
  const h = location.hash.replace(/^#/, '');
  if (h === 'users') return { kind: 'users' };
  if (h === 'templates') return { kind: 'templates' };
  if (h === 'sites') return { kind: 'sites' };
  if (h === 'publishing') return { kind: 'publishing' };
  if (h === 'dictionary') return { kind: 'dictionary' };
  if (h === 'integrations') return { kind: 'integrations' };
  if (h === 'analytics') return { kind: 'analytics', section: 'overview' };
  if (/^analytics\/(pages|goals|campaigns|personalization)$/.test(h)) return { kind: 'analytics', section: h.slice(10) as 'pages' | 'goals' | 'campaigns' | 'personalization' };
  const m = /^item\/([0-9a-f-]{36})$/i.exec(h);
  return { kind: 'item', id: m ? m[1] : null };
};

function Login({ onDone }: { onDone: () => void }) {
  const [userName, setUser] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  return (
    <div className="login">
      <form onSubmit={async e => {
        e.preventDefault(); setBusy(true); setError(null);
        try { await api.login(userName, password); onDone(); }
        catch (err) { setError(err instanceof ApiError && err.status === 429 ? 'Too many attempts. Wait a minute and try again.' : (err as Error).message); }
        finally { setBusy(false); }
      }}>
        <h1><i />Keystone</h1>
        <p className="muted">Sign in to the content editor.</p>
        <label>User name<input id="login-user" autoComplete="username" value={userName} onChange={e => setUser(e.target.value)} placeholder="admin" required /></label>
        <label>Password<input id="login-password" type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required /></label>
        {error && <p className="err" role="alert">{error}</p>}
        <button className="pri" disabled={busy}>{busy ? 'Signing in…' : 'Sign in'}</button>
      </form>
    </div>
  );
}

function Shell() {
  const [me, setMe] = useState<Me | null | undefined>(undefined);
  const [config, setConfig] = useState<Config | null>(null);
  const [lang, setLang] = useState('en');
  const [db, setDb] = useState<'master' | 'web'>('master');
  const [view, setView] = useState<View>(parseHash);
  const [treeVersion, setTreeVersion] = useState(0);
  const [modal, setModal] = useState<React.ReactNode | null>(null);
  const { toast, node: toastNode } = useToast();

  const load = useCallback(async () => {
    try {
      const [m, c] = await Promise.all([api.me(), api.config()]);
      setConfig(c); setLang(l => c.languages.includes(l) ? l : c.defaultLanguage); setMe(m);
    } catch { setMe(null); }
  }, []);
  useEffect(() => { load(); }, [load]);
  useEffect(() => bindModal(setModal), []);
  useEffect(() => {
    const off = () => setMe(null);
    // Changing item or page with unsaved field changes asks first; Cancel puts the address back.
    let last = location.hash;
    const hash = async () => {
      if (location.hash === last) return;
      if (hasUnsaved()) {
        const target = location.hash;
        history.replaceState(null, '', last || location.pathname);
        if (!await confirmLeave()) return;
        history.replaceState(null, '', target);
      }
      last = location.hash;
      setView(parseHash());
    };
    const unload = (e: BeforeUnloadEvent) => { if (hasUnsaved()) { e.preventDefault(); e.returnValue = ''; } };
    window.addEventListener('beforeunload', unload);
    window.addEventListener('keystone:unauthorized', off);
    window.addEventListener('hashchange', hash);
    return () => { window.removeEventListener('keystone:unauthorized', off); window.removeEventListener('hashchange', hash); window.removeEventListener('beforeunload', unload); };
  }, []);

  if (me === undefined) return null;
  if (me === null || !config) return <Login onDone={load} />;

  const ctx: AppCtx = {
    me, config, lang, setLang, db, setDb, toast, modal: setModal, treeVersion,
    refreshTree: () => setTreeVersion(v => v + 1),
    select: id => { location.hash = `item/${id}`; document.body.classList.remove('tree'); },
  };
  const itemId = view.kind === 'item' ? view.id : null;

  return (
    <App.Provider value={ctx}>
      <header className="top">
        <button className="menu dark" onClick={() => document.body.classList.toggle('tree')} aria-label="Show content tree">☰ Tree</button>
        <div className="brand"><i />Keystone <small>Content Editor</small></div>
        <span className="who">Signed in as <b>{me.name}</b> · {me.role}</span>
        <label>Language
          <select value={lang} onChange={async e => { const l = e.target.value; if (await confirmLeave()) setLang(l); }}>{config.languages.map(l => <option key={l} value={l}>{langName(l)}</option>)}</select>
        </label>
        <div className="seg" role="group" aria-label="Database">
          {(['master', 'web'] as const).map(d => <button key={d} className={db === d ? 'on' : ''} onClick={async () => { if (await confirmLeave()) setDb(d); }}>{d === 'master' ? 'Master' : 'Web'}</button>)}
        </div>
        {me.role === 'Admin' && <button className={'dark' + (view.kind === 'users' ? ' on' : '')} onClick={() => { location.hash = 'users'; }}>Users</button>}
        {me.role !== 'Author' && <button className="pri" disabled={!itemId} onClick={() => itemId && setModal(<PublishDialog itemId={itemId} onClose={() => setModal(null)} />)}>Publish…</button>}
        <button className="dark" onClick={async () => { await api.logout(); setMe(null); }}>Sign out</button>
      </header>
      <div className="app">
        <aside>
          <button className="shut" onClick={() => document.body.classList.remove('tree')}>Close tree</button>
          <nav className="side-nav" aria-label="Tools" onClick={e => { if ((e.target as HTMLElement).closest('a')) document.body.classList.remove('tree'); }}>
            <a href="#analytics" aria-current={view.kind === 'analytics' ? 'page' : undefined}><span className="ic" aria-hidden="true">▦</span>Analytics</a>
            {view.kind === 'analytics' && <div className="sub">
              {([['overview', 'Overview', 'analytics'], ['pages', 'All pages', 'analytics/pages'], ['goals', 'Goals', 'analytics/goals'], ['campaigns', 'Campaigns', 'analytics/campaigns'], ['personalization', 'Personalization', 'analytics/personalization']] as const)
                .map(([k, l, h]) => <a key={k} href={'#' + h} aria-current={view.section === k ? 'page' : undefined}>{l}</a>)}
            </div>}
            <a href="#dictionary" aria-current={view.kind === 'dictionary' ? 'page' : undefined}><span className="ic" aria-hidden="true">Aa</span>Dictionary</a>
            {me.role !== 'Author' && <a href="#publishing" aria-current={view.kind === 'publishing' ? 'page' : undefined}><span className="ic" aria-hidden="true">⏱</span>Scheduled publishing</a>}
            {me.role === 'Admin' && <a href="#sites" aria-current={view.kind === 'sites' ? 'page' : undefined}><span className="ic" aria-hidden="true">◎</span>Sites</a>}
            {me.role === 'Admin' && <a href="#templates" aria-current={view.kind === 'templates' ? 'page' : undefined}><span className="ic" aria-hidden="true">▤</span>Templates</a>}
            {me.role === 'Admin' && <a href="#integrations" aria-current={view.kind === 'integrations' ? 'page' : undefined}><span className="ic" aria-hidden="true">⇄</span>Integrations</a>}
          </nav>
          <h2 className="side-h">Content</h2>
          <Tree selected={itemId} />
        </aside>
        <main>
          {view.kind === 'users' ? <UsersView /> : view.kind === 'templates' ? <TemplatesView /> : view.kind === 'sites' ? <SitesView /> : view.kind === 'publishing' ? <SchedulesView /> : view.kind === 'dictionary' ? <DictionaryView /> : view.kind === 'integrations' ? <IntegrationsView /> : view.kind === 'analytics' ? <AnalyticsView section={view.section} /> :
            itemId ? <ItemView key={itemId} id={itemId} /> : <div className="panel"><h1>Welcome, {me.name}</h1><p>Pick an item in the content tree to start editing.</p></div>}
        </main>
      </div>
      {modal}
      {toastNode}
    </App.Provider>
  );
}

createRoot(document.getElementById('root')!).render(<StrictMode><Shell /></StrictMode>);
