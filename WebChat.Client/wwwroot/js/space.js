// What names the household's space on the page: the favicon and title, the manifest, the accent.

window.faviconHelper = {
    _baseTitle: document.title,

    setColor: function (color) {
        if (!/^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/.test(color)) return;
        const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 120 50" width="120" height="50"><text x="60" y="38" text-anchor="middle" font-family="Arial, sans-serif" font-size="40" fill="${color}">ᓚᘏᗢ</text></svg>`;
        const link = document.querySelector('link[rel="icon"]');
        if (link) {
            link.href = 'data:image/svg+xml,' + encodeURIComponent(svg);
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
    setSpace: function (slug, name, color) {
        const link = document.querySelector('link[rel="manifest"]');
        if (!link || !window.spaceManifest) return;
        window.spaceManifest.remember(slug, name, color);
        const href = window.spaceManifest.href(slug, name, color);
        if (link.getAttribute('href') !== href) {
            link.setAttribute('href', href);
        }
    }
};

window.accentHelper = {
    setVar: function (color) {
        if (!/^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/.test(color)) return;
        document.documentElement.style.setProperty('--space-accent', color);
    }
};
