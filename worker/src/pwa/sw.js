const CACHE_NAME = 'quickdrop-shell-v5';
const STATIC_ASSETS = [
  '/',
  '/styles.css',
  '/app.js',
  '/manifest.webmanifest',
  '/jsQR.min.js'
];

// Open or create the shared IndexedDB store
function openShareDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open('quickdrop_share_db', 1);
    req.onupgradeneeded = (e) => {
      const db = e.target.result;
      if (!db.objectStoreNames.contains('share_queue')) {
        db.createObjectStore('share_queue', { keyPath: 'id', autoIncrement: true });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

// Store shared content completely before redirecting
async function storeSharedPayload(formData) {
  const title = formData.get('title') || '';
  const text = formData.get('text') || '';
  const url = formData.get('url') || '';
  const files = formData.getAll('files') || [];

  const db = await openShareDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction('share_queue', 'readwrite');
    const store = tx.objectStore('share_queue');

    // Store raw File / Blob objects directly (zero Base64 bloat)
    store.add({
      title,
      text,
      url,
      files,
      timestamp: Date.now()
    });

    tx.oncomplete = () => {
      db.close();
      resolve();
    };
    tx.onerror = () => {
      db.close();
      reject(tx.error);
    };
  });
}

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(STATIC_ASSETS))
  );
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(
        keys.map((key) => {
          if (key !== CACHE_NAME) return caches.delete(key);
        })
      )
    ).then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const url = new URL(event.request.url);

  // 1. Android Web Share Target handler
  if (event.request.method === 'POST' && url.pathname === '/share-target') {
    event.respondWith(
      (async () => {
        try {
          const formData = await event.request.formData();
          await storeSharedPayload(formData);
        } catch (err) {
          console.error('[SW] Share target processing failed:', err);
        }
        // 303 See Other redirect to /?shared=1
        return Response.redirect('/?shared=1', 303);
      })()
    );
    return;
  }

  // 2. Network-only for API, Guest routes, and WebSockets
  if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/g/')) {
    event.respondWith(fetch(event.request));
    return;
  }

  // 3. Network-first for shell assets so protocol updates reach clients immediately,
  // falling back to cache when offline.
  event.respondWith(
    fetch(event.request)
      .then((response) => {
        if (response && response.status === 200 && response.type === 'basic') {
          const copy = response.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put(event.request, copy));
        }
        return response;
      })
      .catch(() => caches.match(event.request))
  );
});
