// The theme. Its localStorage key 'theme' is also read by index.html before first paint and by
// /accounts/theme.js (accounts rule).

window.themeManager = {
    getTheme: function () {
        return document.documentElement.getAttribute('data-theme') || 'light';
    },

    setTheme: function (theme) {
        document.documentElement.setAttribute('data-theme', theme);
        localStorage.setItem('theme', theme);
        return theme;
    },

    toggleTheme: function () {
        const current = this.getTheme();
        const next = current === 'dark' ? 'light' : 'dark';
        return this.setTheme(next);
    },

    init: function () {
        const stored = localStorage.getItem('theme');
        if (stored) {
            document.documentElement.setAttribute('data-theme', stored);
            return stored;
        }

        if (window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches) {
            document.documentElement.setAttribute('data-theme', 'dark');
            return 'dark';
        }

        return 'light';
    }
};

themeManager.init();

if (window.matchMedia) {
    window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', function (e) {
        if (!localStorage.getItem('theme')) {
            themeManager.setTheme(e.matches ? 'dark' : 'light');
        }
    });
}

// The page coming back to the foreground, for the hub's reconnect check, and leaving it, for what the
// device keeps of the visit (LastVisitEffect).

window.visibilityHelper = {
    _dotnetRef: null,

    // Whether the page is where nobody is looking, for what only a page looked at does (IPageVisibility).
    isHidden: function () {
        return document.visibilityState === 'hidden';
    },

    register: function (dotnetRef) {
        this._dotnetRef = dotnetRef;
        // pageshow also fires on a bfcache restore, which is how an Android PWA often resumes (with no
        // visibilitychange); online fires when connectivity returns. The .NET side dedupes the calls.
        document.addEventListener('visibilitychange', this._onResume);
        window.addEventListener('pageshow', this._onResume);
        window.addEventListener('online', this._onResume);
        document.addEventListener('visibilitychange', this._onLeave);
    },

    _onLeave: function () {
        const ref = window.visibilityHelper._dotnetRef;
        if (ref && document.visibilityState === 'hidden') {
            ref.invokeMethodAsync('OnPageHidden');
        }
    },

    _onResume: function () {
        const ref = window.visibilityHelper._dotnetRef;
        if (ref && document.visibilityState === 'visible') {
            ref.invokeMethodAsync('OnPageVisible');
        }
    }
};
