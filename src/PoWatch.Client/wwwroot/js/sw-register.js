// Registers the service worker (service-worker.js). A file rather than an inline script, so the page's
// Content-Security-Policy needs no exception for it.
navigator.serviceWorker?.register('service-worker.js', { updateViaCache: 'none' });
