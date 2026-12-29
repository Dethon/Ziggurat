// The composer's field and files, dismissing a dropdown, and opening attachments.

// Enter sends and so must not also add a line (Shift+Enter still does) — except where the keyboard
// is a phone's, which has no Shift to hold: there Enter is the new line and Send is a button
// (ChatInputLogic.SendsOnEnter decides the sending half from the same answer).
document.addEventListener('keydown', function (e) {
    if (!e.target.classList.contains('chat-input')) return;
    if (e.key === 'Enter' && !e.shiftKey && !window.chatInput.enterAddsALine()) {
        e.preventDefault();
    }

    // While the composer offers commands (ChatInput marks the field) the arrows walk them, and Enter or
    // Tab write the highlighted one out, on a phone too: none of them is the field's own key then.
    const commands = e.target.dataset.commandKeys;
    if (commands && (e.key === 'ArrowUp' || e.key === 'ArrowDown')) {
        e.preventDefault();
    }
    if (commands === 'completing' && (e.key === 'Enter' || e.key === 'Tab') && !e.shiftKey) {
        e.preventDefault();
    }
});

window.chatInput = {
    // The device's main way in is a finger: its keyboard is the one on the screen.
    enterAddsALine: function () {
        return window.matchMedia('(hover: none) and (pointer: coarse)').matches;
    },

    autoResize: function (element) {
        if (!element) return;

        // Reset first, or scrollHeight never shrinks; CSS's max-height caps the result. The height
        // set is the border box's and scrollHeight leaves the border out: without it the field
        // came out a border short and scrolled by that much, one line included.
        element.style.height = 'auto';
        const border = element.offsetHeight - element.clientHeight;
        element.style.height = (element.scrollHeight + border) + 'px';
    },

    // A pasted screenshot and dropped files both go through the composer's own file input, whose change
    // event the component already listens to: one path in rather than three. The input is looked for as
    // the files come: a dictation and voice mode take it off the page and put a new one back.
    bindFileDrops: function (composer) {
        if (!composer) return;

        composer.addEventListener('dragover', function (e) { e.preventDefault(); });
        composer.addEventListener('drop', function (e) {
            if (window.chatInput._hand(composer, e.dataTransfer && e.dataTransfer.files)) e.preventDefault();
        });
        composer.addEventListener('focusin', () => this._use(composer));
        this._use(composer);
    },

    // The composers on the page, the one last written in first: a side chat's is there beside the main chat's.
    _composers: [],

    _use: function (composer) {
        this._composers = [composer, ...this._composers.filter(c => c !== composer && c.isConnected)];
    },

    _hand: function (composer, files) {
        const input = composer.querySelector('input[type=file]');
        if (!input || input.disabled || !files || files.length === 0) return false;
        const transfer = new DataTransfer();
        for (const file of files) transfer.items.add(file);
        input.files = transfer.files;
        input.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    }
};

// On the document, since the textarea is not always focused when a screenshot is pasted: it goes to the composer
// last written in.
document.addEventListener('paste', function (e) {
    const composer = window.chatInput._composers.find(c => c.isConnected);
    const files = Array.from((e.clipboardData && e.clipboardData.files) || []);
    if (composer && files.length > 0 && window.chatInput._hand(composer, files)) e.preventDefault();
});

// A press outside a dropdown closes it and must still reach what it was aimed at, so no full-screen
// backdrop (it eats the press: two taps per selection on a phone). Captured on the document, never
// preventDefault or stopPropagation: the press closes the menu on its way to its row.
window.outsidePress = {
    _watchers: new Map(),

    watch: function (root, dotnetRef) {
        if (!root) return;
        this.unwatch(root);
        const onDown = e => {
            if (root.contains(e.target)) return;
            window.outsidePress.unwatch(root);
            dotnetRef.invokeMethodAsync('CloseFromOutsidePress');
        };
        document.addEventListener('pointerdown', onDown, { capture: true });
        this._watchers.set(root, onDown);
    },

    unwatch: function (root) {
        const onDown = root && this._watchers.get(root);
        if (!onDown) return;
        document.removeEventListener('pointerdown', onDown, true);
        this._watchers.delete(root);
    }
};

// The picture viewer, zoomed to a picture's own size: scrolled to its middle, so it opens where it was.
window.imageViewer = {
    center: function (stage) {
        if (!stage) {
            return;
        }

        stage.scrollLeft = (stage.scrollWidth - stage.clientWidth) / 2;
        stage.scrollTop = (stage.scrollHeight - stage.clientHeight) / 2;
    }
};

window.attachments = {
    open: function (url, fileName) {
        const link = document.createElement('a');
        link.href = url;
        link.download = fileName || '';
        link.target = '_blank';
        link.rel = 'noopener';
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
    }
};

document.addEventListener('input', function (e) {
    if (e.target.classList.contains('chat-input')) {
        window.chatInput.autoResize(e.target);
    }
});
