import { useCallback, useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useFocusTrap } from '../hooks/useFocusTrap';
import { Icons } from '../icons';
import {
	Activity,
	actionable,
	label,
	PendingRequests,
	SavedRules,
	type Audit,
	type InboxRequest,
	type Pane,
	type Snapshot,
} from './inboxPresentation';
import { useInboxAlerts } from './inboxAlerts';
import { InboxTabConnection } from './InboxTabConnection';
import './AuthenticationInbox.css';

const base = '/api/auth-inbox',
	sessionKey = 'orchestra.inbox.session';
function localSession() {
	try {
		return window.top === window ? sessionStorage.getItem(sessionKey) : null;
	} catch {
		return null;
	}
}
const panes: { id: Pane; title: string }[] = [
	{ id: 'pending', title: 'Pending' },
	{ id: 'rules', title: 'Saved rules' },
	{ id: 'activity', title: 'Activity' },
];

/** One inbox and one attention poll for the dashboard and every execution. */
export function useAuthenticationInbox() {
	const [view, setView] = useState<{ runId?: string } | null>(null);
	const [session, setSession] = useState(localSession);
	const [revision, setRevision] = useState(0);
	const connect = useCallback((value: string) => {
		try { sessionStorage.setItem(sessionKey, value); } catch { /* keep the session in this page if storage is unavailable */ }
		setSession(value);
	}, []);
	const open = useCallback((runId?: string) => setView({ runId }), []);
	const expire = useCallback(() => {
		try { sessionStorage.removeItem(sessionKey); } catch { /* optional storage */ }
		setSession(null);
	}, []);
	const alerts = useInboxAlerts(session, view !== null, revision, expire);
	useEffect(() => {
		const review = () => open();
		window.addEventListener('orchestra:review-inbox', review);
		return () => window.removeEventListener('orchestra:review-inbox', review);
	}, [open]);
	return { view, open, close: () => setView(null), session, connect, expire, alerts, revision, refresh: () => setRevision(n => n + 1) };
}

export default function AuthenticationInbox({ inbox, fromExecution }: { inbox: ReturnType<typeof useAuthenticationInbox>; fromExecution?: boolean }) {
	const { view, session, alerts } = inbox;
	const open = view !== null;
	const runId = view?.runId;
	const [pane, setPane] = useState<Pane>('pending');
	const [loaded, setLoaded] = useState<{ runId?: string; data: Snapshot }>(),
		[older, setOlder] = useState<Audit[] | null>(null);
	const snapshot = loaded?.runId === runId ? loaded?.data : undefined;
	const [error, setError] = useState(''),
		[readError, setReadError] = useState(''),
		[busy, setBusy] = useState(false);
	const generation = useRef(0);
	const tabButtons = useRef<Partial<Record<Pane, HTMLButtonElement | null>>>({});
	const trap = useFocusTrap<HTMLDivElement>(open, close);
	function close() {
		alerts.clearNotice();
		inbox.close();
	}
	useEffect(() => {
		setLoaded(undefined);
		setPane('pending');
		setOlder(null);
		setBusy(false);
		setError('');
		setReadError('');
		return () => { generation.current++; };
	}, [view, session]);
	useEffect(() => {
		if (!open || !session) return;
		const c = new AbortController();
		let timer: ReturnType<typeof setTimeout>;
		async function read() {
			try {
				const res = await fetch(runId ? `${base}/runs/${encodeURIComponent(runId)}/pending` : base, {
					signal: c.signal,
					cache: 'no-store',
					redirect: 'error',
					headers: { 'X-Orchestra-Inbox-Session': session! },
				});
				if (c.signal.aborted) return;
				if (res.status === 401) {
					inbox.expire();
					return;
				}
				if (!res.ok) throw new Error(`Inbox unavailable (${res.status}). Retrying…`);
				const data: Snapshot = runId
					? { pending: await res.json() as InboxRequest[], history: [], rules: [] }
					: await res.json();
				if (!c.signal.aborted) {
					setLoaded({ runId, data });
					setReadError('');
				}
			} catch {
				if (!c.signal.aborted) setReadError('Cannot reach the inbox. Retrying…');
			} finally {
				if (!c.signal.aborted) timer = setTimeout(read, 1500);
			}
		}
		void read();
		return () => {
			c.abort();
			clearTimeout(timer);
		};
	}, [view, runId, session, inbox.revision, inbox.expire]);
	async function send(path: string, method: string, body?: unknown) {
		if (busy || !session || readError) return;
		const rev = generation.current;
		setBusy(true);
		setError('');
		try {
			// Operator decisions must never enter the offline/retry queue.
			const res = await fetch(base + path, {
				method,
				cache: 'no-store',
				redirect: 'error',
				headers: { 'X-Orchestra-Inbox-Session': session, 'Content-Type': 'application/json' },
				body: body === undefined ? undefined : JSON.stringify(body),
			});
			if (rev !== generation.current) return;
			if (res.status === 401) {
				inbox.expire();
				return;
			}
			if (!res.ok)
				throw new Error(
					res.status === 409
						? 'This request changed or is no longer waiting.'
						: `Request failed (${res.status}).`,
				);
		} catch (e) {
			if (rev === generation.current) setError(e instanceof Error ? e.message : 'Request failed.');
		} finally {
			if (rev === generation.current) {
				setBusy(false);
				inbox.refresh();
			}
		}
	}
	function decide(r: InboxRequest, decision: string) {
		void send(`/${encodeURIComponent(r.id)}/decision`, 'POST', { group: r.group, decision });
	}
	const events = older ?? snapshot?.history ?? [];
	async function loadOlder() {
		if (busy || !events.length || !session) return;
		const rev = generation.current;
		setBusy(true);
		setError('');
		try {
			const res = await fetch(`${base}?before=${events[events.length - 1].sequence}`, {
				cache: 'no-store',
				redirect: 'error',
				headers: { 'X-Orchestra-Inbox-Session': session },
			});
			if (rev !== generation.current) return;
			if (res.status === 401) {
				inbox.expire();
				return;
			}
			if (!res.ok) throw new Error(`History unavailable (${res.status}).`);
			const data: Snapshot = await res.json();
			if (rev === generation.current) setOlder(data.history);
		} catch (e) {
			if (rev === generation.current) setError(e instanceof Error ? e.message : 'History unavailable.');
		} finally {
			if (rev === generation.current) setBusy(false);
		}
	}
	const alertState = alerts.blocked
		? 'Needs attention'
		: alerts.unavailable
			? 'Unavailable'
			: alerts.enabled
				? 'On'
				: alerts.ready
					? 'Off'
					: 'Checking…';
	const count = snapshot?.pending.length ?? 0;
	const rules = snapshot?.rules.length ?? 0;
	function select(next: Pane, focus = false) {
		setPane(next);
		if (focus) tabButtons.current[next]?.focus();
	}
	return (
		<>
			<button type="button" className="btn" onClick={() => inbox.open()}>
				<Icons.Lock />
				Authentication inbox
				{alerts.pendingCount > 0 ? (
					<span className="inbox-notice">{alerts.pendingCount} pending</span>
				) : (
					alerts.notice && (
						<span className="inbox-notice" title={label(alerts.notice)}>
							New
						</span>
					)
				)}
			</button>
			{open &&
				createPortal(
					<div className="modal-overlay visible" ref={trap}>
						<section
							className="modal inbox-modal"
							role="dialog"
							aria-modal="true"
							aria-labelledby="inbox-heading"
						>
							<header className="inbox-header">
								<span className="inbox-emblem" aria-hidden="true">
									<Icons.Shield />
								</span>
								<div>
									<span className="inbox-kicker">Workspace access</span>
									<h2 id="inbox-heading">Authentication inbox</h2>
								</div>
								<button
									type="button"
									className="modal-close"
									onClick={close}
									aria-label="Close authentication inbox"
								>
									<Icons.X />
								</button>
							</header>
							{!session ? (
								<InboxTabConnection available={alerts.terminalPairing} onConnected={inbox.connect} />
							) : runId ? (
								<div className="inbox-content">
									<h3>Access requests for this run</h3>
									<p>Run <code>{runId}</code>. Review each request before granting access.</p>
									{(readError || error) && <p className="inbox-error" role="alert">{readError || error}</p>}
									{snapshot ? count > 0 ? <>
										<p>Allow once applies to one request. Remembering access also covers matching requests.</p>
										<PendingRequests requests={snapshot.pending} busy={busy || !!readError} decide={decide} />
									</> : <p role="status">No pending access requests for this run.</p>
										: !readError && <p role="status">Loading access requests…</p>}
									<button type="button" className="btn" onClick={close}>{fromExecution ? 'Back to execution' : 'Back to dashboard'}</button>
								</div>
							) : (
								<>
									<div className="inbox-tabs" role="tablist" aria-label="Inbox views">
										{panes.map(({ id, title }, i) => (
											<button
												type="button"
												key={id}
												role="tab"
												ref={(el) => {
													tabButtons.current[id] = el;
												}}
												id={`inbox-tab-${id}`}
												aria-selected={pane === id}
												aria-controls={`inbox-panel-${id}`}
												tabIndex={pane === id ? 0 : -1}
												onClick={() => select(id)}
												onKeyDown={(e) => {
													const to =
														e.key === 'Home'
															? 0
															: e.key === 'End'
																? 2
																: e.key === 'ArrowRight'
																	? (i + 1) % 3
																	: e.key === 'ArrowLeft'
																		? (i + 2) % 3
																		: -1;
													if (to >= 0) {
														e.preventDefault();
														select(panes[to].id, true);
													}
												}}
											>
												{title}
												{id !== 'activity' && snapshot && (
													<span>{id === 'pending' ? count : rules}</span>
												)}
											</button>
										))}
									</div>
									<div className="inbox-content">
										{(readError || error) && (
											<p className="inbox-error" role="alert">
												{readError || error}
											</p>
										)}
										{alerts.notice && (
											<div className="inbox-signal">
												<span>
													Latest alert: <b>{label(alerts.notice)}</b>
												</span>
												<button
													type="button"
													onClick={() => {
														select(
															actionable(alerts.notice) ? 'pending' : 'activity',
															true,
														);
														alerts.clearNotice();
													}}
												>
													Review
												</button>
												<button
													type="button"
													aria-label="Dismiss alert"
													onClick={alerts.clearNotice}
												>
													×
												</button>
											</div>
										)}
										{typeof snapshot?.autoApprove === 'boolean' && (
											<details className="inbox-alert-settings inbox-mode">
												<summary>
													<Icons.Shield /><b>Approval mode</b>
													<span className={'inbox-badge ' + (snapshot.autoApprove ? 'attention' : 'neutral')}>
														{snapshot.autoApprove ? 'Auto-approve on' : 'Manual review'}
													</span>
												</summary>
												<div>
													<p>Auto-approve grants all pending and future tool-access requests in this inbox, across all workflows. It stays on after restart. Microsoft sign-in and MFA still require you.</p>
													<div className="inbox-actions">
														<button type="button" className="btn" disabled={busy || !!readError}
															onClick={() => void send('/auto-approve', 'PUT', { enabled: !snapshot.autoApprove })}>
															{snapshot.autoApprove ? 'Turn off auto-approve' : 'Enable auto-approve'}
														</button>
													</div>
												</div>
											</details>
										)}
										{!snapshot ? (
											!readError && <p role="status">Loading inbox…</p>
										) : (
											<div
												id={`inbox-panel-${pane}`}
												role="tabpanel"
												aria-labelledby={`inbox-tab-${pane}`}
												tabIndex={0}
											>
												{pane === 'pending' &&
													(count ? (
														<>
															<div className="inbox-section-intro">
																<h3>
																	{count}{' '}
																	{count === 1 ? 'request needs' : 'requests need'}{' '}
																	attention
																</h3>
																<p>Review the account and tools before continuing.</p>
															</div>
															<PendingRequests
																requests={snapshot.pending}
																busy={busy || !!readError}
																decide={decide}
															/>
														</>
													) : (
														<div className="inbox-empty">
															<span className="inbox-check">
																<Icons.Check />
															</span>
															<div>
																<h3>No pending requests.</h3>
																<p>Nothing needs your approval or sign-in right now.</p>
																{rules > 0 && (
																	<button
																		type="button"
																		className="inbox-link"
																		onClick={() => select('rules', true)}
																	>
																		View {rules} saved{' '}
																		{rules === 1 ? 'rule' : 'rules'} →
																	</button>
																)}
															</div>
														</div>
													))}
												{pane === 'pending' && !!snapshot.connectionsOutsideInbox?.length && (
													<details className="inbox-detail inbox-coverage">
														<summary>Connections outside this inbox ({snapshot.connectionsOutsideInbox.length})</summary>
														<p>{snapshot.connectionsOutsideInbox.join(', ')}.</p>
														<p>These connections may show their own sign-in window when used. To start Microsoft sign-in from this inbox, use a hosted Entra connection with <code>auth.approvalInbox</code> enabled.</p>
													</details>
												)}
												{pane === 'rules' && (
													<>
														<div className="inbox-section-intro">
															<h3>{rules ? 'Saved access' : 'No saved rules.'}</h3>
															<p>
																{rules
																	? 'These workflow steps can use the listed tools without asking again until the rule expires.'
																	: 'A rule appears here when you remember access for a step.'}
															</p>
														</div>
														<SavedRules
															rules={snapshot.rules}
															busy={busy || !!readError}
															revoke={(id) =>
																void send(`/rules/${encodeURIComponent(id)}`, 'DELETE')
															}
														/>
													</>
												)}
												{pane === 'activity' && (
													<>
														<div className="inbox-section-intro">
															<h3>{older ? 'Earlier activity' : 'Recent activity'}</h3>
															<p>
																{events.length
																	? 'Events on this page are grouped by request. Expand a row to see its timeline.'
																	: older
																		? 'You’ve reached the beginning of the history.'
																		: 'Authentication events will appear here.'}
															</p>
														</div>
														<Activity history={events} />
														<div className="inbox-page">
															{older && (
																<button
																	className="btn"
																	disabled={busy}
																	onClick={() => setOlder(null)}
																>
																	Latest events
																</button>
															)}
															{events.length >= 50 && (
																<button
																	className="btn"
																	disabled={busy}
																	onClick={() => void loadOlder()}
																>
																	Older events
																</button>
															)}
														</div>
													</>
												)}
											</div>
										)}
									</div>
									<details className="inbox-alert-settings">
										<summary>
											<Icons.Settings />
											<b>Desktop alerts</b>
											<span
												className={
													'inbox-badge ' +
													(alerts.blocked ? 'issue' : alerts.enabled ? 'success' : 'neutral')
												}
											>
												{alertState}
											</span>
										</summary>
										<div>
											<p>
												{alerts.native
													? 'Windows can notify you while the host is running, even after you disconnect the window.'
													: alerts.unavailable
														? 'This browser does not support desktop notifications.'
														: 'Browser alerts require permission and an open dashboard tab.'}
											</p>
											<div className="inbox-actions">
												<button
													className="btn"
													disabled={!alerts.ready || alerts.working || alerts.unavailable}
													onClick={() => void alerts.change(false)}
												>
													{alerts.enabled ? 'Turn off alerts' : 'Enable desktop alerts'}
												</button>
												{alerts.enabled && (
													<button
														className="btn"
														disabled={alerts.working}
														onClick={() => void alerts.change(true)}
													>
														Send test
													</button>
												)}
											</div>
											{alerts.feedback && <p role="status">{alerts.feedback}</p>}
										</div>
									</details>
								</>
							)}
						</section>
					</div>,
					document.body,
				)}
		</>
	);
}
