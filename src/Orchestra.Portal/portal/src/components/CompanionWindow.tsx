import React, { useCallback, useEffect, useRef, useState } from 'react';
import './CompanionWindow.css';

type Companion = { id: string; title: string; url: string; openIn: 'workspace' | 'external'; state: string };
const storageKey = 'orchestra.companion.selected.v1';
function saved(): string | null { try { return localStorage.getItem(storageKey); } catch { return null; } }
function safeApp(value: unknown): value is Companion {
  if (!value || typeof value !== 'object') return false;
  const app = value as Partial<Companion>;
  if (typeof app.id !== 'string' || !app.id || typeof app.title !== 'string' || typeof app.url !== 'string' || typeof app.state !== 'string' || !['workspace', 'external'].includes(app.openIn ?? '')) return false;
  try { const u = new URL(app.url); return ['https:', 'http:'].includes(u.protocol) && !u.username && !u.password && !u.search && !u.hash; } catch { return false; }
}
function canEmbed(app: Companion) { return app.openIn === 'workspace' && new URL(app.url).origin !== location.origin; }
function online(app: Companion) { return app.state === 'ready' || app.state === 'running'; }

/** The host owns the processes. This window owns only which already-configured views are visible. */
export default function CompanionWindow({ children }: { children: React.ReactNode }) {
  const [apps, setApps] = useState<Companion[]>([]);
  const [selected, setSelected] = useState<string | null>(saved);
  const [visited, setVisited] = useState(() => new Set<string>(selected ? [selected] : []));
  const [revisions, setRevisions] = useState<Record<string, number>>({});
  const [disconnected, setDisconnected] = useState(false);
  const buttons = useRef(new Map<string | null, HTMLButtonElement>());
  const controllers = useRef<AbortController | null>(null);
  const refresh = useCallback(async () => {
    controllers.current?.abort();
    const c = new AbortController(); controllers.current = c;
    try {
      const response = await fetch('/api/portal/companions', { cache: 'no-store', signal: c.signal });
      if (!response.ok) throw new Error('Unavailable');
      const list: unknown = await response.json();
      if (!Array.isArray(list)) throw new Error('Invalid catalog');
      if (!c.signal.aborted) { setApps(list.filter(safeApp)); setDisconnected(false); }
    } catch { if (!c.signal.aborted) setDisconnected(true); }
  }, []);
  useEffect(() => {
    void refresh(); const timer = setInterval(() => { if (!document.hidden) void refresh(); }, 5000);
    const focus = () => { if (!document.hidden) void refresh(); };
    document.addEventListener('visibilitychange', focus);
    return () => { clearInterval(timer); document.removeEventListener('visibilitychange', focus); controllers.current?.abort(); };
  }, [refresh]);

  const active = apps.some(a => a.id === selected && canEmbed(a)) ? selected : null;
  const activeApp = apps.find(a => a.id === active);
  const probeUrl = activeApp && online(activeApp) ? activeApp.url : null;
  const revision = active === null ? 0 : revisions[active] ?? 0;
  const [unreachable, setUnreachable] = useState<string | null>(null);
  useEffect(() => {
    setUnreachable(null);
    if (!probeUrl) return;
    // A cross-origin iframe fires load even on failure. A credential-free HEAD from the
    // actual browser can identify a network failure, but cannot prove the page permits embedding.
    let current = true; const c = new AbortController(); const timer = setTimeout(() => c.abort(), 4000);
    void fetch(probeUrl, { method: 'HEAD', mode: 'no-cors', credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer', signal: c.signal })
      .catch(() => { if (current) setUnreachable(probeUrl); }).finally(() => clearTimeout(timer));
    return () => { current = false; clearTimeout(timer); c.abort(); };
  }, [probeUrl, revision]);
  const choose = (id: string | null) => {
    setSelected(id); if (id !== null) setVisited(old => new Set(old).add(id));
    try { if (id === null) localStorage.removeItem(storageKey); else localStorage.setItem(storageKey, id); } catch { /* Storage is optional. */ }
  };
  useEffect(() => {
    const review = () => {
      if (location.hash !== '#authentication-inbox') return;
      choose(null); history.replaceState(history.state, '', location.pathname + location.search);
      window.dispatchEvent(new Event('orchestra:review-inbox'));
    };
    const fromWorker = (e: MessageEvent) => { if (e.data === 'orchestra:review-inbox') location.hash = 'authentication-inbox'; };
    window.addEventListener('hashchange',review); navigator.serviceWorker?.addEventListener('message',fromWorker); review();
    return () => { window.removeEventListener('hashchange',review); navigator.serviceWorker?.removeEventListener('message',fromWorker); };
  }, []);
  const tabs = [null, ...apps.filter(canEmbed).map(a => a.id)];
  const domId = (id: string | null) => id === null ? 'dashboard' : `service-${encodeURIComponent(id)}`;
  const tab = (id: string | null, title: string) => <button key={domId(id)} role="tab" type="button"
    ref={el => { if (el) buttons.current.set(id, el); else buttons.current.delete(id); }}
    id={`tab-${domId(id)}`} aria-selected={active === id} aria-controls={`panel-${domId(id)}`} tabIndex={active === id ? 0 : -1}
    onClick={() => choose(id)} onKeyDown={event => {
      const index = tabs.indexOf(id);
      const next = event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1 : event.key === 'ArrowRight' ? (index + 1) % tabs.length : event.key === 'ArrowLeft' ? (index + tabs.length - 1) % tabs.length : -1;
      if (next >= 0) { event.preventDefault(); choose(tabs[next]); buttons.current.get(tabs[next])?.focus(); }
    }}>{title}</button>;

  return <div className="companion-window">
    {apps.length > 0 && <nav className="companion-nav" aria-label="Orchestra apps">
      <span className="companion-label" aria-hidden="true">Apps</span>
      <div role="tablist" aria-label="App tabs">{tab(null, 'Dashboard')}{apps.filter(canEmbed).map(a => tab(a.id, a.title))}</div>
      {apps.filter(a => !canEmbed(a)).map(a => <a key={a.id} href={a.url} target="_blank" rel="noopener noreferrer" aria-label={`Open ${a.title} in browser`}>{a.title} ↗</a>)}
    </nav>}
    <div className="companion-panel" role={apps.length ? 'tabpanel' : undefined} aria-labelledby={apps.length ? 'tab-dashboard' : undefined} id="panel-dashboard" hidden={active !== null}>{children}</div>
    {apps.filter(canEmbed).map(app => <section key={app.id} id={`panel-${domId(app.id)}`} className="companion-panel companion-view" role="tabpanel" aria-labelledby={`tab-${domId(app.id)}`} hidden={active !== app.id}>
      <div className="companion-tools"><strong>{app.title}</strong>
        <span role="status">{disconnected ? 'Cannot refresh service status' : !online(app) ? `${app.title} is unavailable` : unreachable === app.url ? 'Cannot reach dashboard from this browser' : 'Service running'}</span>
        <button type="button" className="btn" onClick={() => { void refresh(); setRevisions(v => ({ ...v, [app.id]: (v[app.id] ?? 0) + 1 })); }}>Retry</button>
        <a href={app.url} target="_blank" rel="noopener noreferrer">Open in browser ↗</a>
      </div>
      {online(app) && visited.has(app.id) && <iframe key={`${app.url}:${revisions[app.id] ?? 0}`} src={app.url} title={app.title}
        referrerPolicy="no-referrer" sandbox="allow-scripts allow-same-origin allow-forms" />}
      {!online(app) && <p className="companion-message">Check the managed service, then retry. Its tab will stay here.</p>}
    </section>)}
  </div>;
}
