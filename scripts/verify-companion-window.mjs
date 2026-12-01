// Exercise an already installed tool. No user config, browser profile, or live ActionView data is used.
// Optional arguments: ActionView.Api.dll and the Node Playwright package directory from the test SDK.
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs/promises';
import { createServer } from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { promisify } from 'node:util';

const [toolArg, stateRoot, actionView, playwrightDir] = process.argv.slice(2);
if (!toolArg || !stateRoot) throw new Error('Usage: node verify-companion-window.mjs <installed orchestra> <per-user Orchestra/portals directory> [ActionView.Api.dll] [Playwright module directory]');
const tool = path.resolve(toolArg);
const temp = process.platform === 'win32' ? path.join(process.env.LOCALAPPDATA, 'Temp', 'opencode') : os.tmpdir();
const root = await fs.mkdtemp(path.join(await fs.stat(temp).then(() => temp, () => os.tmpdir()), 'orchestra companion '));
const cfg = path.join(root, 'orchestra.json');
const stateKey = path.resolve(stateRoot) + '\n' + cfg;
const state = path.join(stateRoot, createHash('sha256').update(process.platform === 'win32' ? stateKey.toUpperCase() : stateKey).digest('hex').slice(0, 32));
const env = { ...process.env };
for (const k of Object.keys(env)) if (/^ORCHESTRA_|^(ASPNETCORE_URLS|DOTNET_URLS|NUGET_API_KEY)$/i.test(k)) delete env[k];
Object.assign(env, { ORCHESTRA_CONFIG_PATH: cfg, XDG_CONFIG_HOME: root, DOTNET_ENVIRONMENT: 'Production', ASPNETCORE_ENVIRONMENT: 'Production', NO_COLOR: '1' });
const exec = promisify(execFile);
async function open(...args) { return (await exec(tool, ['open', '--config', cfg, '--timeout', '35', ...args], { cwd: root, env, windowsHide: true, timeout: 45000 })).stdout.trim(); }
async function write(name, data) { await fs.writeFile(path.join(root, name), JSON.stringify(data)); }
// Hold both sockets until their ports are known; never accidentally assign the same port twice.
const listeners = [];
async function origin() {
  const s = createServer(); await new Promise((ok, fail) => s.once('error', fail).listen(0, '127.0.0.1', ok)); listeners.push(s);
  return `http://127.0.0.1:${s.address().port}`;
}
let browser, attempted = false;
try {
  const portal = await origin(), board = await origin(), av = actionView ? await origin() : null;
  await write('orchestra.json', { urls: portal, dataPath: path.join(root, 'data'), logLevel: 'Warning', autoResumeCheckpointsOnStartup: false });
  await fs.mkdir(path.join(root, 'data')); await write('data/portal-onboarding.json', { showWelcome: false });
  await fs.writeFile(path.join(root, 'board.cjs'), `require('node:fs').appendFileSync('starts.txt',process.pid+'\\n');require('node:http').createServer((req,res)=>{res.setHeader('content-type','text/html');res.end('<title>Board</title><label>Draft<input></label>')}).listen(${new URL(board).port},'127.0.0.1',()=>console.log('READY'));`);
  const services = [{ name: 'board', type: 'process', command: process.execPath, arguments: [path.join(root, 'board.cjs')], workingDirectory: root, required: true, forceKill: true, readiness: { stdoutPattern: '^READY$' }, ui: { title: 'Board', url: board } }];
  if (av) {
    await write('actionview.json', { dataDirectory: path.join(root, 'actionview-data'), listenUrl: av, watchConfig: false, notifications: { enabled: false } });
    services.push({ name: 'av', type: 'process', command: 'dotnet', arguments: [path.resolve(actionView), `--config=${path.join(root, 'actionview.json')}`], workingDirectory: root, required: true, forceKill: true, readiness: { healthCheckUrl: av, timeoutSeconds: 30 }, ui: { title: 'ActionView', url: av } });
  }
  await write('orchestra.services.json', { services });
  await Promise.all(listeners.splice(0).map(s => new Promise(ok => s.close(ok))));
  attempted = true;
  assert.deepEqual(await Promise.all([open('--print-url'), open('--print-url')]), [portal, portal]);
  const ownership = async () => JSON.parse(await fs.readFile(path.join(root, '.orchestra.pids.json'), 'utf8'));
  const firstOwner = await ownership(); assert.ok(firstOwner.ownerPid > 0);
  assert.deepEqual(Object.keys(firstOwner.processes).sort(), services.map(s => s.name).sort());
  const catalog = await (await fetch(portal + '/api/portal/companions')).json();
  assert.deepEqual(catalog.map(a => [a.title, a.state]), services.map(s => [s.ui.title, 'ready']));
  const manifest = await (await fetch(portal + '/manifest.webmanifest')).json(); assert.equal(manifest.display, 'standalone');
  for (const i of manifest.icons) assert.equal((await fetch(new URL(i.src, portal))).headers.get('content-type'), 'image/png');
  const shortcut = await open('--install-shortcut', '--shortcut-dir', path.join(root, 'shortcuts')); await fs.stat(shortcut);
  let actionViewSignalR = false;
  if (playwrightDir) {
    const { chromium } = createRequire(import.meta.url)(path.resolve(playwrightDir));
    browser = await chromium.launch({ headless: true }); const context = await browser.newContext();
    let page = await context.newPage(); await page.goto(portal); await page.getByRole('tab', { name: 'Board', exact: true }).click();
    const draft = page.frameLocator('iframe[title="Board"]').getByLabel('Draft'); await draft.fill('retained');
    await page.getByRole('tab', { name: 'Dashboard', exact: true }).click(); await page.getByRole('tab', { name: 'Board', exact: true }).click();
    assert.equal(await draft.inputValue(), 'retained');
    if (av) {
      const negotiated = page.waitForResponse(r => r.url().startsWith(av + '/hubs/entries/negotiate') && r.ok());
      await page.getByRole('tab', { name: 'ActionView', exact: true }).click();
      await page.frameLocator('iframe[title="ActionView"]').locator('#root > *').first().waitFor(); await negotiated; actionViewSignalR = true;
    }
    await page.close(); assert.equal(await open('--print-url'), portal);
    page = await context.newPage(); await page.goto(portal);
    await page.frameLocator(`iframe[title="${av ? 'ActionView' : 'Board'}"]`).locator(av ? '#root > *' : 'input').first().waitFor();
    await browser.close(); browser = null;
  }
  assert.equal(await open('--print-url'), portal);
  assert.deepEqual(await ownership(), firstOwner, 'the host and every tracked companion must survive reopening');
  assert.equal((await fs.readFile(path.join(root, 'starts.txt'), 'utf8')).trim().split(/\r?\n/).length, 1);
  await open('--stop'); attempted = false;
  await assert.rejects(fetch(portal + '/api/status', { signal: AbortSignal.timeout(2000) }));
  console.log(JSON.stringify({ coldStart: true, concurrentOpen: true, serviceStarts: 1, sameHostAndServices: true, reopen: true, shortcut: true, gracefulStop: true, browserTest: !!playwrightDir, actionViewSignalR }));
} finally {
  if (browser) await browser.close();
  for (const s of listeners) s.close();
  if (attempted) await open('--stop');
  await fs.rm(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 });
  await fs.rm(state, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 });
}
