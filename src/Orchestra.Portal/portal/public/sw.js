// Never cache workflow data, credentials, API requests, mutations, or companion pages.
// Only supply a recovery message when the installed app cannot reach its own start URL.
self.addEventListener('fetch', event => {
  const url = new URL(event.request.url);
  if (event.request.method !== 'GET' || event.request.mode !== 'navigate' || url.origin !== self.location.origin || url.pathname !== '/') return;
  event.respondWith(fetch(event.request).catch(() => new Response(
    '<!doctype html><meta charset="utf-8"><title>Orchestra is offline</title><h1>Orchestra is offline</h1><p>Start the local host with <code>orchestra open</code>, then <a href="/">retry</a>.</p>',
    { status: 503, headers: { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' } }
  )));
});
