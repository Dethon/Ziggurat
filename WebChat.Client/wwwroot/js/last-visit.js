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

    // The screen itself, as the person left it, painted before the runtime is up: starting the runtime
    // takes a couple of seconds on a phone whatever is cached, and a spinner for that long is what an
    // app "starting" looks like. It is the page's own markup, stored and parsed again, so it goes in
    // only through the browser's sanitiser (Element.setHTML: no script, no handler, no javascript:
    // address, whatever was stored); a browser without one keeps the spinner. Inert, and over the app
    // rather than in it, so the app mounts beneath and takes over only once it has drawn the visit.
    const SCREEN = 'screen:';
    const SCREEN_LIMIT = 1_500_000;
    const SCREEN_GIVES_UP_AFTER = 20_000;
    const ENTRANCES_OVER_AFTER = 1_000;
    const CONVERSATION_AREA = '.messages-area';
    const ACCENT = /^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/;
    // What is on a screen for a moment and not part of where the person was.
    const PASSING = '.toast-container > *, .approval-modal-overlay, .alert-modal-overlay, .image-viewer, .held-send, .side-chat, .selected-words, .side-chats-menu';

    // A picture, clip or recording drawn from a ticket, which has run out by the next visit: asked for
    // again from the painted screen, each was refused.
    const TICKETED = 'img[src*="ticket="], video[src*="ticket="], audio[src*="ticket="]';
    const NO_PICTURE = 'data:image/gif;base64,R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==';
    // A reload gives a page no time to write, so the screen is also kept once it has come to rest.
    const AT_REST_AFTER = 1_000;

    const path = location.pathname.split('/').filter(Boolean);
    const slugShown = () => location.pathname.split('/')[1] || 'default';
    let keeping = null;

    const read = key => run('readonly', (store, answer) => {
        const request = store.get(key);
        request.onsuccess = () => answer(request.result?.json ?? null);
    });

    const paint = async () => {
        // An address naming a conversation (a notification tapped) asks for another screen than the last.
        if (!('setHTML' in Element.prototype) || path.length > 1 || new URLSearchParams(location.search).has('topic')) {
            return;
        }

        const kept = JSON.parse(await read(SCREEN + slugShown()) ?? 'null');
        if (!kept || typeof kept.html !== 'string' || document.querySelector('#app .main-layout')) {
            return;
        }

        const screen = document.createElement('div');
        screen.id = 'last-screen';
        screen.inert = true;
        screen.setHTML(kept.html, { sanitizer: { removeElements: [], removeAttributes: [] } });
        if (typeof kept.accent === 'string' && ACCENT.test(kept.accent)) {
            document.documentElement.style.setProperty('--space-accent', kept.accent);
        }

        // While the app mounts under the picture, what it draws does not arrive (css/base.css).
        document.documentElement.dataset.takingOver = '';
        document.body.append(screen);

        // The app opens a conversation at its end, wherever the reader had scrolled to, so that is where
        // it is painted, and held as the picture's fonts and images come in: the app taking over somewhere
        // else is the conversation moving under the reader's eyes.
        const conversations = [...screen.querySelectorAll(CONVERSATION_AREA)];
        const toTheEnd = () => conversations.forEach(area => area.scrollTop = area.scrollHeight);
        const grown = new ResizeObserver(toTheEnd);
        conversations.forEach(area => [area, ...area.children].forEach(row => grown.observe(row)));
        toTheEnd();
        setTimeout(leave, SCREEN_GIVES_UP_AFTER);
    };

    // The picture goes, and a moment later what the app draws arrives again: an entrance stilled while
    // it began is over by then, and one given its time back sooner would play out its end.
    const leave = () => {
        const screen = document.getElementById('last-screen');
        if (!screen) {
            return;
        }

        screen.remove();
        setTimeout(() => delete document.documentElement.dataset.takingOver, ENTRANCES_OVER_AFTER);
    };

    const keep = () => {
        const app = document.getElementById('app');
        if (!keeping || keeping !== slugShown() || document.getElementById('last-screen') || !app?.querySelector('.chat-container')) {
            return;
        }

        const copy = app.cloneNode(true);

        // The room each took and none of what filled it; the app draws them again on tickets of its own.
        const drawn = app.querySelectorAll(TICKETED);
        copy.querySelectorAll(TICKETED).forEach((media, at) => {
            const room = drawn[at].getBoundingClientRect();
            media.style.width = `${room.width}px`;
            media.style.height = `${room.height}px`;
            if (media.tagName === 'IMG') {
                media.src = NO_PICTURE;
            } else {
                media.removeAttribute('src');
            }
        });
        copy.querySelectorAll(PASSING).forEach(passing => passing.remove());

        const html = copy.innerHTML;
        const accent = document.documentElement.style.getPropertyValue('--space-accent').trim();
        run('readwrite', store => html.length > SCREEN_LIMIT
            ? store.delete(SCREEN + keeping)
            : store.put({ key: SCREEN + keeping, json: JSON.stringify({ html, accent }), at: Date.now() })).catch(() => { });
    };

    // Hidden is the last moment a phone promises a page before it may be gone.
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'hidden') {
            keep();
        }
    });
    window.addEventListener('pagehide', keep);

    let resting = 0;
    new MutationObserver(() => {
        clearTimeout(resting);
        resting = setTimeout(keep, AT_REST_AFTER);
    }).observe(document.getElementById('app'), { childList: true, subtree: true, characterData: true });

    paint().catch(() => { });

    return {
        // The app says whose screen may be kept, once what it shows is the hub's own.
        keepScreenOf: slug => {
            keeping = slug;
            clearTimeout(resting);
            resting = setTimeout(keep, AT_REST_AFTER);
        },

        // The app has drawn what it restored: two frames for that to be on screen, then the painted one
        // goes. A page that is not in front is given no frames, so a moment's wait ends it as well.
        handOver: () => {
            requestAnimationFrame(() => requestAnimationFrame(leave));
            setTimeout(leave, 250);
        },

        read,

        write: (key, json) => run('readwrite', store => {
            store.put({ key, json, at: Date.now() });
            if (key.startsWith(CONVERSATION)) {
                prune(store);
            }
        }),

        clear: () => {
            keeping = null;
            return run('readwrite', store => store.clear());
        }
    };
})();
