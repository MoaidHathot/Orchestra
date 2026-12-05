import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { showBrowserAlert, useInboxAlerts } from './inboxAlerts';

const sw = Object.getOwnPropertyDescriptor(navigator, 'serviceWorker');
const show = vi.fn().mockResolvedValue(undefined);
beforeEach(() => {
	localStorage.clear();
	sessionStorage.clear();
	show.mockClear();
	Object.defineProperty(navigator, 'serviceWorker', {
		configurable: true,
		value: { getRegistration: async () => ({ active: true, showNotification: show }) },
	});
	vi.stubGlobal(
		'Notification',
		class {
			static permission = 'granted';
			static requestPermission = vi.fn().mockResolvedValue('granted');
		},
	);
});
afterEach(() => {
	cleanup();
	vi.useRealTimers();
	vi.unstubAllGlobals();
	if (sw) Object.defineProperty(navigator, 'serviceWorker', sw);
	else Reflect.deleteProperty(navigator, 'serviceWorker');
});
describe('inbox alert delivery', () => {
	it('shows run waits without working notification settings, and clears them when the operator session expires', async () => {
		vi.useFakeTimers();
		const wait = { runId: 'running', step: 'search', server: 'workiq', state: 'AwaitingApproval' };
		const expired = vi.fn();
		let authorized = true;
		vi.stubGlobal('fetch', vi.fn(async (url: string) => {
			if (url.includes('/notifications')) throw new Error('desktop settings offline');
			return authorized ? { ok: true, json: async () => ({ instance: 'host', pendingCount: 1, waits: [wait], notices: [] }) }
				: { ok: false, status: 401 };
		}));
		const hook = renderHook(() => useInboxAlerts('session', false, 0, expired));
		await act(async () => { await vi.advanceTimersByTimeAsync(0); });
		expect(hook.result.current.waits).toEqual([wait]);
		expect(hook.result.current.ready).toBe(false);
		authorized = false;
		await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
		expect(hook.result.current.waits).toEqual([]);
		expect(hook.result.current.pendingCount).toBe(0);
		expect(expired).toHaveBeenCalledOnce();
	});

	it('recovers the pending indicator after an offline launch without opening the inbox', async () => {
		vi.useFakeTimers();
		let online = false;
		vi.stubGlobal(
			'fetch',
			vi.fn(async (url: string) => {
				if (!online) throw new Error('offline');
				return {
					ok: true,
					json: async () =>
						url.includes('/attention?')
							? { instance: 'restored', pendingCount: 2, notices: [] }
							: { available: true, enabled: true, problem: null },
				};
			}),
		);
		const hook = renderHook(() => useInboxAlerts('session', false));
		await act(async () => {
			await vi.advanceTimersByTimeAsync(0);
		});
		expect(hook.result.current.ready).toBe(false);
		online = true;
		await act(async () => {
			await vi.advanceTimersByTimeAsync(10000);
		});
		expect(hook.result.current.pendingCount).toBe(2);
		expect(hook.result.current.feedback).toBe('');
	});
	it('uses the service worker on browsers that cannot construct a Notification', async () => {
		await showBrowserAlert('AwaitingApproval', 'orchestra-auth-fixture-3');
		expect(show).toHaveBeenCalledWith(
			'Orchestra authentication inbox',
			expect.objectContaining({
				body: expect.stringContaining('Approval needed'),
				tag: 'orchestra-auth-fixture-3',
			}),
		);
	});
	it('remembers opt-in across reopen and reload; an already seen alert is not replayed', async () => {
		let seq = 1;
		vi.stubGlobal(
			'fetch',
			vi.fn(async (url: string) => ({
				ok: true,
				json: async () =>
					url.includes('/attention?')
						? {
								instance: 'fixture',
								pendingCount: 1,
								notices: [{ sequence: seq, state: 'AwaitingSignIn' }],
							}
						: { available: false, enabled: false, problem: null },
			})),
		);
		const first = renderHook(() => useInboxAlerts('fixture-session', true));
		await waitFor(() => expect(first.result.current.pendingCount).toBe(1));
		await act(async () => {
			await first.result.current.change(false);
		});
		expect(first.result.current.enabled).toBe(true);
		expect(show).toHaveBeenCalledTimes(1);
		first.unmount();
		const second = renderHook(() => useInboxAlerts('fixture-session', false));
		await waitFor(() => expect(second.result.current.pendingCount).toBe(1));
		expect(second.result.current.enabled).toBe(true);
		expect(show).toHaveBeenCalledTimes(1);
		second.unmount();
		seq++;
		const third = renderHook(() => useInboxAlerts('fixture-session', false));
		await waitFor(() => expect(third.result.current.notice).toBe('AwaitingSignIn'));
		expect(show).toHaveBeenCalledTimes(2);
		expect(show.mock.calls[1][1].body).toContain('Sign-in needed');
	});
	it('uses one host delivery channel even when browser notifications were previously enabled', async () => {
		localStorage.setItem('orchestra.inbox.browser-alerts.v1', 'on');
		sessionStorage.setItem(
			'orchestra.inbox.notice-cursor.v1',
			JSON.stringify({ instance: 'fixture', sequence: 1 }),
		);
		const fetcher = vi.fn(async (url: string) => ({
			ok: true,
			json: async () =>
				url.includes('/attention?')
					? { instance: 'fixture', pendingCount: 1, notices: [{ sequence: 2, state: 'AwaitingApproval' }] }
					: { available: true, enabled: true, problem: url.endsWith('/test') ? 'blocked' : null },
		}));
		vi.stubGlobal('fetch', fetcher);
		const hook = renderHook(() => useInboxAlerts('session', true));
		await waitFor(() => expect(hook.result.current.notice).toBe('AwaitingApproval'));
		expect(show).not.toHaveBeenCalled();
		await act(async () => {
			await hook.result.current.change(true);
		});
		expect(hook.result.current.feedback).toContain('Windows blocked');
		expect(show).not.toHaveBeenCalled();
	});
	it('reports a blocked browser permission without claiming alerts are on', async () => {
		vi.stubGlobal(
			'Notification',
			class {
				static permission = 'denied';
				static requestPermission = async () => 'denied';
			},
		);
		vi.stubGlobal(
			'fetch',
			vi.fn(async (url: string) => ({
				ok: true,
				json: async () =>
					url.includes('/attention?')
						? { instance: 'fixture', notices: [] }
						: { available: false, enabled: false, problem: null },
			})),
		);
		const hook = renderHook(() => useInboxAlerts('session', true));
		await waitFor(() => expect(hook.result.current.ready).toBe(true));
		await act(async () => {
			await hook.result.current.change(false);
		});
		expect(hook.result.current.enabled).toBe(false);
		expect(hook.result.current.feedback).toContain('browser settings');
		expect(show).not.toHaveBeenCalled();
	});
});
