// Page tools: what the AI may do on a page once the customer has allowed it.
// Only elements marked with data-ai-id can be seen or used. Typed values are never
// read, password fields are never filled, and submit, save and delete buttons are
// never used. The same tools are offered to a browser's own agent by webmcp-bridge.js.
//
//   data-ai-id="save"         the mark: the AI can see this element and use it
//   data-ai-label="Save"      its name, when the visible text is missing or is the user's own
//   data-ai-use="highlight"   the AI may point at it, never use it
//
// <html data-ai-mode="app"> is for an app that changes pages without loading them and
// holds the user's own work. There, the outline has no titles and only headings marked with
// data-ai-heading, links are clicked instead of loaded, text in a field is never replaced,
// only the topmost open dialog can be used, and nothing that leaves the page (a link, or
// data-ai-leaves) is used while there is unsaved text. The app says when text is saved, after
// the save worked: adhdPageTools.saved() for the whole page, or saved(area) for the fields in
// one element or CSS selector, such as a dialog.
(function () {
    'use strict';

    var highlightOnly = 'highlight only: the customer does this themselves';

    function appMode() {
        return document.documentElement.getAttribute('data-ai-mode') === 'app';
    }

    function list(selector) {
        return Array.prototype.slice.call(document.querySelectorAll(selector));
    }

    // Whether dialog b covers dialog a: it is inside a, or in front of it where they overlap
    function covers(b, a) {
        if (a.contains(b) || b.contains(a)) {
            return a.contains(b);
        }
        var ra = a.getBoundingClientRect(), rb = b.getBoundingClientRect();
        var left = Math.max(ra.left, rb.left, 0), right = Math.min(ra.right, rb.right, window.innerWidth);
        var top = Math.max(ra.top, rb.top, 0), bottom = Math.min(ra.bottom, rb.bottom, window.innerHeight);
        if (left >= right || top >= bottom) {
            return false;
        }
        var stack = document.elementsFromPoint((left + right) / 2, (top + bottom) / 2);
        for (var i = 0; i < stack.length; i++) {
            if (b.contains(stack[i])) { return true; }
            if (a.contains(stack[i])) { return false; }
        }
        // The screen does not tell: the later one in the page is in front
        return (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    }

    // Whether a click can reach some part of the dialog, so it is not behind the backdrop of another one
    function reachable(d) {
        var r = d.getBoundingClientRect();
        for (var i = 1; i < 10; i += 2) {
            for (var j = 1; j < 10; j += 2) {
                var top = document.elementFromPoint(r.left + r.width * i / 10, r.top + r.height * j / 10);
                if (top && d.contains(top)) { return true; }
            }
        }
        return false;
    }

    // App mode: the topmost dialog on the screen. What is behind it can't be used.
    function openDialog() {
        if (!appMode()) {
            return null;
        }
        var dialogs = list('[role="dialog"]').filter(function (d) { return d.getClientRects().length > 0; });
        if (dialogs.length < 2) {
            return dialogs[0] || null;
        }
        // A frame that lets clicks through is not found at a point, so for this moment none does
        var solid = document.createElement('style');
        solid.textContent = '[role="dialog"] { pointer-events: auto !important; }';
        document.head.appendChild(solid);
        try {
            var free = dialogs.filter(function (a) {
                return !dialogs.some(function (b) { return b !== a && covers(b, a); });
            });
            return free.filter(reachable).pop() || free.pop() || dialogs.pop();
        } finally {
            solid.remove();
        }
    }

    function marked() {
        var dialog = openDialog();
        return list('[data-ai-id]').filter(function (e) { return !dialog || dialog.contains(e); });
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

    function has(element, name, value) {
        return [element, control(element)].some(function (e) {
            return value === undefined ? e.hasAttribute(name) : e.getAttribute(name) === value;
        });
    }

    function pointOnly(element) {
        return has(element, 'data-ai-use', 'highlight');
    }

    // App mode: fields with text that is not saved yet, typed by the person or filled in here.
    // Only the fact that a field changed is kept, never what it holds.
    var changed = [];
    var filledIn = new WeakMap();   // what page_fill itself wrote, so that it may correct it

    document.addEventListener('input', function (event) {
        var target = event.target;
        if (appMode() && target && target.nodeType === 1 && changed.indexOf(target) < 0) {
            changed.push(target);
        }
    }, true);

    // The app calls this when a save has worked. A click on Save proves nothing: the save can fail.
    // An area that is not there (null, or a selector without a match) changes nothing.
    function saved(area) {
        var element = typeof area === 'string' ? document.querySelector(area) : area;
        if (area === undefined) {
            changed = [];
        } else if (element && element.contains) {
            changed = changed.filter(function (e) { return !element.contains(e); });
        }
    }

    function hasUnsaved() {
        changed = changed.filter(function (e) { return e.isConnected; });   // a closed dialog's fields are gone
        return changed.length > 0;
    }

    function leaveProblem(element) {
        var leaves = control(element).tagName === 'A' || has(element, 'data-ai-leaves');
        return appMode() && leaves && hasUnsaved()
            ? { ok: false, error: 'There is unsaved text. Ask the customer to save it and to open this page themselves.' }
            : null;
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
        list('.ng-highlight').forEach(function (e) { e.classList.remove('ng-highlight'); });
        list('.ng-highlight-note').forEach(function (e) { e.remove(); });
    }

    // The help desk has its own style for highlights, and so may another site. Without one, add it.
    var styled = false;

    function addStyle() {
        if (styled) {
            return;
        }
        styled = true;
        var probe = document.createElement('div');
        probe.className = 'ng-highlight-note';
        document.body.appendChild(probe);
        var known = getComputedStyle(probe).position === 'absolute';
        probe.remove();
        if (!known) {
            var style = document.createElement('style');
            style.textContent =
                '.ng-highlight{outline:3px solid #1F4E8C !important;outline-offset:3px;box-shadow:0 0 0 6px rgba(31,78,140,.25) !important;border-radius:6px}' +
                '.ng-highlight-note{position:absolute;z-index:2147483646;background:#1F4E8C;color:#fff;padding:6px 12px;border-radius:6px;font:600 14px sans-serif;max-width:280px}';
            document.head.appendChild(style);
        }
    }

    var tools = {
        // Headings and marked controls. Never typed values.
        page_outline: function () {
            var app = appMode();
            return {
                ok: true,
                // App mode: titles and the rest of the address may be the user's own text
                title: app ? undefined : document.title,
                page: app ? '/' + location.pathname.split('/')[1] : location.pathname,
                headings: list(app ? '[data-ai-heading]' : 'h1, h2, h3, h4').map(function (h) {
                    return h.textContent.replace(/\s+/g, ' ').trim().substring(0, 120);
                }).filter(function (t) { return t.length > 0; }).slice(0, 40),
                controls: marked().map(function (e) {
                    var item = { id: e.getAttribute('data-ai-id'), kind: kind(e), label: label(e) };
                    var c = control(e);
                    // Say so when a control can be pointed at but not used
                    if (pointOnly(e) || (item.kind === 'field' && !canFill(c)) || (item.kind === 'button' && !canClick(c))) {
                        item.use = highlightOnly;
                    } else if (app && item.kind === 'field' && c.value !== '') {
                        item.filled = true;   // that there is text, never which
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
            addStyle();
            if (element.getClientRects().length === 0) {
                element = control(element);   // a wrapper without a box of its own (display: contents)
            }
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
            var element = find(args.id);
            var c = control(element);
            if (!c || !(c.tagName === 'INPUT' || c.tagName === 'TEXTAREA')) {
                return { ok: false, error: 'There is no marked field with that id on this page.' };
            }
            if (pointOnly(element) || !canFill(c)) {
                return { ok: false, error: 'That field cannot be filled in for the customer.' };
            }
            var text = String(args.value == null ? '' : args.value);
            // The browser holds only a person to the maximum length, not a script
            if (c.maxLength >= 0 && text.length > c.maxLength) {
                return { ok: false, error: 'That is too long. This field takes at most ' + c.maxLength + ' characters.' };
            }
            text = text.substring(0, 4000);
            if (appMode() && c.value !== '' && c.value !== filledIn.get(c)) {
                return { ok: false, error: 'This field already has text. Ask the customer to change it.' };
            }
            c.focus();
            var proto = c.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
            Object.getOwnPropertyDescriptor(proto, 'value').set.call(c, text);
            filledIn.set(c, c.value);
            c.dispatchEvent(new Event('input', { bubbles: true }));
            c.dispatchEvent(new Event('change', { bubbles: true }));
            return { ok: true };
        },

        // Marked buttons only. Never one that submits, or that is marked highlight only.
        page_click: function (args) {
            var element = find(args.id);
            var c = control(element);
            if (!c || !(c.tagName === 'BUTTON' || c.tagName === 'A' || c.getAttribute('role') === 'button' || c.getAttribute('role') === 'menuitem' || c.tagName === 'LI')) {
                return { ok: false, error: 'There is no marked button with that id on this page.' };
            }
            if (pointOnly(element) || !canClick(c)) {
                return { ok: false, error: 'That button cannot be clicked for the customer.' };
            }
            var problem = leaveProblem(element);
            if (problem) {
                return problem;
            }
            c.click();
            return { ok: true };
        },

        // On another listed site: a marked link to the same site. (On the help desk the server handles navigation.)
        page_navigate: function (args) {
            var element = find(args.page);
            var c = control(element);
            if (!c || c.tagName !== 'A' || !c.href) {
                return { ok: false, error: 'There is no marked link with that id on this page.' };
            }
            if (pointOnly(element)) {
                return { ok: false, error: 'That link cannot be opened for the customer.' };
            }
            var target = new URL(c.href, location.href);
            if (target.origin !== location.origin) {
                return { ok: false, error: 'That link leaves this site.' };
            }
            var problem = leaveProblem(element);
            if (problem) {
                return problem;
            }
            if (appMode()) {
                c.click();   // the app changes the page itself, without loading again
                return { ok: true };
            }
            setTimeout(function () { location.assign(target.href); }, 50);
            return { ok: true };
        }
    };

    window.adhdPageTools = {
        names: Object.keys(tools),
        clear: clear,
        saved: saved,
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
