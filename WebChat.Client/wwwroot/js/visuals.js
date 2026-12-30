// Draws a visual, a page the agent showed the person, inside the chat. Nothing in it is trusted: the page may
// hold what a model copied from somewhere, or what somebody sent marked as one.
//
// What keeps it in, each needing the others:
// - the frame's sandbox has no allow-scripts, so nothing in it ever runs. It has allow-same-origin, which lets
//   this script measure the page, colour it and hear a link pressed; the two together would be no sandbox at
//   all, on the origin the admin area shares.
// - the policy, in the frame before the page is, so nothing in it is fetched from anywhere.
// - what a policy has no word for taken out of the page (_tamed): a browser looks up a name or opens a connection
//   because a page hints at it, and a name can carry what the page says.
// - frame-src 'none' in index.html, so the frame cannot be led to a site by a link this script did not hear.
window.visuals = {
    _policy: "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; media-src data:; base-uri 'none'; form-action 'none'",

    // In a reply the frame is as tall as its page, which cannot then be as tall as its window; across, a wide
    // one scrolls by itself.
    _inReply: 'html,body{height:auto!important;min-height:0!important}html{overflow-x:auto!important;overflow-y:hidden!important}',

    // How tall each was, so that one drawn again (a reply that ended, a row that came back) takes its place at
    // once and nothing under it moves.
    _heights: new Map(),

    // False where the page could not be drawn. A host that is not there is one taken away meanwhile, and nothing
    // went wrong.
    draw: async function (host, url, id, name, whole, schemes) {
        if (!host) return true;
        if (!whole && this._heights.has(id)) host.style.height = this._heights.get(id) + 'px';
        try {
            const answer = await fetch(url);
            if (!answer.ok) return false;
            const root = this._tamed(await answer.text());
            if (!host.isConnected) return true;
            const frame = await this._frame(host, name);
            if (frame) this._put(root, frame, host, id, whole, schemes);
            return true;
        } catch (error) {
            console.error('A visual could not be drawn', error);
            return false;
        }
    },

    // The page as a tree, read where nothing in it is fetched, and never written out and read a second time: what
    // comes back from that is not always what was looked at. Without what hints at an address, and without the
    // names a document would answer with instead of its own members (<img name="addEventListener">). A form does
    // the same to itself, so it is reached past.
    _tamed: function (html) {
        const page = new DOMParser().parseFromString(html, 'text/html');
        const all = selector => [...Document.prototype.querySelectorAll.call(page, selector)];
        all('link, meta[http-equiv], iframe, frame, object, embed').forEach(element => element.remove());
        all('img[name], form[name]').forEach(element => Element.prototype.removeAttribute.call(element, 'name'));
        return all('html')[0];
    },

    // Empty but for its policy, which outlives the element that states it. Browsers look up the names of a page's
    // links ahead of a press until told not to. Null where it was taken away before it was there.
    _frame: async function (host, name) {
        const frame = document.createElement('iframe');
        frame.className = 'visual-frame';
        frame.title = name;
        frame.setAttribute('sandbox', 'allow-same-origin');
        frame.srcdoc = `<!doctype html><meta http-equiv="Content-Security-Policy" content="${this._policy}">`
            + '<meta http-equiv="x-dns-prefetch-control" content="off">';
        await new Promise(loaded => {
            frame.addEventListener('load', loaded, { once: true });
            host.replaceChildren(frame);
        });
        return frame.contentDocument ? frame : null;
    },

    _put: function (root, frame, host, id, whole, schemes) {
        const page = frame.contentDocument;
        root.setAttribute('data-theme', this._theme());
        if (!whole) {
            const style = document.createElement('style');
            style.textContent = this._inReply;
            root.prepend(style);
        }

        page.replaceChild(page.adoptNode(root), page.documentElement);
        if (page.title) frame.title = page.title;
        page.addEventListener('click', event => this._follow(event, schemes));
        if (whole) {
            // The keyboard is the frame's once something in it is pressed; closing the viewer is the page's.
            page.addEventListener('keydown', event => {
                if (event.key === 'Escape') host.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
            });
        } else {
            // Nobody can scroll one back that a focus or a link inside it scrolled.
            page.addEventListener('scroll', () => { root.scrollTop = 0; });
            const watch = new ResizeObserver(() => this._fit(host, frame, id));
            watch.observe(root);
            watch.observe(host);
        }
    },

    // Measured in a window of no height: a page that sizes itself by its window would otherwise be given more
    // each time it was measured. The host keeps its own height meanwhile, so the conversation does not move.
    _fit: function (host, frame, id) {
        const root = frame.contentDocument?.documentElement;
        if (!root || !host.isConnected) return;
        frame.style.height = '1px';
        const page = Math.max(root.scrollHeight, Math.ceil(root.getBoundingClientRect().height));
        frame.style.height = page + 'px';
        const across = frame.contentWindow.innerHeight - root.clientHeight;
        const height = page + across;
        frame.style.height = height + 'px';
        host.style.height = height + 'px';
        host.classList.toggle('cut', height > host.clientHeight + 1 || this._goesPast(root, page + 1));
        this._heights.set(id, height);
    },

    // Whether anything to be seen is under what the frame shows. A page as tall as its window grows with the frame
    // it is given and never fits: mostly by a margin nobody misses, but what comes after it is pushed out whole.
    _goesPast: function (root, bottom) {
        if (root.scrollHeight <= bottom) return false;
        const under = seen => seen.getBoundingClientRect().bottom > bottom;
        const words = root.ownerDocument.createTreeWalker(root, NodeFilter.SHOW_TEXT);
        const range = root.ownerDocument.createRange();
        while (words.nextNode()) {
            if (!words.currentNode.data.trim()) continue;
            range.selectNode(words.currentNode);
            if (under(range)) return true;
        }
        return [...root.querySelectorAll('img, svg, video, hr')].some(under);
    },

    // A link opens beside the chat, by the rule a message's links follow; the frame goes nowhere.
    _follow: function (event, schemes) {
        const link = event.target.closest?.('a, area');
        const to = link?.getAttribute('href') ?? link?.getAttribute('xlink:href');
        if (to == null) return;
        event.preventDefault();
        if (!to) return;
        if (to.startsWith('#')) {
            link.ownerDocument.getElementById(to.slice(1))?.scrollIntoView({ block: 'nearest' });
            return;
        }

        if (!URL.canParse(to, document.baseURI)) return;
        const address = new URL(to, document.baseURI);
        if (schemes.includes(address.protocol.slice(0, -1))) window.open(address.href, '_blank', 'noopener,noreferrer');
    },

    _theme: () => document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light'
};

new MutationObserver(() => {
    for (const frame of document.querySelectorAll('.visual-frame')) {
        frame.contentDocument?.documentElement.setAttribute('data-theme', window.visuals._theme());
    }
}).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
