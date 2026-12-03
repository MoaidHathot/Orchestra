// Never cache workflow data, credentials, API requests, mutations, or companion pages.
self.addEventListener('notificationclick', event => {
  if (!event.notification.tag.startsWith('orchestra-auth-')) return;
  event.notification.close();
  event.waitUntil((async () => {
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    const dashboard = windows.find(client => new URL(client.url).origin === self.location.origin && new URL(client.url).pathname === '/');
    if (dashboard) { await dashboard.focus(); dashboard.postMessage('orchestra:review-inbox'); }
    else await self.clients.openWindow('/#authentication-inbox');
  })());
});
// Only supply a recovery message when the installed app cannot reach its own start URL.
self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || event.request.mode !== 'navigate' || url.origin !== self.location.origin || url.pathname !== '/') return;
  event.respondWith(fetch(event.request).catch(() => new Response(
    '<!doctype html><meta charset="utf-8"><title>Orchestra is offline</title><h1>Orchestra is offline</h1><p>Start the local host with <code>orchestra open</code>, then <a href="/">retry</a>.</p>',
    { status: 503, headers: { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' } }
  )));
});
