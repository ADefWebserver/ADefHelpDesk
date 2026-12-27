// Page tools: what the AI may do on a page once the customer has allowed it.
// Only elements marked with data-ai-id can be seen or used. Typed values are never
// read, password fields are never filled, and submit, save and delete buttons are
// never marked. The same tools are offered to a browser's own agent by webmcp-bridge.js.
(function () {
    'use strict';

    function marked() {
        return Array.prototype.slice.call(document.querySelectorAll('[data-ai-id]'));
    }

    function find(id) {
        var all = marked();
        for (var i = 0; i < all.length; i++) {
            if (all[i].getAttribute('data-ai-id') === String(id)) {
                return all[i];
            }
        }
        return null;
    }

    // The mark may sit on a wrapper (component libraries wrap their inputs)
    function control(element) {
        if (!element) {
            return null;
        }
        if (/^(INPUT|TEXTAREA|SELECT|BUTTON|A)$/.test(element.tagName)) {
            return element;
        }
        return element.querySelector('input, textarea, select, button, a') || element;
    }

    function kind(element) {
        var c = control(element);
        if (c.tagName === 'A') { return 'link'; }
        if (c.tagName === 'BUTTON') { return 'button'; }
        if (c.tagName === 'SELECT') { return 'list'; }
        if (c.tagName === 'INPUT' || c.tagName === 'TEXTAREA') { return 'field'; }
        return 'area';
    }

    function label(element) {
        var c = control(element);
        var text = element.getAttribute('data-ai-label') || c.getAttribute('aria-label') || c.getAttribute('title') || c.getAttribute('placeholder') || '';
        if (!text && c.id) {
            var forLabel = document.querySelector('label[for="' + c.id.replace(/"/g, '') + '"]');
            if (forLabel) { text = forLabel.textContent; }
        }
        // Buttons and links may show their own text. A field's content is never read.
        if (!text && (c.tagName === 'BUTTON' || c.tagName === 'A')) {
            text = c.textContent;
        }
        return (text || '').replace(/\s+/g, ' ').trim().substring(0, 120);
    }

    // Password, hidden, file, read-only and disabled fields are never filled in
    function canFill(c) {
        if (!c || !(c.tagName === 'INPUT' || c.tagName === 'TEXTAREA')) {
            return false;
        }
        var type = (c.getAttribute('type') || 'text').toLowerCase();
        return !(type === 'password' || type === 'hidden' || type === 'file' || c.readOnly || c.disabled);
    }

    // Buttons that submit or reset a form are never clicked. A button inside a form
    // submits it unless it says otherwise, so the type the browser reports is checked too.
    function canClick(c) {
        if (!c || c.disabled) {
            return false;
        }
        var written = (c.getAttribute('type') || '').toLowerCase();
        if (written === 'submit' || written === 'reset' || written === 'image') {
            return false;
        }
        var actual = (c.tagName === 'BUTTON' || c.tagName === 'INPUT') ? String(c.type || '').toLowerCase() : '';
        return !((actual === 'submit' || actual === 'reset' || actual === 'image') && c.form);
    }

    function clear() {
        Array.prototype.slice.call(document.querySelectorAll('.ng-highlight')).forEach(function (e) { e.classList.remove('ng-highlight'); });
        Array.prototype.slice.call(document.querySelectorAll('.ng-highlight-note')).forEach(function (e) { e.remove(); });
    }

    var tools = {
        // Headings and marked controls. Never typed values.
        page_outline: function () {
            return {
                ok: true,
                title: document.title,
                page: location.pathname,
                headings: Array.prototype.slice.call(document.querySelectorAll('h1, h2, h3, h4')).map(function (h) {
                    return h.textContent.replace(/\s+/g, ' ').trim().substring(0, 120);
                }).filter(function (t) { return t.length > 0; }).slice(0, 40),
                controls: marked().map(function (e) {
                    var item = { id: e.getAttribute('data-ai-id'), kind: kind(e), label: label(e) };
                    var c = control(e);
                    // Say so when a control can be pointed at but not used
                    if ((item.kind === 'field' && !canFill(c)) || (item.kind === 'button' && !canClick(c))) {
                        item.use = 'highlight only: the customer does this themselves';
                    }
                    return item;
                }).slice(0, 80)
            };
        },

        // Visual only
        page_highlight: function (args) {
            var element = find(args.id);
            if (!element) {
                return { ok: false, error: 'There is no marked control with that id on this page.' };
            }
            clear();
            element.classList.add('ng-highlight');
            element.scrollIntoView({ block: 'center', behavior: 'smooth' });

            if (args.message) {
                var note = document.createElement('div');
                note.className = 'ng-highlight-note';
                note.textContent = String(args.message).substring(0, 200);   // text only, never HTML
                var box = element.getBoundingClientRect();
                note.style.top = (window.scrollY + box.bottom + 8) + 'px';
                note.style.left = Math.max(8, window.scrollX + box.left) + 'px';
                document.body.appendChild(note);
            }
            return { ok: true };
        },

        // Marked fields only, never passwords
        page_fill: function (args) {
            var c = control(find(args.id));
            if (!c || !(c.tagName === 'INPUT' || c.tagName === 'TEXTAREA')) {
                return { ok: false, error: 'There is no marked field with that id on this page.' };
            }
            if (!canFill(c)) {
                return { ok: false, error: 'That field cannot be filled in for the customer.' };
            }
            c.focus();
            var proto = c.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
            Object.getOwnPropertyDescriptor(proto, 'value').set.call(c, String(args.value == null ? '' : args.value).substring(0, 4000));
            c.dispatchEvent(new Event('input', { bubbles: true }));
            c.dispatchEvent(new Event('change', { bubbles: true }));
            return { ok: true };
        },

        // Marked buttons only. Submit, delete and save buttons are never marked.
        page_click: function (args) {
            var c = control(find(args.id));
            if (!c || !(c.tagName === 'BUTTON' || c.tagName === 'A' || c.getAttribute('role') === 'button' || c.getAttribute('role') === 'menuitem' || c.tagName === 'LI')) {
                return { ok: false, error: 'There is no marked button with that id on this page.' };
            }
            if (!canClick(c)) {
                return { ok: false, error: 'That button cannot be clicked for the customer.' };
            }
            c.click();
            return { ok: true };
        },

        // On another listed site: a marked link to the same site. (On the help desk the server handles navigation.)
        page_navigate: function (args) {
            var c = control(find(args.page));
            if (!c || c.tagName !== 'A' || !c.href) {
                return { ok: false, error: 'There is no marked link with that id on this page.' };
            }
            var target = new URL(c.href, location.href);
            if (target.origin !== location.origin) {
                return { ok: false, error: 'That link leaves this site.' };
            }
            setTimeout(function () { location.assign(target.href); }, 50);
            return { ok: true };
        }
    };

    window.adhdPageTools = {
        names: Object.keys(tools),
        clear: clear,
        run: function (tool, args) {
            try {
                if (!tools.hasOwnProperty(tool)) {
                    return { ok: false, error: 'Unknown page tool.' };
                }
                return tools[tool](args || {});
            } catch (error) {
                return { ok: false, error: 'The page tool failed.' };
            }
        },
        // For .NET interop: JSON in, JSON out
        runJson: function (tool, argsJson) {
            var args = {};
            try { args = JSON.parse(argsJson || '{}'); } catch (error) { args = {}; }
            return JSON.stringify(window.adhdPageTools.run(tool, args));
        }
    };
})();
