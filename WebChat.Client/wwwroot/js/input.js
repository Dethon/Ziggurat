// The composer's field and files, dismissing a dropdown, and opening attachments.

// Prevent Enter from adding newlines in chat input (Shift+Enter still works)
document.addEventListener('keydown', function (e) {
    if (e.target.classList.contains('chat-input') && e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
    }
});

window.chatInput = {
    autoResize: function (element) {
        if (!element) return;

        // Reset first, or scrollHeight never shrinks; CSS's max-height caps the result.
        element.style.height = 'auto';
        element.style.height = element.scrollHeight + 'px';
    },

    reset: function (element) {
        if (!element) return;
        element.style.height = 'auto';
    },

    // A pasted screenshot and dropped files both go through the composer's own file input, whose change
    // event the component already listens to: one path in rather than three.
    bindFileDrops: function (composer) {
        if (!composer) return;
        const input = composer.querySelector('input[type=file]');
        if (!input) return;

        const hand = function (files) {
            if (!files || files.length === 0) return false;
            const transfer = new DataTransfer();
            for (const file of files) transfer.items.add(file);
            input.files = transfer.files;
            input.dispatchEvent(new Event('change', { bubbles: true }));
            return true;
        };

        composer.addEventListener('dragover', function (e) { e.preventDefault(); });
        composer.addEventListener('drop', function (e) {
            if (hand(e.dataTransfer && e.dataTransfer.files)) e.preventDefault();
        });

        // On the document, since the textarea is not always focused when a screenshot is pasted. One
        // listener at a time: a stack of them would hand every paste to detached inputs too.
        if (this._onPaste) document.removeEventListener('paste', this._onPaste);
        this._onPaste = function (e) {
            if (!e.clipboardData) return;
            const files = Array.from(e.clipboardData.files || []);
            if (files.length > 0 && hand(files)) e.preventDefault();
        };
        document.addEventListener('paste', this._onPaste);
    }
};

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
