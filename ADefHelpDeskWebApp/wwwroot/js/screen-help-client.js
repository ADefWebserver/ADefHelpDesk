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
    var marker = '#adhd-help=';
    var stopped = false;
    var bar = null;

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
            '.ng-highlight{outline:3px solid #ff9800 !important;outline-offset:3px;box-shadow:0 0 0 6px rgba(255,152,0,.3) !important}' +
            '.ng-highlight-note{position:absolute;z-index:2147483646;background:#ff9800;color:#000;padding:4px 10px;border-radius:6px;font:13px sans-serif;max-width:280px}';
        document.head.appendChild(style);
    }

    function read() {
        try { return JSON.parse(sessionStorage.getItem(storageKey) || 'null'); } catch (error) { return null; }
    }

    function forget() {
        try { sessionStorage.removeItem(storageKey); } catch (error) { /* nothing */ }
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
        bar.style.cssText = 'position:fixed;left:0;right:0;top:0;z-index:2147483647;background:#1b6ec2;color:#fff;font:14px sans-serif;padding:8px 14px;display:flex;justify-content:space-between;align-items:center';
        var text = document.createElement('span');
        text.textContent = (session.aiName || 'The assistant') + ' is helping you on this page';
        var stop = document.createElement('button');
        stop.type = 'button';
        stop.textContent = 'Stop';
        stop.style.cssText = 'background:#fff;color:#1b6ec2;border:0;border-radius:4px;padding:4px 14px;cursor:pointer;font:14px sans-serif';
        stop.addEventListener('click', function () { end(session, true); });
        bar.appendChild(text);
        bar.appendChild(stop);
        document.body.appendChild(bar);
    }

    function end(session, tellHelpDesk) {
        stopped = true;
        forget();
        if (bar) { bar.remove(); bar = null; }
        if (window.adhdPageTools) { window.adhdPageTools.clear(); }
        if (tellHelpDesk && session) {
            call('stop', session, { method: 'POST' }).catch(function () { /* nothing */ });
        }
    }

    var seen = {};

    function loop(session) {
        if (stopped) {
            return;
        }
        if (new Date(session.untilUtc).getTime() <= Date.now()) {
            end(session, false);
            return;
        }

        call('next', session, { method: 'GET' }).then(function (response) {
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
            if (stopped) {
                return;
            }
            if (!command || seen[command.commandId]) {
                setTimeout(function () { loop(session); }, command ? 500 : 50);
                return;
            }
            seen[command.commandId] = true;
            var result = window.adhdPageTools.run(command.tool, command.arguments || {});
            return call('result', session, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ commandId: command.commandId, result: result })
            }).then(function () { loop(session); });
        }).catch(function () {
            // The help desk could not be reached: try again in a while
            setTimeout(function () { loop(session); }, 5000);
        });
    }

    function start(session) {
        loadPageTools(function () {
            showBar(session);
            loop(session);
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

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', begin);
    } else {
        begin();
    }
})();
