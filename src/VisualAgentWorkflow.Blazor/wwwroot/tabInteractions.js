let installed = false;
export function install() {
    if (installed) return;
    installed = true;
    document.addEventListener('mousedown', event => {
        if (event.button === 1 && event.target.closest('[data-vaw-closable-tab]')) event.preventDefault();
    });
}
// Native modal dialogs. The close event (Escape) is non-bubbling and never reaches Blazor's @onclose/@oncancel, so every dialog is shown
// through ModalDialogBridge, which subscribes to close here and calls back into the owner. closeModalDialog is the owner's own close and does not call back.
const closeSubscriptions = new WeakMap();
function unsubscribe(dialog) {
    const subscription = closeSubscriptions.get(dialog);
    if (subscription) dialog.removeEventListener('close', subscription);
    closeSubscriptions.delete(dialog);
}
function returnFocus(opener) {
    // The browser already restores focus to the previously focused element; this covers an opener that was re-rendered meanwhile.
    queueMicrotask(() => {
        const active = document.activeElement;
        if (opener?.isConnected && (!active || active === document.body)) opener.focus({ preventScroll: true });
    });
}
export function showModalDialogNotifyClose(dialog, reference) {
    unsubscribe(dialog);
    const opener = document.activeElement;
    const onClose = () => {
        unsubscribe(dialog);
        returnFocus(opener);
        reference.invokeMethodAsync('NotifyClosed').catch(() => { });
    };
    closeSubscriptions.set(dialog, onClose);
    dialog.addEventListener('close', onClose);
    if (!dialog.open) dialog.showModal();
    dialog.vawOpener = opener;
}
export function closeModalDialog(dialog) {
    unsubscribe(dialog);
    const opener = dialog.vawOpener;
    if (dialog.open) dialog.close();
    returnFocus(opener);
}

// Returns keyboard focus to a graph node's handle by data attribute; the canvas re-renders after an edit, so an element reference would be stale.
export function focusNode(nodeId) {
    document.querySelector(`[data-drag-node="${CSS.escape(nodeId)}"]`)?.focus({ preventScroll: true });
    return true;
}

// Returns keyboard focus to one pin of a node after the Connect pin dialog closes; the roving tab stop follows through the canvas's focusin handler.
export function focusPin(nodeId, portId, direction) {
    const match = [...document.querySelectorAll('[data-pin-item]')].find(pin =>
        pin.dataset.pinNode === nodeId && pin.dataset.pinPort === portId && pin.dataset.pinDirection === direction);
    match?.focus({ preventScroll: true });
    return true;
}

// Restores keyboard focus to a Studio inspector control after a keyed list edit re-created or moved it.
export function focusShapeControl(key) {
    [...document.querySelectorAll(`[data-shape-control="${CSS.escape(key)}"]`)].find(element => !element.disabled)?.focus({ preventScroll: true });
    return true;
}

// After a whole-shape insert, focus lands on the first field's display name in the editor that shares the key prefix.
export function focusFirstShapeField(prefix) {
    const start = `${prefix}field:`;
    [...document.querySelectorAll('[data-shape-edit]')].find(element => !element.disabled && element.getAttribute('data-shape-edit').startsWith(start))?.focus({ preventScroll: false });
    return true;
}

// A field editor (select, checkbox or text box) is recreated after a refused edit so it shows the stored value; these two calls keep keyboard focus on it.
export function shapeEditHasFocus(key) {
    return document.activeElement?.getAttribute?.('data-shape-edit') === key;
}

export function focusShapeEdit(key) {
    [...document.querySelectorAll(`[data-shape-edit="${CSS.escape(key)}"]`)].find(element => !element.disabled)?.focus({ preventScroll: true });
    return true;
}

// After a rejected edit the inspector controls are recreated so they show the stored value; these two calls keep keyboard focus on the same control.
export function activeAriaLabel() {
    return document.activeElement?.getAttribute?.('aria-label') ?? null;
}

export function focusByAriaLabel(label) {
    document.querySelector(`.vaw-properties [aria-label="${CSS.escape(label)}"]`)?.focus({ preventScroll: true });
    return true;
}
