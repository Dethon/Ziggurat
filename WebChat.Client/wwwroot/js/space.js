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
        // Where the hub has named no space (the admin pages, or not yet), what the page linked first is
        // drawn again from what this device remembers, as index.html drew it.
        const known = window.spaceManifest.remembered();
        faviconHelper.setColor(faviconHelper._color || known.color || window.spaceMark.defaultColor);
        const link = document.querySelector('link[rel="manifest"]');
        if (manifestHelper._space) manifestHelper.setSpace.apply(manifestHelper, manifestHelper._space);
        else if (link) link.setAttribute('href', window.spaceManifest.href(known.slug, known.name, known.color));
        return window.spaceMark.get();
    },

    watch: function (element, component) {
        let timer = null;
        const release = () => {
            clearTimeout(timer);
            timer = null;
        };
        // The press a hold ends in is nobody's: not the menu's, not a link's. A finger's comes some
        // time after it lifts, so no clock says when it has gone by: the next press starting does. A
        // hold that ends in no press at all then costs the person nothing.
        const swallow = click => {
            click.stopImmediatePropagation();
            click.preventDefault();
            disarm();
        };
        const disarm = () => {
            window.removeEventListener('click', swallow, true);
            window.removeEventListener('pointerdown', disarm, true);
        };
        element.addEventListener('pointerdown', event => {
            if (event.button !== 0) return;
            release();
            timer = setTimeout(() => {
                timer = null;
                window.addEventListener('click', swallow, true);
                window.addEventListener('pointerdown', disarm, true);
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
