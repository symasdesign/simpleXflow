// Keep the picker in the original click gesture. The browser chooses the local path.
window.simpleXflowFiles = {
    reload() { window.location.reload(); },
    positionModelMenu(menu) {
        if (!menu.matches(':popover-open')) return;
        const place = () => {
            const trigger = menu.previousElementSibling.getBoundingClientRect();
            const below = trigger.bottom + 4;
            const top = below + menu.offsetHeight <= window.innerHeight - 8 ? below : trigger.top - menu.offsetHeight - 4;
            menu.style.top = Math.max(8, top) + 'px';
            menu.style.left = Math.max(8, Math.min(trigger.right, window.innerWidth - 8) - menu.offsetWidth) + 'px';
        };
        place();
        const events = new AbortController();
        document.addEventListener('scroll', place, { capture: true, passive: true, signal: events.signal });
        window.addEventListener('resize', place, { signal: events.signal });
        menu.addEventListener('beforetoggle', () => events.abort(), { once: true });
    },
    openModelDialog(dialog) {
        dialog.oncancel = event => {
            event.preventDefault();
            dialog.querySelector('button[type="button"]').click();
        };
        dialog.showModal();
        dialog.querySelector('input')?.select();
    },
    async copyModelLink(button) {
        const url = button.closest('.model-file-row').querySelector('.model-open').href;
        try {
            await navigator.clipboard.writeText(url);
        } catch {
            window.prompt('Copy the model link', url);
            return;
        }
        announce('Model link copied.');
    },
    async saveModel(button) {
        const name = button.dataset.modelName || 'Model';
        const suggestedName = name.replace(/[<>:"/\\|?*\x00-\x1f]/g, '_') + '.sxf';
        button.closest('[popover]')?.hidePopover();
        button.disabled = true;
        let handle;
        try {
            if (window.showSaveFilePicker) {
                handle = await window.showSaveFilePicker({
                    suggestedName,
                    types: [{ description: 'simpleXflow model (architecture and logic)', accept: { 'application/json': ['.sxf'] } }]
                });
            }
            const model = button.dataset.exportUrl
                ? await readSavedModel(button.dataset.exportUrl)
                : { name, bpmnXml: await window.simpleXflowEditor.getXml(), logicXml: await window.simpleXflowEditor.getLogic() };
            if (!model.bpmnXml) throw new Error('The editor is still loading. Try again in a moment.');
            const file = new Blob([JSON.stringify({ format: 'simpleXflow', version: 1, ...model }, null, 2)], { type: 'application/json' });
            if (handle) {
                const stream = await handle.createWritable();
                await stream.write(file);
                await stream.close();
                announce('Model saved locally.');
            } else {
                const url = URL.createObjectURL(file);
                const link = document.createElement('a');
                link.href = url;
                link.download = suggestedName;
                document.body.appendChild(link);
                link.click();
                link.remove();
                setTimeout(() => URL.revokeObjectURL(url), 60000);
                announce('Download started. Your browser controls the destination folder; enable “Ask where to save” to choose a path.');
            }
        } catch (error) {
            if (error.name !== 'AbortError') announce(`Local save failed: ${error.message}`);
        } finally { button.disabled = false; }
    }
};

async function readSavedModel(url) {
    const response = await fetch(url);
    if (!response.ok || !response.headers.get('Content-Type')?.includes('application/json')) {
        throw new Error('The saved model is unavailable. Refresh the list and try again.');
    }
    return response.json();
}

function announce(message) {
    document.getElementById('local-save-status')?.remove();
    const status = document.createElement('div');
    status.id = 'local-save-status';
    status.className = 'local-save-status';
    status.setAttribute('role', 'status');
    status.textContent = message;
    document.body.appendChild(status);
}
