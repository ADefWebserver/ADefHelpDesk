// ADefHelpDesk screen help for another website.
//
// The site's owner adds one line to their pages and marks the controls the assistant
// may use with data-ai-id:
//
//   <script src="https://<help-desk>/js/screen-help-client.js" defer></script>
//
// Nothing happens until a customer, in the help desk chat, allows help on this site and
// opens it with the link the chat shows. That link carries a single-use code after the #
// (browsers do not send that part to servers). This script removes it from the address
// bar, exchanges it for a token that only reaches this session's own commands, and keeps
// the token in this tab's sessionStorage. It never reads typed values or passwords.
(function () {
    'use strict';

    var script = document.currentScript;
    if (!script || !script.src) {
        return;
    }

    var helpDesk = new URL(script.src).origin;
    var storageKey = 'adhd-screen-help';
    var resultKey = 'adhd-screen-help-result';
    var marker = '#adhd-help=';
    var stopped = false;
    var bar = null;
    var pushed = null;

    function loadPageTools(done) {
        if (window.adhdPageTools) {
            done();
            return;
        }
        // The page tools come from the same help desk
        var tools = document.createElement('script');
        tools.src = helpDesk + '/js/page-tools.js';
        tools.onload = done;
        document.head.appendChild(tools);

        var style = document.createElement('style');
        style.textContent =
            '.ng-highlight{outline:3px solid #1F4E8C !important;outline-offset:3px;box-shadow:0 0 0 6px rgba(31,78,140,.25) !important;border-radius:6px}' +
            '.ng-highlight-note{position:absolute;z-index:2147483646;background:#1F4E8C;color:#fff;padding:6px 12px;border-radius:6px;font:600 14px sans-serif;max-width:280px}';
        document.head.appendChild(style);
    }

    function read() {
        try { return JSON.parse(sessionStorage.getItem(storageKey) || 'null'); } catch (error) { return null; }
    }

    function forget() {
        try { sessionStorage.removeItem(storageKey); } catch (error) { /* nothing */ }
        keepResult(null);
    }

    // The result of a command stays here until the help desk has it. A command is run once: when
    // the upload fails, or the command moved the customer to another page of this site before the
    // upload was done, the same result is sent again.
    var unsent = null;

    function keepResult(item) {
        unsent = item;
        try {
            if (item) {
                sessionStorage.setItem(resultKey, JSON.stringify(item));
            } else {
                sessionStorage.removeItem(resultKey);
            }
        } catch (error) { /* it is still in memory */ }
    }

    function keptResult(commandId) {
        if (!unsent) {
            try { unsent = JSON.parse(sessionStorage.getItem(resultKey) || 'null'); } catch (error) { unsent = null; }
        }
        return unsent && unsent.commandId === commandId ? unsent : null;
    }

    function call(path, session, options) {
        options = options || {};
        options.headers = Object.assign({ 'Authorization': 'Bearer ' + session.token }, options.headers || {});
        options.credentials = 'omit';   // never cookies
        options.mode = 'cors';
        return fetch(helpDesk + '/screen-help/' + path, options);
    }

    function showBar(session) {
        if (bar) {
            return;
        }
        bar = document.createElement('div');
        bar.setAttribute('role', 'status');
        bar.style.cssText = 'position:fixed;left:0;right:0;top:0;z-index:2147483647;box-sizing:border-box;min-height:44px;background:#1F4E8C;color:#fff;font:600 14px sans-serif;padding:6px 14px;display:flex;justify-content:space-between;align-items:center';
        // Make room, so the bar does not cover the top of the page
        pushed = document.body.style.marginTop;
        document.body.style.marginTop = ((parseFloat(getComputedStyle(document.body).marginTop) || 0) + 44) + 'px';
        var text = document.createElement('span');
        text.textContent = (session.aiName || 'The assistant') + ' is helping you on this page';
        var stop = document.createElement('button');
        stop.type = 'button';
        stop.textContent = 'Stop';
        stop.style.cssText = 'background:#fff;color:#1F4E8C;border:0;border-radius:6px;min-height:32px;padding:4px 14px;cursor:pointer;font:600 14px sans-serif';
        stop.addEventListener('click', function () { end(session, true); });
        bar.appendChild(text);
        bar.appendChild(stop);
        document.body.appendChild(bar);
    }

    function end(session, tellHelpDesk) {
        stopped = true;
        forget();
        if (bar) {
            bar.remove();
            bar = null;
            document.body.style.marginTop = pushed || '';
        }
        if (window.adhdPageTools) { window.adhdPageTools.clear(); }
        if (tellHelpDesk && session) {
            call('stop', session, { method: 'POST' }).catch(function () { /* nothing */ });
        }
    }

    var seen = {};
    var generation = 0;   // a newer session replaces an older one in the same page

    function loop(session, mine) {
        if (stopped || mine !== generation) {
            return;
        }
        if (new Date(session.untilUtc).getTime() <= Date.now()) {
            end(session, false);
            return;
        }

        call('next', session, { method: 'GET' }).then(function (response) {
            if (mine !== generation) {
                return null;
            }
            if (response.status === 403) {
                // Ended, expired, or this site is no longer listed
                end(session, false);
                return null;
            }
            if (response.status === 204) {
                return null;
            }
            return response.json();
        }).then(function (command) {
            if (stopped || mine !== generation) {
                return;
            }
            if (!command || seen[command.commandId]) {
                setTimeout(function () { loop(session, mine); }, command ? 500 : 50);
                return;
            }
            var item = keptResult(command.commandId);
            if (!item) {
                item = { commandId: command.commandId, result: window.adhdPageTools.run(command.tool, command.arguments || {}) };
                keepResult(item);
            }
            return call('result', session, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(item)
            }).then(function (response) {
                if (stopped || mine !== generation) {
                    return;
                }
                if (response.status === 403) {
                    end(session, false);
                    return;
                }
                if (response.ok) {
                    seen[command.commandId] = true;
                    keepResult(null);
                    loop(session, mine);
                    return;
                }
                if (response.status >= 400 && response.status < 500 && !item.refused) {
                    // The help desk will never take this answer: tell it so, instead of asking forever
                    keepResult({ commandId: command.commandId, refused: true, result: { ok: false, error: 'The page\'s answer could not be sent.' } });
                }
                setTimeout(function () { loop(session, mine); }, 2000);
            }, function () {
                // The upload did not arrive. The command is asked for again, and its kept result sent.
                setTimeout(function () { loop(session, mine); }, 2000);
            });
        }).catch(function () {
            // The help desk could not be reached: try again in a while
            setTimeout(function () { loop(session, mine); }, 5000);
        });
    }

    function start(session) {
        var mine = ++generation;
        loadPageTools(function () {
            showBar(session);
            loop(session, mine);
        });
    }

    function begin() {
        var hash = location.hash || '';
        var at = hash.indexOf(marker);

        if (at >= 0) {
            var code = decodeURIComponent(hash.substring(at + marker.length));
            // Take the code out of the address bar at once
            history.replaceState(null, document.title, location.pathname + location.search + hash.substring(0, at));

            fetch(helpDesk + '/screen-help/connect', {
                method: 'POST',
                mode: 'cors',
                credentials: 'omit',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ code: code })
            }).then(function (response) {
                // Wrong site, or a used or expired code: nothing happens
                return response.ok ? response.json() : null;
            }).then(function (session) {
                if (session && session.token) {
                    try { sessionStorage.setItem(storageKey, JSON.stringify(session)); } catch (error) { /* nothing */ }
                    start(session);
                }
            }).catch(function () { /* nothing happens */ });
            return;
        }

        // Another page of the same site in the same tab: carry on
        var existing = read();
        if (existing && existing.token) {
            start(existing);
        }
    }

    // The page was already open when the customer followed the link: only the part after
    // the # changed, so the page did not load again
    window.addEventListener('hashchange', function () {
        if ((location.hash || '').indexOf(marker) >= 0) {
            stopped = false;
            begin();
        }
    });

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', begin);
    } else {
        begin();
    }
})();
