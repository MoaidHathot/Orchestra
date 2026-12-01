import React, { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useFocusTrap } from '../hooks/useFocusTrap';
import { Icons } from '../icons';

interface Request {
  id: string; created: string; server: string; endpoint: string; tenant: string; client: string;
  scopes: string[]; tools: string[]; state: string; group?: string; decision?: string; account?: string; code?: string; correlationId?: string; reviewedBy?: string; grantRequestId?: string; tool?: string;
  requester: { workflow: string; version: string; runId: string; step: string; trigger: string; purpose: string; definitionHash?: string };
}
interface Audit { sequence: number; at: string; request: Request }
interface Snapshot { pending: Request[]; history: Audit[]; rules: { id: string; expires: string; scope: Request }[] }
const base = '/api/auth-inbox';
const sessionKey = 'orchestra.inbox.session';
function localSession() { try { return window.top === window ? sessionStorage.getItem(sessionKey) : null; } catch { return null; } }

function RequestDetails({ r }: { r: Request }) {
  return <><strong>{r.requester.workflow} → {r.requester.step}</strong> · {r.server} ({r.tools.join(', ')})
    {r.tool && <div>Requesting tool: {r.tool}</div>}
    <p>{r.requester.purpose}</p>
    <div>Run: {r.requester.runId} · Trigger: {r.requester.trigger} · Workflow version: {r.requester.version}</div>
    <div>Endpoint: {r.endpoint} · Account: {r.account ?? 'Not yet selected'}</div>
    <div>Tenant: {r.tenant} · Client: {r.client} · Scopes: {r.scopes.join(', ')}</div>
    {r.reviewedBy && <div>Reviewed by: {r.reviewedBy.startsWith('local-session:') ? 'Local Orchestra session' : r.reviewedBy}</div>}{r.grantRequestId && <div>Saved rule from request: {r.grantRequestId}</div>}
    {r.code && <div>{r.code}</div>}{r.correlationId && <div>Correlation ID: {r.correlationId}</div>}</>;
}

export default function AuthenticationInbox() {
  const [open, setOpen] = useState(false);
  const [notice, setNotice] = useState('');
  const [session, setSession] = useState(localSession);
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [older, setOlder] = useState<Audit[] | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [desktop, setDesktop] = useState(false);
  const last = useRef({ instance: '', sequence: 0 });
  const trap = useFocusTrap<HTMLDivElement>(open, close);
  const refresh = useRef(0);
  function close() { refresh.current++; setOpen(false); setSnapshot(undefined); setOlder(null); setError(''); setBusy(false); }
  useEffect(() => {
    const c = new AbortController(); let timer: ReturnType<typeof setTimeout>;
    async function read() {
      try {
        const res = await fetch(`${base}/notice?instance=${last.current.instance}&after=${last.current.sequence}`, { signal: c.signal, cache: 'no-store' });
        if (res.ok) {
          const value = await res.json(); if (c.signal.aborted) return;
          if (last.current.instance !== value.instance) last.current = { instance: value.instance, sequence: 0 };
          for (const n of value.notices) {
            last.current.sequence = n.sequence;
            setNotice(n.state);
            if (desktop && typeof Notification !== 'undefined' && Notification.permission === 'granted')
              new Notification('Orchestra authentication inbox', { body: n.state, tag: `orchestra-auth-${value.instance}-${n.sequence}` });
          }
        }
      } catch { /* Reconnect and read the authoritative inbox. */ }
      finally { if (!c.signal.aborted) timer = setTimeout(read, 3000); }
    }
    void read(); return () => { c.abort(); clearTimeout(timer); };
  }, [desktop]);
  useEffect(() => {
    if (!open || !session) return;
    const c = new AbortController(); let timer: ReturnType<typeof setTimeout>;
    async function read() {
      try {
        const res = await fetch(base, { signal: c.signal, cache: 'no-store', redirect: 'error', headers: { 'X-Orchestra-Inbox-Session': session! } });
        if (res.status === 401 && !c.signal.aborted) { try { sessionStorage.removeItem(sessionKey); } catch { /* optional storage */ } setSession(null); setSnapshot(undefined); setOlder(null); return; }
        if (!res.ok) throw new Error(`Inbox unavailable (${res.status})`);
        const data = await res.json(); if (!c.signal.aborted) setSnapshot(data);
      } catch (e) { if (!c.signal.aborted) setError(String(e)); }
      finally { if (!c.signal.aborted) timer = setTimeout(read, 1000); }
    }
    void read(); return () => { c.abort(); clearTimeout(timer); };
  }, [open, session]);
  async function send(path: string, method: string, body?: unknown) {
    const revision = refresh.current; setBusy(true); setError('');
    try {
      // Operator actions must never enter the general-purpose client's offline/retry queue.
      const res = await fetch(base + path, { method, cache: 'no-store', redirect: 'error', headers: { 'X-Orchestra-Inbox-Session': session!, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
      if (!res.ok) throw new Error(res.status === 409 ? 'This request changed or is no longer waiting.' : `Request failed (${res.status})`);
    } catch (e) { if (revision === refresh.current) setError(String(e)); }
    finally { if (revision === refresh.current) setBusy(false); }
  }
  async function loadOlder() {
    const current = history[history.length - 1]; if (!current) return;
    const revision = refresh.current; setBusy(true);
    try {
      const res = await fetch(`${base}?before=${current.sequence}`, { cache: 'no-store', redirect: 'error', headers: { 'X-Orchestra-Inbox-Session': session! } });
      if (!res.ok) throw new Error(`History unavailable (${res.status})`);
      const data: Snapshot = await res.json(); if (revision === refresh.current) { if (data.history.length) setOlder(data.history); else setError('End of history.'); }
    } catch (e) { if (revision === refresh.current) setError(String(e)); }
    finally { if (revision === refresh.current) setBusy(false); }
  }
  const history = older ?? snapshot?.history ?? [];
  const signIns = new Set<string>();
  return <><button className="btn" onClick={() => { setOpen(true); setNotice(''); }}><Icons.Lock />Authentication inbox{notice && <span className="inbox-notice" title={`Latest notification: ${notice}`} aria-label={`Latest notification: ${notice}`}>New</span>}</button>
    {open && createPortal(<div className="modal-overlay visible" ref={trap}><section className="modal modal-lg" role="dialog" aria-modal="true" aria-label="Authentication inbox">
      <header className="modal-header"><h2>Authentication inbox</h2><button className="modal-close" onClick={close} aria-label="Close authentication inbox">×</button></header>
      <div className="modal-body" style={{ overflowWrap: 'anywhere' }}>
        {notice && <p role="status">Latest notification: {notice}</p>}
        {!session ? <p>Open Orchestra from its desktop shortcut to review requests. For a browser tab, use <code>orchestra open --browser</code>.</p> : !snapshot ?
          <p role="status">Loading requests…</p> : <>
          {typeof Notification !== 'undefined' && <button className="btn" disabled={desktop} onClick={async () => { if (await Notification.requestPermission() === 'granted') setDesktop(true); else setError('Desktop notifications were not enabled.'); }}>Enable desktop notifications</button>}
          <h3>Needs your attention</h3>{!snapshot.pending.length && <p>No pending requests.</p>}
          {snapshot.pending.map(r => { const sign = r.state === 'AwaitingSignIn' || r.state === 'SigningIn'; const showSign = sign && r.group && !signIns.has(r.group); if (r.group && sign) signIns.add(r.group);
            const decide = (d: string) => send(`/${r.id}/decision`, 'POST', { group: r.group, decision: d });
            return <article className="card" key={r.id}><RequestDetails r={r}/><p>{r.state}</p>
              {showSign && <button className="btn" disabled={busy || r.state === 'SigningIn'} onClick={() => void decide('sign-in')}>Sign in to {r.server}</button>}
              {!sign && <><button className="btn" disabled={busy} onClick={() => void decide('allow-once')}>Allow once</button> <button className="btn" disabled={busy || !r.requester.definitionHash} onClick={() => void decide('remember')}>Remember for this step (30 days)</button></>}
              {' '}<button className="btn" disabled={busy || r.state === 'SigningIn'} onClick={() => void decide('deny')}>Deny</button></article>;
          })}
          <h3>Saved rules</h3>{!snapshot.rules.length && <p>No saved rules.</p>}{snapshot.rules.map(rule => <article key={rule.id}><RequestDetails r={rule.scope}/><p>Expires {new Date(rule.expires).toLocaleString()} <button className="btn" disabled={busy} onClick={() => void send(`/rules/${rule.id}`, 'DELETE')}>Revoke</button></p></article>)}
          <h3>Audit history</h3>{history.map(e => <details key={e.sequence}><summary>{new Date(e.at).toLocaleString()} · {e.request.requester.step} · {e.request.state}</summary><RequestDetails r={e.request}/><p>Request: {e.request.id} · Decision: {e.request.decision ?? '—'}</p></details>)}
          {history.length >= 50 && <button className="btn" disabled={busy} onClick={() => void loadOlder()}>Older events</button>}
          {older && <button className="btn" onClick={() => { setOlder(null); setError(''); }}>Latest events</button>}
        </>}{error && <p role="alert">{error}</p>}
      </div></section></div>, document.body)}</>;
}
