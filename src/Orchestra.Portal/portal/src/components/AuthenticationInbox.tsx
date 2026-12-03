import { useEffect, useRef, useState } from 'react';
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
	type Pane,
	type Snapshot,
} from './inboxPresentation';
import { useInboxAlerts } from './inboxAlerts';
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

export default function AuthenticationInbox() {
	const [open, setOpen] = useState(false),
		[pane, setPane] = useState<Pane>('pending'),
		[session, setSession] = useState(localSession);
	const [snapshot, setSnapshot] = useState<Snapshot>(),
		[older, setOlder] = useState<Audit[] | null>(null);
	const [error, setError] = useState(''),
		[readError, setReadError] = useState(''),
		[busy, setBusy] = useState(false),
		[reload, setReload] = useState(0);
	const generation = useRef(0);
	const tabButtons = useRef<Partial<Record<Pane, HTMLButtonElement | null>>>({});
	const trap = useFocusTrap<HTMLDivElement>(open, close);
	const alerts = useInboxAlerts(session, open);
	function close() {
		generation.current++;
		setOpen(false);
		setSnapshot(undefined);
		setOlder(null);
		setBusy(false);
		setError('');
		setReadError('');
	}
	function show(next: Pane = 'pending') {
		setOpen(true);
		setPane(next);
		setOlder(null);
		setError('');
	}
	useEffect(() => {
		const review = () => show();
		window.addEventListener('orchestra:review-inbox', review);
		return () => window.removeEventListener('orchestra:review-inbox', review);
	}, []);
	function expire() {
		generation.current++;
		try {
			sessionStorage.removeItem(sessionKey);
		} catch {
			/* optional storage */
		}
		setSession(null);
		setSnapshot(undefined);
		setOlder(null);
		setBusy(false);
		setError('');
		setReadError('');
	}
	useEffect(() => {
		if (!open || !session) return;
		const c = new AbortController();
		let timer: ReturnType<typeof setTimeout>;
		async function read() {
			try {
				const res = await fetch(base, {
					signal: c.signal,
					cache: 'no-store',
					redirect: 'error',
					headers: { 'X-Orchestra-Inbox-Session': session! },
				});
				if (c.signal.aborted) return;
				if (res.status === 401) {
					expire();
					return;
				}
				if (!res.ok) throw new Error(`Inbox unavailable (${res.status}). Retrying…`);
				const data: Snapshot = await res.json();
				if (!c.signal.aborted) {
					setSnapshot(data);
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
	}, [open, session, reload]);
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
				expire();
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
				setReload((n) => n + 1);
			}
		}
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
				expire();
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
			<button type="button" className="btn" onClick={() => show()}>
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
									onClick={() => {
										alerts.clearNotice();
										close();
									}}
									aria-label="Close authentication inbox"
								>
									<Icons.X />
								</button>
							</header>
							{!session ? (
								<div className="inbox-content">
									<h3>Open a connected window</h3>
									<p>
										Open Orchestra from its desktop shortcut to review requests. For a browser tab,
										use <code>orchestra open --browser</code>.
									</p>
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
																decide={(r, d) =>
																	void send(
																		`/${encodeURIComponent(r.id)}/decision`,
																		'POST',
																		{ group: r.group, decision: d },
																	)
																}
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
