// ServerPerf service worker. Browsers only run it over HTTPS (or on localhost).
// It keeps a copy of the page shell so the home-screen app opens even when the
// server can't be reached, and shows its own "can't reach" status. Readings
// (/api/) are never cached: they always come live from the server.
const SHELL = "serverperf-shell-v2";
const FILES = ["/", "/manifest.webmanifest", "/favicon.svg", "/icons/icon-192.png", "/icons/apple-touch-icon.png"];

self.addEventListener("install", e => {
  e.waitUntil(caches.open(SHELL).then(c => c.addAll(FILES)).then(() => self.skipWaiting()));
});
self.addEventListener("activate", e => {
  e.waitUntil(caches.keys().then(ks => Promise.all(ks.filter(k => k !== SHELL).map(k => caches.delete(k))))
    .then(() => self.clients.claim()));
});
self.addEventListener("fetch", e => {
  const u = new URL(e.request.url);
  if (e.request.method !== "GET" || u.origin !== location.origin || u.pathname.startsWith("/api/")) return;
  // Network first, so an updated dashboard shows straight away; the copy is only for when the server is away.
  e.respondWith(fetch(e.request).then(r => {
    if (r.ok) { const copy = r.clone(); caches.open(SHELL).then(c => c.put(u.pathname === "/index.html" ? "/" : e.request, copy)); }
    return r;
  }).catch(() => caches.match(u.pathname === "/index.html" ? "/" : e.request).then(r => r || Response.error())));
});
