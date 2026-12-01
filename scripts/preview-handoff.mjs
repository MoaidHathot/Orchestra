// Render the shipped SPA with sample data, without opening a host or touching a real workspace.
// Usage: node scripts/preview-handoff.mjs <playwright module> <output dir> [built wwwroot]
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const repo = fileURLToPath(new URL('../', import.meta.url));
const [modulePath, output, payload] = process.argv.slice(2);
if (!modulePath || !output) throw new Error('Provide the Playwright module and output directory.');
const { chromium } = createRequire(import.meta.url)(path.resolve(modulePath));
const dist = path.resolve(payload ?? path.join(repo, 'src/Orchestra.Portal/wwwroot'));
const out = path.resolve(output); await fs.mkdir(out, { recursive: true });
const origin = 'http://127.0.0.1:43210'; // All requests intercepted below.
const version = (await fs.readFile(path.join(repo, 'Version.props'), 'utf8')).match(/<Version>([^<]+)<\/Version>/)[1];
const mark = await fs.readFile(path.join(dist, 'icons/orchestra.svg'), 'utf8');
const uri = 'data:image/svg+xml;base64,' + Buffer.from(mark).toString('base64');
const now = Date.parse('2026-02-03T10:42:00Z'); const ago = minutes => new Date(now - minutes * 60_000).toISOString();
const definitions = [
  ['Release briefing', 'Collect changes, check the release notes, and prepare the handoff.', 'Scheduler', true, ['release', 'reports'], 5],
  ['Dependency watch', 'Check the package feed for updates that need review.', 'Scheduler', true, ['maintenance'], 3],
  ['Shift handoff', 'Collect open work and prepare notes for the next shift.', 'Manual', true, ['operations'], 4],
  ['Design QA', 'Review the latest interface changes before they ship.', 'Webhook', true, ['design', 'review'], 4],
  ['Change digest', 'Turn this week’s changes into a short briefing.', 'Manual', true, ['reports'], 3],
  ['Archive review', 'Review completed work before archiving it.', 'Scheduler', false, ['maintenance'], 2],
].map(([name, description, triggerType, enabled, tags, stepCount], i) => ({
  id: `sample-${i}`, name, description, triggerType, enabled, tags, stepCount, version: '1.0',
  steps: Array.from({ length: stepCount }, (_, s) => ({ name: `step-${s + 1}`, type: 'Transform' })),
  runCount: [18, 12, 4, 9, 6, 2][i], lastExecutionTime: ago([16, 25, 115, 8, 63, 180][i]),
}));
const running = [{ orchestrationId:'sample-0', orchestrationName:definitions[0].name, executionId:'a84f9251d30e', status:'Running', startedAt:ago(2), triggeredBy:'scheduler', completedSteps:2, totalSteps:5, currentStep:'Prepare notes' }];
const history = [3,0,1,4,2].map((i,n) => ({runId:`fixture-${n}`, orchestrationId:`sample-${i}`, orchestrationName:definitions[i].name,
  title:['Interface review', 'Release notes ready', 'Package check', 'Weekly summary', 'Handoff prepared'][n],
  startedAt:ago(8+n*14), durationSeconds:18+n*4, triggeredBy:definitions[i].triggerType.toLowerCase(), status:'Succeeded'}));
const responses = {
  '/api/status': { status:'running', version, orchestrationCount:definitions.length, activeTriggers:3, runningExecutions:1 },
  '/api/orchestrations': { count:definitions.length, orchestrations:definitions }, '/api/active': { running, pending:[] },
  '/api/history': { runs:history }, '/api/profiles': { count:0, profiles:[] }, '/api/runs/pending': [],
  '/api/workspace': { showWelcome:false, templates:[] }, '/api/workspace/settings': { values:{}, effective:{}, overrides:{} },
  '/api/config': { polling:{ activeExecutionsMs:10000, activeOrchestrationsMs:10000, statusMs:10000 } },
  '/api/portal/companions': [{ id:'board', title:'ActionView', url:'http://127.0.0.1:43211/', openIn:'workspace', state:'running' }],
  '/api/auth-inbox/notice': { enabled:true, instance:'fixture', notices:[] },
};
const browser = await chromium.launch();
try {
  const context = await browser.newContext({ viewport:{width:1360,height:840}, deviceScaleFactor:1, serviceWorkers:'block', reducedMotion:'reduce', timezoneId:'UTC' });
  await context.route('**/*', async r => {
    const u = new URL(r.request().url());
    if (u.origin !== origin) return r.abort();
    if (u.pathname === '/api/events') return r.fulfill({ status:204 });
    if (u.pathname.startsWith('/api/')) return r.fulfill({ json: responses[u.pathname] ?? {} });
    const name = u.pathname === '/' ? 'index.html' : u.pathname.slice(1);
    const mime = { '.js':'text/javascript', '.css':'text/css', '.svg':'image/svg+xml', '.png':'image/png', '.html':'text/html', '.webmanifest':'application/manifest+json' }[path.extname(name)];
    if (!mime || name.includes('..')) return r.fulfill({status:404});
    return r.fulfill({ contentType:mime, body:await fs.readFile(path.join(dist,name)) });
  });
  const p = await context.newPage(); const errors=[]; p.on('pageerror', e => errors.push(e.message));
  await p.clock.setFixedTime(new Date(now)); await p.goto(origin);
  await p.getByRole('heading', {name:'Workflow overview'}).waitFor(); await p.locator('.app-version', {hasText:'v'+version}).waitFor();
  await p.locator('.brand-mark').evaluate(im=>im.decode()); await p.getByRole('button',{name:'Open Shift handoff',exact:true}).waitFor();
  await p.screenshot({path:path.join(out,'dashboard.png'),animations:'disabled'});
  const filters=p.getByRole('group',{name:'Filter workflows by status'});
  await filters.getByRole('button',{name:/^Running/}).click(); assert.equal(await p.locator('.orch-card').count(),1);
  await filters.getByRole('button',{name:/^All/}).click();
  for (const width of [390,320]) {
    await p.setViewportSize({width,height:844});
    await p.getByRole('button',{name:'Toggle sidebar menu'}).click();
    const close=p.getByRole('button',{name:'Close navigation'}); await close.waitFor();
    assert.ok(await close.evaluate(el=>el===document.activeElement));
    await p.keyboard.press('Shift+Tab');
    assert.ok(await p.locator('#workspace-sidebar').evaluate(el=>el.contains(document.activeElement)), `Tab left the open drawer at ${width}px`);
    await p.keyboard.press('Tab'); assert.ok(await close.evaluate(el=>el===document.activeElement));
    await p.keyboard.press('Escape');
    assert.equal(await p.getByRole('button',{name:'Toggle sidebar menu'}).getAttribute('aria-expanded'),'false');
    assert.ok(await p.getByRole('button',{name:'Toggle sidebar menu'}).evaluate(el=>el===document.activeElement));
    await filters.getByRole('button',{name:/^Disabled/}).click(); assert.equal(await p.locator('.orch-card').count(),1);
    await filters.getByRole('button',{name:/^All/}).click();
    const controls = await p.locator('.main-header button:visible, .main-search-box input').evaluateAll(nodes=>nodes.every(el=>{const r=el.getBoundingClientRect();return r.left>=0 && r.right<=innerWidth+1;}));
    assert.ok(controls, `Header controls should fit at ${width}px`);
    assert.ok(await p.locator('.compact-eyebrow small').isVisible());
    if (width===390) await p.screenshot({path:path.join(out,'mobile.png'),animations:'disabled'});
  }
  assert.deepEqual(errors,[]);
  const sheet = await browser.newPage({ viewport:{width:1120,height:496}, deviceScaleFactor:1 });
  const mono = mark.replace(/<rect id="tile"[^>]+\/>/, '').replace(/#d5ef83|#b7adff/gi, '#212226');
  await sheet.setContent(`<!doctype html><meta charset=utf-8><style>
    *{box-sizing:border-box}body{margin:0;background:#141519;color:#f3f1ea;font:16px 'Segoe UI',sans-serif}main{display:grid;grid-template-columns:65% 35%;height:390px}.left,.right,footer{padding:32px 38px}.left{display:flex;flex-direction:column;justify-content:space-between}.note{font:12px Consolas,monospace;text-transform:uppercase;letter-spacing:.13em;color:#b7b7c3}.left .note:before{content:'';display:inline-block;width:23px;height:4px;background:#d5ef83;transform:skewX(-32deg);margin-right:12px;vertical-align:middle}.lock{display:flex;align-items:center;gap:22px}.word{font-size:66px;line-height:1;font-weight:650;letter-spacing:-.06em}.small{color:#b7b7c3;margin-top:8px;font-size:17px}.right{background-color:#e9e7dd;background-image:linear-gradient(#29282e0d 1px,transparent 1px),linear-gradient(90deg,#29282e0d 1px,transparent 1px);background-size:20px 20px;display:grid;justify-items:center;align-content:center;gap:12px}.right svg{width:242px;height:242px}.right .note{color:#4b4b55}.sizes{display:flex;align-items:center;gap:12px;color:#9899a7;font:11px Consolas,monospace}footer{height:106px;display:grid;grid-template-columns:repeat(4,1fr);align-content:center;border-top:1px solid #383943;gap:16px}.sw{display:flex;align-items:center;gap:12px}.sw i{display:block;width:40px;height:30px;border-radius:6px;border:1px solid #ffffff30}.sw b,.sw code{display:block}.sw b{font-size:14px}.sw code{font-size:12px;color:#b7b7c3;margin-top:3px}
  </style><main><div class="left"><div class="note">Orchestra / Visual identity</div><div class="lock"><img src="${uri}" width="136" height="136"><div><div class="word">Orchestra</div><div class="small">Give the busywork a workflow.</div></div></div><div class="sizes">ON THE DESKTOP ${[16,24,32,48].map(s=>`<img src="${uri}" width="${s}" height="${s}">${s}`).join('')}</div></div><div class="right">${mono}<div class="note">Handoff / single ink</div></div></main><footer>${[['Carbon','#1B1C22'],['Paper','#F3F1EA'],['Citron','#D5EF83'],['Iris','#B7ADFF']].map(([n,h])=>`<div class="sw"><i style="background:${h}"></i><div><b>${n}</b><code>${h}</code></div></div>`).join('')}</footer>`);
  await sheet.screenshot({path:path.join(out,'identity.png')});
  console.log('Saved identity.png, dashboard.png and mobile.png. Filter interaction, drawer navigation and narrow-screen bounds passed.');
} finally { await browser.close(); }
