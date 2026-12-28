// The conversations put in another order by hand: a row is dragged to where the person wants it, at once with
// a mouse, after a long press with a finger, since a swipe scrolls the list. The document's order is Blazor's,
// and it may draw the list again at any moment (a page loaded, a conversation begun): rows are only shifted by
// transform, and every frame reads them afresh.

window.topicOrder = {
    LONG_PRESS: 400,                                // ms
    MOUSE_SLOP: 6, TOUCH_SLOP: 10,                  // px a press may drift and still be a click, or a long press
    EDGE: 56, SCROLL_SPEED: 900,                    // px from an end of the list where it scrolls, px/s

    _rows: null, _ref: null, _press: null,

    register: function (rows, dotnetRef) {
        this._rows = rows;
        this._ref = dotnetRef;
        rows.addEventListener('pointerdown', this._onDown);
        // While capturing, ahead of the sheet's pull-to-collapse on this same list. Not passive: a touchmove
        // left unconsumed scrolls the list from under the row held.
        rows.addEventListener('touchmove', this._onTouchMove, { passive: false, capture: true });
        rows.addEventListener('contextmenu', this._onContextMenu);
    },

    _onDown: function (e) {
        const o = window.topicOrder;
        const held = o._press;
        if (held && !e.isPrimary) {
            if (!held.lifted) o._end();             // two fingers are no long press
            return;
        }
        if (held) o._end();                         // its release was never told
        const row = e.target.closest('.topic-item');
        if (!row || e.button !== 0 || e.target.closest('button') || !o._rows.hasAttribute('data-sortable')) return;
        const touch = e.pointerType !== 'mouse';
        o._press = {
            row, touch, id: e.pointerId, startX: e.clientX, startY: e.clientY, y: e.clientY,
            lifted: false, moved: false, after: null,
            timer: touch ? setTimeout(o._lift, o.LONG_PRESS) : 0
        };
        document.addEventListener('pointermove', o._onMove);
        document.addEventListener('pointerup', o._onUp);
        document.addEventListener('pointercancel', o._onCancel);
        document.addEventListener('keydown', o._onKey, true);
        window.addEventListener('blur', o._end);
    },

    _onMove: function (e) {
        const o = window.topicOrder, p = o._press;
        if (e.pointerId !== p.id) return;
        if (!p.touch && e.buttons === 0) { o._end(); return; }     // released outside the window
        p.y = e.clientY;
        if (p.lifted) return;
        const drift = Math.hypot(e.clientX - p.startX, e.clientY - p.startY);
        if (p.touch && drift > o.TOUCH_SLOP) o._end();
        else if (!p.touch && drift > o.MOUSE_SLOP) o._lift();
    },

    _onTouchMove: function (e) {
        if (!window.topicOrder._press?.lifted) return;
        e.preventDefault();
        e.stopPropagation();
    },

    _onContextMenu: function (e) {
        if (window.topicOrder._press?.touch) e.preventDefault();
    },

    _onUp: function (e) {
        const o = window.topicOrder;
        if (e.pointerId === o._press.id) o._end(true);
    },

    _onCancel: function (e) {
        const o = window.topicOrder;
        if (e.pointerId === o._press.id) o._end();
    },

    // The row goes back at once; the press goes on until its release, whose click is not meant for a row.
    _onKey: function (e) {
        const o = window.topicOrder, p = o._press;
        if (e.key !== 'Escape' || !p.lifted || p.abandoned) return;
        e.preventDefault();
        e.stopPropagation();
        o._putDown(p, false);
        p.abandoned = true;
    },

    _lift: function () {
        const o = window.topicOrder, p = o._press;
        if (!p.row.isConnected) { o._end(); return; }
        p.lifted = true;
        p.grip = p.startY - p.row.getBoundingClientRect().top;
        p.row.setAttribute('data-lifted', '');
        o._rows.setAttribute('data-sorting', '');
        if (p.touch) navigator.vibrate?.(15);
        p.at = performance.now();
        p.frame = requestAnimationFrame(o._onFrame);
    },

    _onFrame: function (now) {
        const o = window.topicOrder, p = o._press;
        if (!p.row.isConnected || !o._rows.hasAttribute('data-sortable')) { o._end(); return; }
        const box = o._rows.getBoundingClientRect(), top = box.top;
        // Half open, the sheet reaches below the screen, and the list with it.
        const bottom = Math.min(box.bottom, window.innerHeight);
        const past = p.y < top + o.EDGE ? p.y - top - o.EDGE : Math.max(0, p.y - bottom + o.EDGE);
        // Only towards where it is being taken: the topmost row picked up is within the edge already.
        if (past * (p.y - p.startY) > 0) {
            const pace = Math.max(-1, Math.min(1, past / o.EDGE));
            o._rows.scrollTop += pace * o.SCROLL_SPEED * Math.min(50, now - p.at) / 1000;
        }
        p.at = now;
        o._shift(p, top, bottom);
        p.frame = requestAnimationFrame(o._onFrame);
    },

    // The row held goes with the pointer, and the rows it has passed the middle of make room for it.
    _shift: function (p, top, bottom) {
        const o = window.topicOrder;
        const rows = [...o._rows.querySelectorAll('.topic-item')];
        const from = rows.indexOf(p.row), last = rows[rows.length - 1];
        const height = p.row.offsetHeight, scrolled = o._rows.scrollTop;
        const highest = Math.max(rows[0].offsetTop, scrolled);
        const lowest = Math.min(last.offsetTop + last.offsetHeight, scrolled + bottom - top) - height;
        const heldAt = Math.max(highest, Math.min(lowest, p.y - p.grip - top + scrolled));
        const room = height + parseFloat(getComputedStyle(p.row).marginBottom);
        const passed = rows.map((row, i) => {
            const middle = row.offsetTop + row.offsetHeight / 2;
            return i < from ? heldAt < middle : i > from && heldAt + height > middle;
        });
        rows.forEach((row, i) => {
            const by = i === from ? heldAt - row.offsetTop : passed[i] ? (i < from ? room : -room) : 0;
            row.style.transform = by ? `translateY(${by}px)` : '';
        });
        const above = rows.filter((_, i) => i < from ? !passed[i] : passed[i]);
        p.after = above[above.length - 1]?.dataset.topicId ?? null;
        p.moved = passed.includes(true);
    },

    // Also the window's blur listener, whose event is no drop.
    _end: function (dropped) {
        const o = window.topicOrder, p = o._press;
        o._press = null;
        clearTimeout(p.timer);
        document.removeEventListener('pointermove', o._onMove);
        document.removeEventListener('pointerup', o._onUp);
        document.removeEventListener('pointercancel', o._onCancel);
        document.removeEventListener('keydown', o._onKey, true);
        window.removeEventListener('blur', o._end);
        if (!p.lifted) return;
        window.hearthSheet.swallowTrailingClick();
        if (!p.abandoned) o._putDown(p, dropped === true && p.moved);
    },

    // Every row slides from where it was seen to where it now belongs. The page draws the new order before the
    // shifts are taken off, or the old one would be seen in between.
    _putDown: async function (p, move) {
        const o = window.topicOrder;
        cancelAnimationFrame(p.frame);
        const rows = [...o._rows.querySelectorAll('.topic-item')];
        const seenAt = rows.map(row => row.getBoundingClientRect().top);
        try {
            if (move) await o._ref.invokeMethodAsync('PutTopicAfter', p.row.dataset.topicId, p.after);
        } finally {
            rows.forEach(row => { row.style.transition = 'none'; row.style.transform = ''; });
            const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
            const slides = rows.map((row, i) => {
                const by = seenAt[i] - row.getBoundingClientRect().top;
                return by && !still
                    ? row.animate([{ transform: `translateY(${by}px)` }, { transform: 'none' }], { duration: 150, easing: 'ease-out' })
                    : null;
            });
            rows.forEach(row => { row.style.transition = ''; });
            o._rows.removeAttribute('data-sorting');
            const landed = slides[rows.indexOf(p.row)];
            if (landed) await landed.finished.catch(() => { });     // cancelled with a row taken off the page
            const again = o._press !== p && o._press?.row === p.row && o._press.lifted;
            if (!again) p.row.removeAttribute('data-lifted');
        }
    }
};
