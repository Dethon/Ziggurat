self.addEventListener('push', event => {
    let data;
    try {
        data = event.data?.json();
    } catch {
        data = null;
    }
    data ??= { title: 'New message', body: '' };

    // A built app's (the apps server's, AppNotification.Pushed): its title already starts with the app's
    // name, and it is not about anything WebChat has on screen, so it is always shown.
    if (data.app) {
        event.waitUntil(self.registration.showNotification(data.title, {
            body: data.body,
            icon: '/icon.svg',
            data: { url: data.url, app: data.app },
            ...(data.tag ? { tag: data.tag, renotify: true } : {})
        }));
        return;
    }

    const spaceSlug = data.spaceSlug;
    let title = data.title;
    if (spaceSlug && spaceSlug !== 'default') {
        const spaceName = spaceSlug.replace(/-/g, ' ').replace(/\b\w/g, c => c.toUpperCase());
        title = `${title} — ${spaceName}`;
    }

    const notificationUrl = data.url ?? '/';

    // A finished reply names its conversation beside the space's address; a tap opens the app on it
    // (LaunchLink reads the query), and in it the side chat the reply was given in, where it was one. The address
    // alone is what says whether the space is on screen.
    const side = data.sideTopicId ? `&side=${encodeURIComponent(data.sideTopicId)}` : '';
    const openUrl = data.agentId && data.topicId
        ? `${notificationUrl}?agent=${encodeURIComponent(data.agentId)}&topic=${encodeURIComponent(data.topicId)}${side}`
        : notificationUrl;

    event.waitUntil(
        self.clients.matchAll({ type: 'window', includeUncontrolled: false })
            .then(clients => {
                const isOnScreen = clients.some(c => {
                    if (c.visibilityState !== 'visible') return false;
                    const page = new URL(c.url);
                    // A ringing alert rings on every page of WebChat's, whatever space it shows.
                    return data.alertId ? isWebChats(page) : spacePage(page.pathname) === spacePage(notificationUrl);
                });
                if (isOnScreen) return;
                // One notification per conversation: a later reply in it replaces the earlier one. Whether
                // it tells of a finished reply is kept for the page, which takes a reply's away once its
                // conversation is read and leaves an ask's (pushNotifications.closeFor). One per alert too, which
                // is told again for as long as it rings.
                const options = {
                    body: data.body,
                    icon: '/icon.svg',
                    data: { url: openUrl, reply: data.reply === true }
                };
                const conversation = data.sideTopicId ?? data.topicId;
                const tag = data.alertId ? `alert:${data.alertId}` : conversation && `topic:${conversation}`;
                if (tag) {
                    options.tag = tag;
                    options.renotify = true;
                }
                return self.registration.showNotification(title, options);
            })
    );
});

// The default space is the front page as well as /default, and a trailing slash names the same space.
function spacePage(path) {
    const trimmed = path.replace(/\/+$/, '');
    return trimmed === '' ? '/default' : trimmed;
}

// The proxy serves other pages on WebChat's own address, which a tap must leave be: a handoff's live view opens once,
// so a window moved away from it has lost the login or the page the agent is waiting on.
function isWebChats(url) {
    return url.origin === self.location.origin && !/^\/(browse|accounts)\//.test(url.pathname);
}

self.addEventListener('notificationclick', event => {
    event.notification.close();
    const url = event.notification.data?.url ?? '/';

    // An app is its own site, which no window of WebChat's is moved to.
    if (event.notification.data?.app) {
        event.waitUntil(self.clients.openWindow(url));
        return;
    }

    event.waitUntil(
        self.clients.matchAll({ type: 'window' }).then(clients => {
            const existing = clients.find(c => isWebChats(new URL(c.url)));
            if (existing) return existing.navigate(url).then(c => c.focus());
            return self.clients.openWindow(url);
        })
    );
});
