// Inspect only the WebView2 runtime started by verify-desktop-close.py; never start/close a browser.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const [modulePath, port, portal, board, mode] = process.argv.slice(2);
const { chromium } = createRequire(import.meta.url)(modulePath);
const browser = await chromium.connectOverCDP(`http://127.0.0.1:${port}`);
const context = browser.contexts()[0];
const page = context.pages()[0] ?? await context.waitForEvent('page', { timeout: 8000 });
try { await page.waitForURL(u => u.origin === portal, { timeout: 8000 }); }
catch (err) { throw new Error(`WebView2 showed ${page.url()} instead of ${portal}: ${err.message}`); }
const tab = page.getByRole('tab', { name: 'ActionView', exact: true });
const diagnostics = [];
page.on('pageerror', e => diagnostics.push(e.message));
page.on('requestfailed', r => diagnostics.push(`${r.method()} ${r.url()} ${r.failure().errorText}`));
page.on('console', m => { if (m.type() === 'error') diagnostics.push(m.text()); });
try {
  await tab.waitFor({ timeout: 10000 });
  if (mode === 'select' || mode === 'select-alerts') {
    const { version } = await (await page.request.get(portal + '/api/status')).json();
    const wordmark = page.getByRole('navigation', { name: 'Workspace navigation' });
    await wordmark.getByText('v' + version, { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Open host panel' }).click();
    const host = page.getByRole('dialog', { name: 'Host', exact: true });
    await host.getByTestId('health-summary').getByText('v' + version, { exact: false }).waitFor();
    await host.getByRole('button', { name: 'Close', exact: true }).click();
    await page.getByRole('button', { name: /Authentication inbox/ }).click();
    const inbox = page.getByRole('dialog', { name: 'Authentication inbox' });
    await inbox.getByText('No pending requests.').waitFor({ timeout: 8000 });
    assert.equal(await inbox.locator('input[type=password]').count(), 0);
    if (mode === 'select-alerts') {
      await inbox.locator('.inbox-alert-settings > summary').click();
      await inbox.getByRole('button',{name:'Enable desktop alerts'}).click();
      await inbox.getByText('Test sent. Check Windows Notification Center;', {exact:false}).waitFor();
    }
    await inbox.getByRole('button', { name: 'Close authentication inbox' }).click();
    await Promise.all([page.waitForResponse(r => r.url().startsWith(board + '/hubs/entries/negotiate') && r.ok(), { timeout: 12000 }), tab.click()]);
  }
  if (mode === 'review') {
    const inbox = page.getByRole('dialog',{name:'Authentication inbox'});
    await inbox.getByText('No pending requests.').waitFor({timeout:10000});
    assert.equal(await page.getByRole('tab',{name:'Dashboard',exact:true}).getAttribute('aria-selected'),'true');
    await inbox.getByRole('button',{name:'Close authentication inbox'}).click();
    await tab.click();
  }
  await page.frameLocator('iframe[title="ActionView"]').locator('#root > *').first().waitFor({ timeout: 10000 });
  assert.equal(await tab.getAttribute('aria-selected'), 'true');
} catch (err) {
  console.error({ page: page.url(), frames: page.frames().map(f => f.url()), body: (await page.locator('body').innerText()).slice(0, 650), diagnostics: diagnostics.slice(-12) });
  throw err;
}
// For a connectOverCDP client, close disconnects the test transport; the native owner remains in control.
await browser.close();
console.log(`WebView2 ActionView ${mode}: passed`);
