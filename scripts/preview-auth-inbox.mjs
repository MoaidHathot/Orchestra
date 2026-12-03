// Render the shipped UI with fictional data; no real inbox or running host is accessed.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import fs from 'node:fs/promises';
import path from 'node:path';
const [modulePath, output, payload] = process.argv.slice(2);
if (!modulePath || !output)
	throw new Error('Usage: node scripts/preview-auth-inbox.mjs <playwright module> <output> [wwwroot]');
const { chromium } = createRequire(import.meta.url)(path.resolve(modulePath));
const dist = path.resolve(payload ?? fileURLToPath(new URL('../src/Orchestra.Portal/wwwroot/', import.meta.url)));
const out = path.resolve(output);
await fs.mkdir(out, { recursive: true });
const origin = 'http://127.0.0.1:41239';
const date = '2026-12-03T11:00:00Z';
function request(id, workflow, step, server, tools, purpose, state = 'Ready') {
	return {
		id,
		created: date,
		state,
		server,
		endpoint: `https://access.example.test/services/${server}`,
		client: 'client-fixture',
		tenant: 'tenant-fixture',
		scopes: ['calendar.read'],
		tools,
		group: 'group-' + id,
		account: 'Taylor · Studio',
		requester: {
			workflow,
			step,
			runId: 'sample-run-' + id,
			version: '2.0',
			purpose,
			trigger: 'scheduler',
			definitionHash: 'fixture-hash',
		},
	};
}
const pending = [
	request(
		'one',
		'Monday briefing',
		'Find open meetings',
		'calendar',
		['ListEvents', 'GetEvent'],
		'Find meetings that need an agenda before the weekly briefing.',
		'AwaitingApproval',
	),
];
const rules = [
	request(
		'two',
		'Release briefing',
		'Read discussions',
		'workiq',
		['ask', 'retrieve'],
		'Read discussions associated with a release.',
	),
	request(
		'three',
		'Shift handoff',
		'Review messages',
		'mail',
		['GetMessage', 'SearchMessages'],
		'Prepare notes for the next shift.',
	),
	request('four', 'Calendar digest', 'Collect events', 'calendar', ['ListEvents'], 'Check the next working day.'),
].map((r) => ({ id: r.id, expires: '2027-01-02T18:00:00Z', scope: r }));
const history = [
	{ sequence: 5, at: date, request: { ...rules[0].scope, state: 'PolicyBlocked', code: 'AADSTS53003' } },
	{ sequence: 4, at: date, request: { ...rules[1].scope, state: 'TokenAcquiredSilently' } },
	{ sequence: 3, at: date, request: { ...rules[1].scope, state: 'TokenRequested' } },
];
const base = {
	'/api/workspace': { showWelcome: false, templates: [] },
	'/api/orchestrations': { count: 0, orchestrations: [] },
	'/api/active': { running: [], pending: [] },
	'/api/history': { runs: [] },
	'/api/status': {
		version: '0.19.1',
		status: 'running',
		orchestrationCount: 0,
		activeTriggers: 0,
		runningExecutions: 0,
	},
	'/api/profiles': { profiles: [] },
	'/api/runs/pending': [],
	'/api/portal/companions': [],
	'/api/auth-inbox/attention': { instance: 'demo', pendingCount: 1, notices: [] },
	'/api/auth-inbox/notifications': { available: true, enabled: false, problem: null },
	'/api/auth-inbox': { pending, rules, history },
};
const browser = await chromium.launch();
try {
	const context = await browser.newContext({
		viewport: { width: 1180, height: 800 },
		serviceWorkers: 'block',
		reducedMotion: 'reduce',
	});
	await context.addInitScript(() => sessionStorage.setItem('orchestra.inbox.session', 'fixture'));
	await context.route('**/*', async (r) => {
		const u = new URL(r.request().url());
		if (u.origin !== origin) return r.abort();
		if (u.pathname === '/api/events') return r.fulfill({ status: 204 });
		if (u.pathname.startsWith('/api/')) return r.fulfill({ json: base[u.pathname] ?? {} });
		const name = u.pathname === '/' ? 'index.html' : u.pathname.slice(1);
		const mime = {
			'.html': 'text/html',
			'.js': 'text/javascript',
			'.css': 'text/css',
			'.svg': 'image/svg+xml',
			'.png': 'image/png',
			'.webmanifest': 'application/manifest+json',
		}[path.extname(name)];
		return mime && !name.includes('..')
			? r.fulfill({ contentType: mime, body: await fs.readFile(path.join(dist, name)) })
			: r.fulfill({ status: 404 });
	});
	const page = await context.newPage();
	const errors = [];
	page.on('pageerror', (err) => errors.push(err.message));
	await page.goto(origin + '/#authentication-inbox');
	const dialog = page.getByRole('dialog', { name: 'Authentication inbox' });
	await dialog.getByRole('button', { name: 'Allow once' }).waitFor();
	await page.screenshot({ path: path.join(out, 'pending.png') });
	await dialog.getByRole('tab', { name: /Saved rules/ }).click();
	await dialog.getByRole('button', { name: /Revoke rule for Shift handoff/ }).waitFor();
	await page.screenshot({ path: path.join(out, 'saved-rules.png') });
	for (const width of [390, 320]) {
		await page.setViewportSize({ width, height: 820 });
		await dialog.getByRole('tab', { name: /Activity/ }).click();
		await dialog.locator('summary .inbox-badge', { hasText: 'Blocked by policy' }).waitFor();
		assert.ok(await dialog.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
		await dialog.getByRole('tab', { name: /Pending/ }).click();
		await dialog.getByText('Request details', { exact: true }).click();
		assert.ok(await dialog.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
		await dialog.getByText('Request details', { exact: true }).click();
		if (width === 390) await page.screenshot({ path: path.join(out, 'mobile.png') });
	}
	assert.deepEqual(errors, []);
	console.log('Saved pending, saved rules and mobile inbox previews.');
} finally {
	await browser.close();
}
