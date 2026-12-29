// A side chat's needs of the page: the words selected in an answer, for the button beside them
// (Components/Chat/SelectedWords.razor), and whether the panel stands over the main chat.
window.sideChat = {
    _ref: null,
    _listening: false,
    _timer: 0,
    _pressing: false,
    _told: null,

    watchSelection: function (ref) {
        this._ref = ref;
        this._told = null;
        if (this._listening) return;
        this._listening = true;

        // At most this often rather than once it stops: a reply streaming in scrolls its area without a pause.
        const soon = () => {
            this._timer ||= setTimeout(() => {
                this._timer = 0;
                this._tell();
            }, 150);
        };
        const pressing = is => () => {
            this._pressing = is;
            soon();
        };
        document.addEventListener('selectionchange', soon);
        document.addEventListener('scroll', soon, { capture: true, passive: true });
        window.addEventListener('resize', soon);
        document.addEventListener('pointerdown', pressing(true), true);
        document.addEventListener('pointerup', pressing(false), true);
        document.addEventListener('pointercancel', pressing(false), true);
    },

    unwatchSelection: function () {
        this._ref = null;
    },

    endSelection: function () {
        document.getSelection()?.removeAllRanges();
    },

    // By how it is laid out, so the width it changes at is the stylesheet's alone (css/side-chat.css).
    coversTheChat: function () {
        const panel = document.querySelector('.side-chat');
        return !!panel && getComputedStyle(panel).position !== 'static';
    },

    _tell: function () {
        if (!this._ref) return;

        // A drag still going would find the button under it.
        const found = this._pressing ? null : this._found();
        const said = JSON.stringify(found);
        if (said === this._told) return;
        this._told = said;
        (found
            ? this._ref.invokeMethodAsync('Selected', found.words, found.aside, found.left, found.top)
            : this._ref.invokeMethodAsync('Unselected')).catch(() => { /* the page is going away */ });
    },

    // Selected by where it begins: a triple click ends at the start of whatever follows the answer.
    _found: function () {
        const selection = document.getSelection();
        if (!selection || selection.isCollapsed || selection.rangeCount === 0) return null;
        const range = selection.getRangeAt(0);
        const from = range.startContainer.nodeType === Node.ELEMENT_NODE
            ? range.startContainer
            : range.startContainer.parentElement;
        const answer = from?.closest('.message-wrapper.agent .message-content');
        const area = answer?.closest('.messages-area');
        const words = selection.toString().trim();
        if (!area || !words) return null;

        const bounds = area.getBoundingClientRect();
        const whole = range.getBoundingClientRect();
        if (whole.bottom < bounds.top || whole.top > bounds.bottom) return null;

        // Under the words, where a phone does not put its own selection menu, and never off the area's edge.
        const end = [...range.getClientRects()].filter(r => r.width > 0).at(-1) ?? whole;
        const within = (value, least, most) => Math.round(Math.max(least, Math.min(value, Math.max(least, most))));
        return {
            words,
            aside: !!area.closest('.side-chat'),
            left: within(end.left + end.width / 2, bounds.left + 80, bounds.right - 80),
            top: within(end.bottom + 8, bounds.top + 4, bounds.bottom - 40)
        };
    }
};
