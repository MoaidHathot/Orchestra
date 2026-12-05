import { useCallback, useEffect, useRef, useState } from 'react';
import { actionable, label, type InboxRunWait } from './inboxPresentation';

export const inboxRoute = '#authentication-inbox';
const preferenceKey = 'orchestra.inbox.browser-alerts.v1';
const cursorKey = 'orchestra.inbox.notice-cursor.v1';
interface Status {
	available: boolean;
	enabled: boolean;
	problem: string | null;
}
interface Cursor {
	instance: string;
	sequence: number;
}
function readCursor(): Cursor {
	try {
		const c = JSON.parse(sessionStorage.getItem(cursorKey) ?? 'null');
		if (typeof c?.instance === 'string' && Number.isSafeInteger(c.sequence)) return c;
	} catch {
		/* optional storage */
	}
	return { instance: '', sequence: 0 };
}
function browserOptIn() {
	try {
		return localStorage.getItem(preferenceKey) === 'on';
	} catch {
		return false;
	}
}
function permission() {
	return typeof Notification === 'undefined' ? 'unavailable' : Notification.permission;
}
function message(state: string) {
	return state === 'test'
		? 'Test notification. Open the inbox to review authentication requests.'
		: actionable(state)
			? `${label(state)}. Open the inbox to review the request.`
			: 'Authentication needs attention. Check Activity in the inbox.';
}

export async function showBrowserAlert(state: string, tag: string) {
	if (permission() !== 'granted') throw new Error('Allow notifications for this site in your browser settings.');
	const options = { body: message(state), tag, icon: '/icons/orchestra-192.png' };
	const registration = await navigator.serviceWorker?.getRegistration();
	if (registration?.active && typeof registration.showNotification === 'function') {
		await registration.showNotification('Orchestra authentication inbox', options);
		return;
	}
	const notification = new Notification('Orchestra authentication inbox', options);
	notification.onclick = () => {
		window.focus();
		window.location.hash = inboxRoute;
		notification.close();
	};
}

const noWaits: InboxRunWait[] = [];

export function useInboxAlerts(session: string | null, open: boolean, revision = 0, onExpired?: () => void) {
	const [delivery, setDelivery] = useState<Status | null>(null);
	const [browserOn, setBrowserOn] = useState(browserOptIn);
	const [browserPermission, setBrowserPermission] = useState(permission);
	const [notice, setNotice] = useState('');
	const [pendingCount, setPendingCount] = useState(0);
	const [waits, setWaits] = useState<InboxRunWait[]>(noWaits);
	const [terminalPairing, setTerminalPairing] = useState<boolean | null>(null);
	const [feedback, setFeedback] = useState('');
	const [settingsUnavailable, setSettingsUnavailable] = useState(false);
	const [working, setWorking] = useState(false);
	const cursor = useRef<Cursor>(readCursor());
	const settingsEpoch = useRef(0);
	const channel = useRef({ browserOn, delivery });
	channel.current = { browserOn, delivery };
	const request = useCallback(
		async (suffix: string, method: 'GET' | 'POST', body?: unknown, signal?: AbortSignal): Promise<Status> => {
			const r = await fetch('/api/auth-inbox/notifications' + suffix, {
				method,
				signal,
				redirect: 'error',
				cache: 'no-store',
				headers: {
					'X-Orchestra-Inbox-Session': session!,
					...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
				},
				body: body === undefined ? undefined : JSON.stringify(body),
			});
			if (!r.ok) throw new Error('Could not read notification settings. Reopen Orchestra and try again.');
			return r.json();
		},
		[session],
	);
	useEffect(() => {
		if (!session) {
			setDelivery(null);
			return;
		}
		const c = new AbortController();
		let timer: ReturnType<typeof setTimeout>;
		async function read() {
			const epoch = settingsEpoch.current;
			let retry = false;
			try {
				const status = await request('', 'GET', undefined, c.signal);
				if (!c.signal.aborted && epoch === settingsEpoch.current) {
					setDelivery(status);
					setSettingsUnavailable(false);
				}
			} catch {
				retry = true;
				if (!c.signal.aborted) setSettingsUnavailable(true);
			} finally {
				if ((open || retry) && !c.signal.aborted) timer = setTimeout(read, 10000);
			}
		}
		void read();
		setBrowserPermission(permission());
		return () => {
			c.abort();
			clearTimeout(timer);
		};
	}, [session, open, request]);
	const deliveryKnown = delivery !== null;
	useEffect(() => {
		const c = new AbortController();
		function clearAttention() {
			setWaits(noWaits);
			setPendingCount(0);
			setNotice(previous => actionable(previous) ? '' : previous);
		}
		if (!session) clearAttention();
		let timer: ReturnType<typeof setTimeout>;
		async function read() {
			try {
				const prev = cursor.current;
				const route = session ? 'attention' : 'notice';
				const res = await fetch(
					`/api/auth-inbox/${route}?instance=${encodeURIComponent(prev.instance)}&after=${prev.sequence}`,
					{
						signal: c.signal,
						cache: 'no-store',
						redirect: 'error',
						headers: session ? { 'X-Orchestra-Inbox-Session': session } : {},
					},
				);
				if (c.signal.aborted) return;
				if (!res.ok) {
					setTerminalPairing(false);
					clearAttention();
					if (session && res.status === 401) onExpired?.();
					return;
				}
				const value = (await res.json()) as {
					instance: string;
					pendingCount?: number;
					terminalPairing?: boolean;
					waits?: InboxRunWait[];
					notices: { sequence: number; state: string }[];
				};
				if (c.signal.aborted) return;
				setTerminalPairing(value.terminalPairing === true);
				setPendingCount(value.pendingCount ?? 0);
				const next = session && value.waits?.length ? value.waits : noWaits;
				setWaits(previous => previous.length === next.length && previous.every((w, i) =>
					w.runId === next[i].runId && w.step === next[i].step && w.server === next[i].server && w.state === next[i].state) ? previous : next);
				if (value.pendingCount === 0) setNotice((prev) => (actionable(prev) ? '' : prev));
				// Run waits work even when desktop settings are unavailable. Don't consume the
				// notification cursor until we know which delivery channel should handle it.
				if (session && !deliveryKnown) return;
				const same = value.instance === prev.instance;
				cursor.current = { instance: value.instance, sequence: same ? prev.sequence : 0 };
				for (const n of value.notices) {
					if (n.sequence <= cursor.current.sequence) continue;
					cursor.current.sequence = n.sequence;
					if (same && (!actionable(n.state) || value.pendingCount !== 0)) setNotice(n.state);
					const current = channel.current;
					// A new host returns its last notice, which may have been resolved. Never toast that historical baseline.
					if (same && current.delivery?.available === false && current.browserOn) {
						try {
							await showBrowserAlert(n.state, `orchestra-auth-${value.instance}-${n.sequence}`);
						} catch {
							if (!c.signal.aborted)
								setFeedback(
									'A browser notification could not be shown. Check site permissions and send a test.',
								);
						}
					}
				}
				try {
					sessionStorage.setItem(cursorKey, JSON.stringify(cursor.current));
				} catch {
					/* optional storage */
				}
			} catch {
				if (!c.signal.aborted) { clearAttention(); setTerminalPairing(false); }
			} finally {
				if (!c.signal.aborted) timer = setTimeout(read, 3000);
			}
		}
		void read();
		return () => {
			c.abort();
			clearTimeout(timer);
		};
	}, [session, revision, onExpired, deliveryKnown]);
	useEffect(() => {
		function sync() {
			setBrowserOn(browserOptIn());
			setBrowserPermission(permission());
		}
		window.addEventListener('focus', sync);
		window.addEventListener('storage', sync);
		return () => {
			window.removeEventListener('focus', sync);
			window.removeEventListener('storage', sync);
		};
	}, []);
	const enabled = delivery?.available ? delivery.enabled : browserOn && browserPermission === 'granted';
	async function change(test: boolean) {
		if (working || !delivery || !session) return;
		settingsEpoch.current++;
		setWorking(true);
		setFeedback('');
		try {
			if (delivery.available) {
				let next = await request(test ? '/test' : '', 'POST', test ? undefined : { enabled: !enabled });
				if (!test && !enabled && next.enabled && !next.problem) next = await request('/test', 'POST');
				setDelivery(next);
				if (next.enabled && !next.problem)
					setFeedback('Test sent. Check Windows Notification Center; Do not disturb can silence banners.');
			} else if (test) {
				await showBrowserAlert('test', 'orchestra-auth-test');
				setFeedback('Test sent. Check your notification center.');
			} else {
				if (
					!enabled &&
					(permission() === 'unavailable' || (await Notification.requestPermission()) !== 'granted')
				) {
					setBrowserPermission(permission());
					throw new Error('Allow notifications for this site in your browser settings.');
				}
				localStorage.setItem(preferenceKey, enabled ? 'off' : 'on');
				setBrowserOn(!enabled);
				setBrowserPermission(permission());
				if (!enabled) {
					await showBrowserAlert('test', 'orchestra-auth-test');
					setFeedback('Test sent. Check your notification center.');
				}
			}
		} catch (e) {
			setFeedback(e instanceof Error ? e.message : 'Notification could not be sent.');
		} finally {
			settingsEpoch.current++;
			setWorking(false);
		}
	}
	const problem =
		delivery?.problem === 'blocked'
			? 'Windows blocked Orchestra notifications. Check Settings → System → Notifications, then send a test.'
			: delivery?.problem === 'preference'
				? 'Could not save this preference. Check the workspace data directory.'
				: delivery?.problem
					? 'Delivery failed. Check Windows notification settings, then send a test.'
					: '';
	return {
		notice,
		pendingCount,
		terminalPairing,
		waits: session ? waits : noWaits,
		clearNotice: () => setNotice(''),
		enabled,
		ready: delivery !== null,
		native: delivery?.available === true,
		working,
		change,
		feedback:
			(settingsUnavailable ? 'Notification settings unavailable. Reconnecting…' : '') ||
			problem ||
			(delivery?.available === false && browserPermission === 'denied'
				? 'Allow notifications for this site in your browser settings.'
				: feedback),
		blocked: !!problem || (delivery?.available === false && browserPermission === 'denied'),
		unavailable: delivery?.available === false && browserPermission === 'unavailable',
	};
}
