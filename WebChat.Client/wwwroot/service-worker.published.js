self.importScripts('./push-handler.js');

// Caution! Be sure you understand the caveats before publishing an application with
// offline support. See https://aka.ms/blazor-offline-considerations

self.importScripts('./service-worker-assets.js');
self.addEventListener('install', event => event.waitUntil(onInstall(event)));
self.addEventListener('activate', event => {
    const activated = onActivate();
    event.waitUntil(activated);
    // Not inside waitUntil: only a page's active worker may navigate it, and this one is active only
    // once activation has finished.
    activated.then(answeredAccounts => answeredAccounts && reopenAccountsPages());
});
self.addEventListener('fetch', event => event.respondWith(onFetch(event)));

const cacheNamePrefix = 'offline-cache-';
// Named apart from the cache of a worker that answered other services' pages with this app, so the next
// worker can tell whether the one it replaces did.
const sharedHostCachePrefix = `${cacheNamePrefix}shared-host-`;
const cacheName = `${sharedHostCachePrefix}${self.assetsManifest.version}`;
const offlineAssetsInclude = [/\.dll$/, /\.pdb$/, /\.wasm/, /\.html/, /\.js$/, /\.json$/, /\.css$/, /\.woff2?$/, /\.png$/, /\.jpe?g$/, /\.gif$/, /\.ico$/, /\.blat$/, /\.dat$/];
const offlineAssetsExclude = [/^service-worker\.js$/];

// Pages on this host that are other services' — sign-in and a link's enrollment (the accounts
// service), a login handoff and the logins page (the browse server) — which the proxy routes past
// this app. A navigation there must reach the network: answered with the app's index.html, a
// signed-out installed app would boot, be sent to sign in, and be handed itself again.
const otherServicesPages = [/^\/accounts\//, /^\/browse\//];

async function onInstall(event) {
    console.info('Service worker: Install');

    await keepAll(self.assetsManifest.assets
        .filter(asset => offlineAssetsInclude.some(pattern => pattern.test(asset.url)))
        .filter(asset => !offlineAssetsExclude.some(pattern => pattern.test(asset.url))));

    // Activate immediately so new push handlers take effect without waiting for tab close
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

// Answers whether a worker this one replaces may have answered the accounts service's pages.
async function onActivate() {
    console.info('Service worker: Activate');

    // Delete unused caches
    const replaced = (await caches.keys()).filter(key => key.startsWith(cacheNamePrefix) && key !== cacheName);
    await Promise.all(replaced.map(key => caches.delete(key)));

    // Take control of all open tabs immediately
    self.clients.claim();
    return replaced.some(key => !key.startsWith(sharedHostCachePrefix));
}

// A worker from before sign-in answered every navigation with its cached app, the accounts service's
// pages included, so a passkey link opened where it was installed showed the old app's "nothing at
// this address". The navigation that did so is also the one that fetched this worker: such a page is
// sent on to what it asked for. Only where such a worker is replaced, since the reload cancels a passkey
// prompt already on screen, and only the accounts service's pages, since a login handoff's is a
// single-use link. Asked until this worker is the one the pages answer to, which navigating them needs:
// until it has claimed them, navigating one is refused.
async function reopenAccountsPages() {
    for (let attempt = 0; attempt < 40; attempt++) {
        await new Promise(resolve => setTimeout(resolve, 250));
        const pages = (await self.clients.matchAll({ type: 'window', includeUncontrolled: true }))
            .filter(client => /^\/accounts\//.test(new URL(client.url).pathname));
        const reopened = await Promise.all(pages.map(client => client.navigate(client.url).then(() => true, () => false)));
        if (reopened.every(Boolean)) {
            return;
        }
    }
}

async function onFetch(event) {
    let cachedResponse = null;
    if (event.request.method === 'GET') {
        // For the app's own navigations, try to serve index.html from cache
        const shouldServeIndexHtml = event.request.mode === 'navigate'
            && !otherServicesPages.some(pattern => pattern.test(new URL(event.request.url).pathname));
        const request = shouldServeIndexHtml ? 'index.html' : event.request;
        const cache = await caches.open(cacheName);
        cachedResponse = await cache.match(request);
    }

    return cachedResponse || fetch(event.request);
}
