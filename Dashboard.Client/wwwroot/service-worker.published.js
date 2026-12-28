// Caution! Be sure you understand the caveats before publishing an application with
// offline support. See https://aka.ms/blazor-offline-considerations

self.importScripts('./service-worker-assets.js');
self.addEventListener('install', event => event.waitUntil(onInstall(event)));
self.addEventListener('activate', event => event.waitUntil(onActivate(event)));
self.addEventListener('fetch', event => event.respondWith(onFetch(event)));

const cacheNamePrefix = 'dashboard-cache-';
const cacheName = `${cacheNamePrefix}${self.assetsManifest.version}`;
const offlineAssetsInclude = [/\.dll$/, /\.pdb$/, /\.wasm/, /\.html/, /\.js$/, /\.json$/, /\.css$/, /\.woff$/, /\.png$/, /\.jpe?g$/, /\.gif$/, /\.ico$/, /\.blat$/, /\.dat$/, /\.svg$/];
const offlineAssetsExclude = [/^service-worker\.js$/];

async function onInstall(event) {
    console.info('Service worker: Install');

    await keepAll(self.assetsManifest.assets
        .filter(asset => offlineAssetsInclude.some(pattern => pattern.test(asset.url)))
        .filter(asset => !offlineAssetsExclude.some(pattern => pattern.test(asset.url))));

    self.skipWaiting();
}

// A deploy changes a few of the files and the rest are the ones already here, kept by the worker this one
// replaces: asked for again, every deploy downloaded the whole app, a minute of a slow line. A few at a time
// and behind whatever the page asks for, since the page being used shares the line. Each is kept as it
// comes, so an install the network cut short goes on from there at the next.
async function keepAll(assets) {
    const cache = await caches.open(cacheName);
    const others = (await caches.keys()).filter(key => key.startsWith(cacheNamePrefix) && key !== cacheName);
    const earlier = await Promise.all(others.map(key => caches.open(key)));
    const left = [...assets];
    await Promise.all(Array.from({ length: 6 }, async () => {
        for (let asset = left.shift(); asset; asset = left.shift()) {
            await keep(asset, cache, earlier);
        }
    }));
}

async function keep(asset, cache, earlier) {
    if (await cache.match(asset.url)) {
        return;
    }

    const held = await heldAs(asset, earlier);
    if (held) {
        await cache.put(asset.url, held);
        return;
    }

    await cache.add(new Request(asset.url, { integrity: asset.hash, cache: 'no-cache', priority: 'low' }));
}

// By what it holds, never by its address: most of the client's files keep theirs whatever changes in them.
async function heldAs(asset, earlier) {
    for (const cache of earlier) {
        const held = await cache.match(asset.url);
        if (held && await hashOf(held.clone()) === asset.hash) {
            return held;
        }
    }

    return null;
}

async function hashOf(response) {
    const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', await response.arrayBuffer()));
    return `sha256-${btoa(String.fromCharCode(...digest))}`;
}

async function onActivate(event) {
    console.info('Service worker: Activate');

    const cacheKeys = await caches.keys();
    await Promise.all(cacheKeys
        .filter(key => key.startsWith(cacheNamePrefix) && key !== cacheName)
        .map(key => caches.delete(key)));

    self.clients.claim();
}

// A page being opened goes to the network first, and is answered from the cache only when the network
// cannot be reached: the dashboard is the operator's alone, and the proxy answers a page nobody is
// signed in to with sign-in on the main host. Answered from the cache, a signed-out page loaded the
// app, the app's hub was refused, and the reload it asked for was answered from the cache again.
async function onFetch(event) {
    const cache = await caches.open(cacheName);
    if (event.request.method === 'GET' && event.request.mode === 'navigate') {
        try {
            return await fetch(event.request);
        } catch {
            return (await cache.match('index.html')) || Response.error();
        }
    }

    const cachedResponse = event.request.method === 'GET' ? await cache.match(event.request) : null;
    return cachedResponse || fetch(event.request);
}
