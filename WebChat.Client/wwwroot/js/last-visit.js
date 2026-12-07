// What the page keeps on the device between visits (LastVisitEffect), so the app opened again draws
// what it last showed while the connection comes up. One database, wiped whole: it holds one person's
// conversations, and the accounts service's sign-in page deletes it by this name (SignedOutScript).
window.lastVisit = (() => {
    const DATABASE = 'webchat-last-visit';
    const KEPT = 'kept';
    // The visit of each space and the owner are few and small; conversations are what grows.
    const CONVERSATION = 'conversation:';
    const CONVERSATIONS_KEPT = 20;

    let opening = null;

    const open = () => opening ??= new Promise((resolve, reject) => {
        const request = indexedDB.open(DATABASE, 1);
        request.onupgradeneeded = () => request.result.createObjectStore(KEPT, { keyPath: 'key' });
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => {
            opening = null;
            reject(request.error);
        };
    });

    const run = async (mode, work) => {
        const database = await open();
        return await new Promise((resolve, reject) => {
            const transaction = database.transaction(KEPT, mode);
            let answer;
            transaction.oncomplete = () => resolve(answer);
            transaction.onerror = transaction.onabort = () => reject(transaction.error);
            work(transaction.objectStore(KEPT), value => answer = value);
        });
    };

    const prune = store => {
        const all = store.getAll();
        all.onsuccess = () => all.result
            .filter(entry => entry.key.startsWith(CONVERSATION))
            .sort((a, b) => b.at - a.at)
            .slice(CONVERSATIONS_KEPT)
            .forEach(entry => store.delete(entry.key));
    };

    return {
        read: key => run('readonly', (store, answer) => {
            const request = store.get(key);
            request.onsuccess = () => answer(request.result?.json ?? null);
        }),

        write: (key, json) => run('readwrite', store => {
            store.put({ key, json, at: Date.now() });
            if (key.startsWith(CONVERSATION)) {
                prune(store);
            }
        }),

        clear: () => run('readwrite', store => store.clear())
    };
})();
