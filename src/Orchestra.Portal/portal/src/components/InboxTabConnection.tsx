import { useEffect, useRef, useState } from 'react';

export function InboxTabConnection({ available, onConnected }: { available: boolean | null; onConnected: (session: string) => void }) {
	const [requestId, setRequestId] = useState('');
	const [code, setCode] = useState('');
	const [error, setError] = useState('');
	const [busy, setBusy] = useState(false);
	const pending = useRef<AbortController | null>(null);
	const codeInput = useRef<HTMLInputElement>(null);
	useEffect(() => () => pending.current?.abort(), []);
	useEffect(() => { if (requestId) codeInput.current?.focus(); }, [requestId]);

	async function submit(redeem: boolean) {
		if (pending.current || !available) return;
		const c = new AbortController();
		pending.current = c;
		setBusy(true);
		setError('');
		try {
			const response = await fetch('/api/auth-inbox/pairing' + (redeem ? '/redeem' : ''), {
				method: 'POST', mode: 'same-origin', redirect: 'error', cache: 'no-store', signal: c.signal,
				...(redeem ? { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ requestId, code }) } : {}),
			});
			if (response.status === 429) throw new Error('Too many code requests. Wait a moment before requesting another.');
			if (response.status === 401) throw new Error('That code is incorrect or expired. Try again or request a new code.');
			if (!response.ok) throw new Error('Cannot connect to the portal terminal. Check that it is still running.');
			const result = await response.json();
			if (c.signal.aborted) return;
			setCode('');
			if (redeem) onConnected(result.session);
			else setRequestId(result.requestId);
		} catch (e) {
			if (!c.signal.aborted) setError(e instanceof Error ? e.message : 'Could not connect this tab.');
		} finally {
			pending.current = null;
			if (!c.signal.aborted) setBusy(false);
		}
	}

	if (available === null && window.top === window) return <div className="inbox-content"><p role="status">Checking how to connect this tab…</p></div>;
	if (!available || window.top !== window) return <div className="inbox-content">
		<h3>Open a connected window</h3>
		<p>Use <code>orchestra open --browser</code> to connect a browser tab to the running portal, or open Orchestra from its desktop shortcut.</p>
	</div>;
	return <div className="inbox-content">
		<h3>Connect this tab</h3>
		<p>{requestId ? 'Enter the eight-digit code shown in the terminal running Orchestra. It expires after two minutes.'
			: 'Request a code from the terminal running Orchestra to review access requests in this tab.'}</p>
		<form className="inbox-pairing" onSubmit={e => { e.preventDefault(); void submit(Boolean(requestId)); }}>
			{requestId && <label>Connection code <input ref={codeInput} type="text" inputMode="numeric" autoComplete="one-time-code" maxLength={8}
				value={code} onChange={e => setCode(e.target.value)} /></label>}
			<button type="submit" className="btn" disabled={busy || (!!requestId && !/^\d{8}$/.test(code))}>{requestId ? 'Connect tab' : 'Show code in terminal'}</button>
			{requestId && <button type="button" className="inbox-link" disabled={busy} onClick={() => void submit(false)}>Request a new code</button>}
		</form>
		{error && <p className="inbox-error" role="alert">{error}</p>}
	</div>;
}
