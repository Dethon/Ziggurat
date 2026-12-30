// Small helpers: clipboard, inline edit, the tooltip, the alert tone, a bubble's menu.

window.clipboardHelper = {
    copy: async function (text) {
        try {
            await navigator.clipboard.writeText(text);
        } catch {
            // Older browsers and insecure contexts
            const ta = document.createElement('textarea');
            ta.value = text;
            ta.style.position = 'fixed';
            ta.style.opacity = '0';
            document.body.appendChild(ta);
            ta.select();
            document.execCommand('copy');
            document.body.removeChild(ta);
        }
    }
};

// The field replaces the title in place, so the name it opens with is the one already on
// screen: selecting it means typing replaces the title and a tap places the caret instead.
// rAF because the input only exists after Blazor's render commits.
window.inlineEdit = {
    focusAndSelect: function (el) {
        if (!el) return;
        requestAnimationFrame(() => {
            el.focus();
            el.select();
        });
    }
};

// The page's one tooltip (MainLayout's #tooltip), for any [data-tooltip].

(function () {
    let timeout;
    const tooltip = () => document.getElementById('tooltip');
    const margin = 8;

    // Above the pointer, clear of the control it names, and never past the screen's edge; below the
    // pointer only when there is no room above.
    const placeTooltip = (tip, x, y) => {
        tip.style.left = '0px';
        tip.style.top = '0px';
        const { width, height } = tip.getBoundingClientRect();
        const above = y - height - 20;
        const top = above >= margin ? above : y + 20;
        tip.style.left = Math.min(Math.max(x, margin), Math.max(margin, window.innerWidth - width - margin)) + 'px';
        tip.style.top = Math.min(top, Math.max(margin, window.innerHeight - height - margin)) + 'px';
    };

    document.addEventListener('mouseenter', e => {
        const target = e.target.closest?.('[data-tooltip]');
        if (!target) return;

        // A control's icon is entered after the control itself: one tooltip waits, or the first would
        // show after the pointer had left.
        clearTimeout(timeout);
        const x = e.clientX, y = e.clientY;
        timeout = setTimeout(() => {
            const tip = tooltip();
            if (tip) {
                tip.textContent = target.dataset.tooltip;
                placeTooltip(tip, x, y);
                tip.classList.add('visible');
            }
        }, 400);
    }, true);

    document.addEventListener('mouseleave', e => {
        if (e.target.closest?.('[data-tooltip]')) {
            clearTimeout(timeout);
            const tip = tooltip();
            if (tip) tip.classList.remove('visible');
        }
    }, true);
})();

// A ringing timer sounds until it ends: two beeps every 1.5 s and a buzz, drawn with Web Audio (no
// sound file). A page not yet touched may not be allowed to play; the alert still shows.
window.alertTone = {
    _context: null,
    _timer: null,

    start: function () {
        if (this._timer) return;
        try {
            this._context ??= new (window.AudioContext || window.webkitAudioContext)();
            this._context.resume?.();
        } catch {
            this._context = null;
        }
        const ring = () => {
            this._beep(0);
            this._beep(0.25);
            navigator.vibrate?.([200, 100, 200]);
        };
        ring();
        this._timer = setInterval(ring, 1500);
    },

    stop: function () {
        if (this._timer) clearInterval(this._timer);
        this._timer = null;
        navigator.vibrate?.(0);
    },

    _beep: function (at) {
        const ctx = this._context;
        if (!ctx) return;
        const start = ctx.currentTime + at;
        const oscillator = ctx.createOscillator();
        const gain = ctx.createGain();
        oscillator.frequency.value = 880;
        gain.gain.setValueAtTime(0.0001, start);
        gain.gain.exponentialRampToValueAtTime(0.3, start + 0.02);
        gain.gain.exponentialRampToValueAtTime(0.0001, start + 0.18);
        oscillator.connect(gain).connect(ctx.destination);
        oscillator.start(start);
        oscillator.stop(start + 0.2);
    }
};

// A bubble's actions menu opens below its button and leftward. It opens up where the messages area has
// no room below and more above (past the bottom it sits under the composer), and rightward where there
// is no room on the left and more on the right (the scroller clips what runs past its edge).
window.messageActions = {
    placement: function (button, menuHeight, menuWidth) {
        if (!button) return { up: false, start: false };
        const area = button.closest('.messages-area');
        const bounds = area
            ? area.getBoundingClientRect()
            : { top: 0, bottom: window.innerHeight, left: 0, right: window.innerWidth };
        const rect = button.getBoundingClientRect();
        const below = bounds.bottom - rect.bottom;
        const above = rect.top - bounds.top;
        const left = rect.right - bounds.left;
        const right = bounds.right - rect.left;
        return {
            up: below < menuHeight && above > below,
            start: left < menuWidth && right > left
        };
    }
};

// An admin row just opened, brought on screen: the row open before it closes above it, which moves it under the
// hand that opened it. One taller than the screen is shown from its top.
window.adminRow = {
    show: function (row) {
        const page = row.closest('.admin-content');
        row.scrollIntoView({
            block: row.offsetHeight > page.clientHeight * 0.8 ? 'start' : 'nearest',
            behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth'
        });
    }
};
