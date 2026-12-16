window.pushNotifications = {
    async requestPermission() {
        if (!('Notification' in window)) return 'denied';
        return await Notification.requestPermission();
    },

    async subscribe(vapidPublicKey) {
        if (!('serviceWorker' in navigator)) return null;
        const registration = await navigator.serviceWorker.ready;

        // Force-refresh: unsubscribe existing to get a fresh push channel
        const existing = await registration.pushManager.getSubscription();
        const oldEndpoint = existing?.endpoint ?? null;
        if (existing) {
            await existing.unsubscribe();
        }

        const applicationServerKey = this._urlBase64ToUint8Array(vapidPublicKey);
        const subscription = await registration.pushManager.subscribe({
            userVisibleOnly: true,
            applicationServerKey
        });
        const json = subscription.toJSON();
        return {
            endpoint: json.endpoint,
            p256dh: json.keys.p256dh,
            auth: json.keys.auth,
            oldEndpoint: oldEndpoint !== json.endpoint ? oldEndpoint : null
        };
    },

    async isSubscribed() {
        if (!('serviceWorker' in navigator)) return false;
        const registration = await navigator.serviceWorker.ready;
        const subscription = await registration.pushManager.getSubscription();
        return subscription !== null;
    },

    async getSubscription() {
        if (!('serviceWorker' in navigator)) return null;
        const registration = await navigator.serviceWorker.ready;
        const subscription = await registration.pushManager.getSubscription();
        if (!subscription) return null;
        const json = subscription.toJSON();
        return {
            endpoint: json.endpoint,
            p256dh: json.keys.p256dh,
            auth: json.keys.auth
        };
    },

    async unsubscribe() {
        if (!('serviceWorker' in navigator)) return null;
        const registration = await navigator.serviceWorker.ready;
        const subscription = await registration.pushManager.getSubscription();
        if (subscription) {
            const endpoint = subscription.endpoint;
            await subscription.unsubscribe();
            return endpoint;
        }
        return null;
    },

    // Takes away the notifications the worker shows for these conversations (it tags each by its topic),
    // and answers how many went. With repliesOnly, only those that told of a finished reply: an ask's waits
    // for its answer. None from a page nobody is looking at: a hidden page still holds its conversation
    // open and reads it as a reply ends, and that reply's notification is what the person is waiting for.
    // The registration is asked for, not awaited ready: a page with no worker would wait for good.
    async closeFor(topicIds, repliesOnly) {
        if (document.visibilityState !== 'visible' || !('serviceWorker' in navigator)) return 0;
        const registration = await navigator.serviceWorker.getRegistration();
        if (!registration?.getNotifications) return 0;

        const tags = new Set(topicIds.map(id => `topic:${id}`));
        const going = (await registration.getNotifications())
            .filter(shown => tags.has(shown.tag) && (!repliesOnly || shown.data?.reply === true));
        going.forEach(shown => shown.close());
        return going.length;
    },

    _urlBase64ToUint8Array(base64String) {
        const padding = '='.repeat((4 - base64String.length % 4) % 4);
        const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
        const rawData = window.atob(base64);
        return Uint8Array.from([...rawData].map(char => char.charCodeAt(0)));
    }
};
