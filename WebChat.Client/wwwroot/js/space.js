// What names the household's space on the page: the favicon and title, the manifest, the accent.

window.faviconHelper = {
    _baseTitle: document.title,

    _color: null,

    setColor: function (color) {
        if (!window.spaceMark.hex.test(color)) return;
        this._color = color;
        const link = document.querySelector('link[rel="icon"]');
        if (link) {
            link.href = window.spaceMark.tabHref(color);
        }
    },

    setSpaceTitle: function (spaceName) {
        document.title = spaceName
            ? this._baseTitle + ' \u2014 ' + spaceName
            : this._baseTitle;
    }
};

// The page's host serves the manifest from what it is asked with, since it knows no household: the
// page names its space's slug, name and colour once the hub has told it them, and remembers them for
// the next launch's first manifest (index.html's spaceManifest).
window.manifestHelper = {
    _space: null,

    setSpace: function (slug, name, color) {
        this._space = [slug, name, color];
        const link = document.querySelector('link[rel="manifest"]');
        if (!link || !window.spaceManifest) return;
        window.spaceManifest.remember(slug, name, color);
        const href = window.spaceManifest.href(slug, name, color);
        if (link.getAttribute('href') !== href) {
            link.setAttribute('href', href);
        }
    }
};

// The mark this device shows (index.html's spaceMark). Holding the header's mark swaps the orbit for
// the cat and back: a hidden switch, so it is a hold and never a press, which is the spaces menu's.
// The tab and the manifest are drawn again at once, since neither changes with the space.
window.markHelper = {
    holdMs: 600,

    get: function () {
        return window.spaceMark.get();
    },

    swap: function () {
        const next = window.spaceMark.get() === 'cat' ? 'orbit' : 'cat';
        try {
            if (next === 'cat') localStorage.setItem('mark', 'cat');
            else localStorage.removeItem('mark');
        } catch (e) { }
        if (faviconHelper._color) faviconHelper.setColor(faviconHelper._color);
        if (manifestHelper._space) manifestHelper.setSpace.apply(manifestHelper, manifestHelper._space);
        return window.spaceMark.get();
    },

    watch: function (element, component) {
        let timer = null;
        const release = () => {
            clearTimeout(timer);
            timer = null;
        };
        element.addEventListener('pointerdown', event => {
            if (event.button !== 0) return;
            release();
            timer = setTimeout(() => {
                timer = null;
                // The press this hold ends in is nobody's: not the menu's, not a link's.
                window.addEventListener('click', click => {
                    click.stopImmediatePropagation();
                    click.preventDefault();
                }, { capture: true, once: true });
                component.invokeMethodAsync('MarkSwapped', this.swap()).catch(() => { });
            }, this.holdMs);
        });
        ['pointerup', 'pointercancel', 'pointerleave'].forEach(name => element.addEventListener(name, release));
        // A held picture is offered for saving on a phone, over the hold this listens for.
        element.addEventListener('contextmenu', event => event.preventDefault());
    }
};

window.accentHelper = {
    setVar: function (color) {
        if (!/^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/.test(color)) return;
        document.documentElement.style.setProperty('--space-accent', color);
    }
};
