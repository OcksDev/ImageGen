// Network first: always show the newest page, use the saved copy only when offline.
const CACHE = "darkroom";

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", e => e.waitUntil(clients.claim()));

self.addEventListener("fetch", e => {
  const req = e.request;
  // Only handle the page itself. Requests to your computer are left alone.
  if (req.method !== "GET" || req.mode !== "navigate") return;
  e.respondWith((async () => {
    const cache = await caches.open(CACHE);
    try {
      const res = await fetch(req.url, { cache: "no-cache" });
      if (res.ok) await cache.put(req.url, res.clone());
      return res;
    } catch {
      return (await cache.match(req.url)) || Response.error();
    }
  })());
});
