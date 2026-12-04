// Downloads that can fail (PDFs are made on the server, and the server may not be able to): fetch first,
// save only what came back OK, and otherwise say why in a toast, so a failure never lands on disk as a
// ".pdf" that is really an error message. The link keeps its href and download attribute, so without
// this script it still downloads the plain way.
(function () {
    'use strict';

    function toast(text) {
        const el = document.createElement('div');
        el.className = 'term-toast';
        el.setAttribute('role', 'alert');
        el.textContent = text;
        document.body.appendChild(el);
        setTimeout(() => el.remove(), 7000);
    }

    async function fetchAndSave(link) {
        const name = link.getAttribute('download') || 'the file';
        link.setAttribute('aria-busy', 'true');
        try {
            const response = await fetch(link.href, { credentials: 'same-origin' });
            if (!response.ok) {
                let why = `the server answered ${response.status}`;
                try {
                    const problem = await response.json();
                    why = problem.title || problem.detail || why;
                } catch { /* not a problem document */ }
                toast(`Couldn't save ${name}: ${why}`);
                return;
            }
            const url = URL.createObjectURL(await response.blob());
            const a = document.createElement('a');
            a.href = url;
            a.download = link.getAttribute('download') || '';
            document.body.appendChild(a);
            a.click();
            a.remove();
            setTimeout(() => URL.revokeObjectURL(url), 10000);
        } catch {
            toast(`Couldn't save ${name}: the server could not be reached.`);
        } finally {
            link.removeAttribute('aria-busy');
        }
    }

    document.addEventListener('click', (event) => {
        const target = event.target instanceof Element ? event.target : null;
        if (!target) return;
        const saveLink = target.closest('a[data-fetch-save]');
        if (saveLink) {
            event.preventDefault();
            fetchAndSave(saveLink);
        }
        // A chosen menu action (a link or button) closes its menu; pickers inside one (the AI models'
        // dropdowns) and the Live Layout panel list stay open so several toggles or steps can be made at once.
        const action = target.closest('a, button');
        const menu = action ? action.closest('.export-menu-items') : null;
        if (menu && !menu.classList.contains('panels-menu-items')) {
            const details = menu.closest('details');
            if (details) details.open = false;
        }
    });

    window.powatchFiles = {
        save(event, link) {
            event.preventDefault();
            fetchAndSave(link);
            return false;
        }
    };
})();
