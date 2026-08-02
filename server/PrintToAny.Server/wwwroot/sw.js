// Service worker exists so the page is installable as a PWA (Chrome and Edge
// require one with a fetch handler).
//
// It deliberately does NOT cache. This app is useless offline - it exists to
// talk to the print server - and a cached job list would be worse than no list,
// because someone would tap a job that had already printed or expired.
self.addEventListener('install', () => self.skipWaiting());

self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()));

self.addEventListener('fetch', (event) => {
    // Straight through to the network, always.
    event.respondWith(fetch(event.request));
});
