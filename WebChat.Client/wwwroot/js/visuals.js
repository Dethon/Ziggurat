// Draws a visual, a page the agent showed the person, inside the chat. Nothing in it is trusted: the page may
// hold what a model copied from somewhere, or what somebody sent marked as one.
//
// What keeps it in, each needing the others:
// - the frame's sandbox has no allow-scripts, so nothing in it ever runs. It has allow-same-origin, which lets
//   this script measure the page, colour it and hear a link pressed; the two together would be no sandbox at
//   all, on the origin the admin area shares.
// - the policy, first in the page, so nothing in it is fetched from anywhere.
// - frame-src 'none' in index.html, so the frame cannot be led to a site by a link this script did not hear.
window.visuals = {
    _policy: "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; media-src data:; base-uri 'none'; form-action 'none'",

    // In a reply the frame is as tall as its page, which cannot then be as tall as its window; across, a wide
    // one scrolls by itself.
    _inReply: '<style>html,body{height:auto!important;min-height:0!important}html{overflow-x:auto!important;overflow-y:hidden!important}</style>',

    // How tall each was, so that one drawn again (a reply that ended, a row that came back) takes its place at
    // once and nothing under it moves.
    _heights: new Map(),

    // False where the page could not be fetched.
    draw: async function (host, url, id, name, whole, schemes) {
        if (!whole && this._heights.has(id)) host.style.height = this._heights.get(id) + 'px';
        let html;
        try {
            const answer = await fetch(url);
            if (!answer.ok) return false;
            html = await answer.text();
        } catch {
            return false;
        }

        // Taken away meanwhile: there is nowhere to draw it, and nothing went wrong.
        if (!host.isConnected) return true;

        const frame = document.createElement('iframe');
        frame.className = 'visual-frame';
        frame.title = name;
        frame.setAttribute('sandbox', 'allow-same-origin');
        frame.srcdoc = `<!doctype html><html data-theme="${this._theme()}"><meta charset="utf-8">`
            + `<meta http-equiv="Content-Security-Policy" content="${this._policy}">${whole ? '' : this._inReply}${html}`;
        await new Promise(loaded => {
            frame.addEventListener('load', loaded, { once: true });
            host.replaceChildren(frame);
        });

        const page = frame.contentDocument;
        if (!page) return true;
        if (page.title) frame.title = page.title;
        page.addEventListener('click', event => this._follow(event, schemes));
        if (whole) {
            // The keyboard is the frame's once something in it is pressed; closing the viewer is the page's.
            page.addEventListener('keydown', event => {
                if (event.key === 'Escape') host.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
            });
        } else {
            const watch = new ResizeObserver(() => this._fit(host, frame, id));
            watch.observe(page.documentElement);
            watch.observe(host);
        }
        return true;
    },

    // Measured in a window of no height: a page that sizes itself by its window would otherwise be given more
    // each time it was measured. The host keeps its own height meanwhile, so the conversation does not move.
    _fit: function (host, frame, id) {
        const root = frame.contentDocument?.documentElement;
        if (!root || !host.isConnected) return;
        frame.style.height = '1px';
        const page = Math.ceil(root.getBoundingClientRect().height);
        frame.style.height = page + 'px';
        const across = frame.contentWindow.innerHeight - root.clientHeight;
        const height = page + across;
        frame.style.height = height + 'px';
        host.style.height = height + 'px';
        host.classList.toggle('cut', height > host.clientHeight + 1);
        this._heights.set(id, height);
    },

    // A link opens beside the chat, by the rule a message's links follow; the frame goes nowhere.
    _follow: function (event, schemes) {
        const link = event.target.closest?.('a, area');
        const to = link?.getAttribute('href') ?? link?.getAttribute('xlink:href');
        if (!to) return;
        event.preventDefault();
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
