// The Hearth: on a phone, the bottom sheet's drag gesture.

window.hearthSheet = {
    _el: null, _ref: null, _rows: null,
    _startY: 0, _startX: 0, _lastY: 0, _lastT: 0, _vy: 0, _dragging: false, _axisLocked: null, _startOffset: 0,
    _rowsStartY: 0, _rowsAtTop: false, _rowsAtBottom: false, _rowsMode: null,

    register: function (peekBar, dotnetRef) {
        const sheet = peekBar.closest('.hearth');
        if (!sheet) return;
        this._el = sheet;
        this._ref = dotnetRef;
        this._rows = sheet.querySelector('.hearth-rows');
        sheet.addEventListener('pointerdown', this._onDown);
        // Chromium decides what a gesture was from the touch stream: a fast drag's touchmoves left
        // unconsumed leave the next tap, for about a second, with no click at all. preventDefault on
        // pointermove does not reach that decision; only the touch event does.
        sheet.addEventListener('touchmove', this._onSheetTouchMove, { passive: false });
        // The conversation list scrolls natively; a pull-down at its very top collapses the sheet.
        // Touch handlers, not pointer, so the list's scrolling keeps its momentum.
        if (this._rows) {
            this._rows.addEventListener('touchstart', this._onRowsTouchStart, { passive: true });
            this._rows.addEventListener('touchmove', this._onRowsTouchMove, { passive: false });
            this._rows.addEventListener('touchend', this._onRowsTouchEnd);
            this._rows.addEventListener('touchcancel', this._onRowsTouchEnd);
            // Within a screenful of the list's bottom, the next page is asked for.
            this._rows.addEventListener('scroll', this._onRowsScroll, { passive: true });
        }
    },

    _onRowsScroll: function () {
        const h = window.hearthSheet;
        const rows = h._rows;
        if (!rows || !h._ref) return;
        if (rows.scrollTop + rows.clientHeight < rows.scrollHeight - rows.clientHeight) return;
        h._ref.invokeMethodAsync('ReachedEndOfList');
    },

    // A list too short to scroll never reaches its bottom, so it asks after each render; the paging
    // effect decides whether anything is left to fetch.
    checkRows: function () {
        const h = window.hearthSheet;
        if (!h._rows || !h._ref) return;
        if (h._rows.scrollHeight > h._rows.clientHeight) return;
        h._ref.invokeMethodAsync('ReachedEndOfList');
    },

    _isSheet: function () { return window.matchMedia('(max-width: 767px)').matches; },

    focus: function (el) { if (el) requestAnimationFrame(() => el.focus()); },

    _onDown: function (e) {
        const h = window.hearthSheet;
        if (!h._isSheet()) return;                  // desktop rail doesn't drag
        const onHandle = !!e.target.closest('.hearth-handle');
        // Off the handle, a press on a control means that control.
        if (!onHandle && e.target.closest('button, dialog, input, textarea, select')) return;
        // The list has its own pull-to-collapse (the touch handlers below).
        if (h._rows && h._rows.contains(e.target)) return;
        h._startY = h._lastY = e.clientY; h._startX = e.clientX; h._lastT = e.timeStamp;
        // From where the sheet rests (0 = full … restPeek = peek), not snapped to the peek.
        const rect = h._el.getBoundingClientRect();
        h._startOffset = rect.top - (window.innerHeight - rect.height);
        h._vy = 0; h._axisLocked = null; h._dragging = true;
        document.addEventListener('pointermove', h._onMove, { passive: false });
        document.addEventListener('pointerup', h._onUp);
    },

    _onMove: function (e) {
        const h = window.hearthSheet;
        if (!h._dragging) return;
        const dy = e.clientY - h._startY;
        const dx = e.clientX - h._startX;
        if (h._axisLocked === null) {
            const THRESH = 8;                       // px before committing to an axis
            if (Math.abs(dy) < THRESH && Math.abs(dx) < THRESH) return;
            h._axisLocked = Math.abs(dy) >= Math.abs(dx) ? 'y' : 'x';
            if (h._axisLocked === 'y') h._el.classList.add('dragging');
        }
        if (h._axisLocked !== 'y') return;
        // Written synchronously: deferred to requestAnimationFrame, the last move's write lands after the
        // release has settled, and its stale inline offset overrides every later detent.
        const base = h._el.getBoundingClientRect().height; // ~92dvh
        const restPeek = base - 64;
        const offset = Math.min(restPeek, Math.max(0, h._startOffset + dy));
        h._el.style.setProperty('--sheet-offset', offset + 'px');
        h._vy = (e.clientY - h._lastY) / Math.max(1, e.timeStamp - h._lastT);
        h._lastY = e.clientY; h._lastT = e.timeStamp;
        e.preventDefault();
    },

    // Gated on _dragging rather than on the axis lock: the lock only engages 8px in, and the
    // moves before it are part of the same gesture. _onDown leaves _dragging false for touches
    // inside the conversation list, so its native scrolling is untouched.
    _onSheetTouchMove: function (e) {
        if (window.hearthSheet._dragging) e.preventDefault();
    },

    _onUp: function () {
        const h = window.hearthSheet;
        h._dragging = false;
        h._el.classList.remove('dragging');
        document.removeEventListener('pointermove', h._onMove);
        document.removeEventListener('pointerup', h._onUp);
        const wasDrag = h._axisLocked === 'y';
        const traveled = Math.abs(h._lastY - h._startY);
        h._settle();
        // After a real drag the trailing click is swallowed, or the handle's CycleDetent fires on top of
        // the committed detent. Below the tap slop it was a tap whose finger drifted: the click is meant.
        const TAP_SLOP = 24;                        // px
        if (wasDrag && traveled >= TAP_SLOP) h._swallowTrailingClick();
    },

    // A drag's own trailing click arrives with no pointerdown before it; a genuine follow-up tap starts
    // with one, so the first pointerdown disarms the swallow.
    _swallowTrailingClick: function () {
        function cleanup() {
            document.removeEventListener('click', swallow, true);
            document.removeEventListener('pointerdown', cleanup, true);
        }
        function swallow(ev) { ev.stopPropagation(); ev.preventDefault(); cleanup(); }
        document.addEventListener('click', swallow, { capture: true });
        document.addEventListener('pointerdown', cleanup, { capture: true });
        setTimeout(cleanup, 350);
    },

    _settle: function () {
        const h = window.hearthSheet;
        if (h._axisLocked !== 'y') { h._el.style.removeProperty('--sheet-offset'); return; }
        const base = h._el.getBoundingClientRect().height;
        const current = parseFloat(getComputedStyle(h._el).getPropertyValue('--sheet-offset')) || (base - 64);
        const ratio = current / base;               // 0 = full, ~1 = peek
        const FLICK = 0.6;                          // px/ms
        let detent;
        if (h._vy < -FLICK) detent = 'Full';
        else if (h._vy > FLICK) detent = 'Peek';
        else detent = ratio > 0.66 ? 'Peek' : ratio > 0.28 ? 'Half' : 'Full';
        h._el.style.removeProperty('--sheet-offset');   // let the .detent-* class drive the resting transform
        if (h._ref) h._ref.invokeMethodAsync('CommitDetent', detent);
    },

    // ---- Conversation list: native scroll, plus pull-to-collapse at the top ----

    _onRowsTouchStart: function (e) {
        const h = window.hearthSheet;
        h._rowsMode = null;
        if (!h._isSheet() || e.touches.length !== 1) return;
        h._rowsStartY = h._lastY = e.touches[0].clientY;
        h._rowsAtTop = h._rows.scrollTop <= 0;
        h._rowsAtBottom = h._rows.scrollTop + h._rows.clientHeight >= h._rows.scrollHeight - 1;
        h._lastT = e.timeStamp; h._vy = 0;
        const rect = h._el.getBoundingClientRect();
        h._startOffset = rect.top - (window.innerHeight - rect.height);
    },

    _onRowsTouchMove: function (e) {
        const h = window.hearthSheet;
        if (h._rowsMode === 'native' || !h._isSheet() || e.touches.length !== 1) return;
        const y = e.touches[0].clientY;
        const dy = y - h._rowsStartY;
        if (h._rowsMode === null) {
            // On a list too short to scroll both edge flags are true, so this decides every touch.
            // Below the tap slop it is a tap whose finger drifted: engaging the sheet would eat its
            // click on browsers that deliver touchmove under their own click slop.
            const TAP_SLOP = 24;
            if (Math.abs(dy) < TAP_SLOP) return;
            // Pull down at the top collapses, pull up at the bottom expands; anything else scrolls.
            if ((h._rowsAtTop && dy > 0) || (h._rowsAtBottom && dy < 0)) {
                h._rowsMode = 'sheet'; h._el.classList.add('dragging');
                h._rowsStartY = y;                  // track from here: no slop-sized jump
            }
            else { h._rowsMode = 'native'; return; }
        }
        e.preventDefault();
        const base = h._el.getBoundingClientRect().height;
        const restPeek = base - 64;
        const offset = Math.min(restPeek, Math.max(0, h._startOffset + (y - h._rowsStartY)));
        h._el.style.setProperty('--sheet-offset', offset + 'px');
        h._vy = (y - h._lastY) / Math.max(1, e.timeStamp - h._lastT);
        h._lastY = y; h._lastT = e.timeStamp;
    },

    _onRowsTouchEnd: function () {
        const h = window.hearthSheet;
        if (h._rowsMode === 'sheet') {
            h._el.classList.remove('dragging');
            h._axisLocked = 'y';
            h._settle();
            // Or the pull-to-collapse also selects a topic.
            h._swallowTrailingClick();
        }
        h._rowsMode = null;
    },

    registerCommandKey: function (dotnetRef) {
        document.addEventListener('keydown', function (e) {
            if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k'
                && !(e.target.classList && e.target.classList.contains('chat-input'))) {
                e.preventDefault();
                dotnetRef.invokeMethodAsync('OpenSearch');
            }
        });
    }
};
