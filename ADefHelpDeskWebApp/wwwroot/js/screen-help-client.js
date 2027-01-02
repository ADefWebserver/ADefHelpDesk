// ADefHelpDesk screen help for another website.
//
// The site's owner adds one line to their pages and marks the controls the assistant
// may use with data-ai-id:
//
//   <script src="https://<help-desk>/js/screen-help-client.js" defer></script>
//
// A site that may not load scripts from elsewhere serves its own copy of this file, with
// page-tools.js beside it, and names the help desk:
//
//   <script src="/js/screen-help-client.js" data-help-desk="https://<help-desk>" defer></script>
//
// Nothing happens until a customer, in the help desk chat, allows help on this site and
// opens it with the link the chat shows. That link carries a single-use code after the #
// (browsers do not send that part to servers). This script removes it from the address
// bar and ASKS ON THE PAGE before it uses the code: anyone can send such a link, and the
// chat behind it would see and use this page. After Allow it exchanges the code for a token
// that only reaches this session's own commands, and keeps the token in this tab's
// sessionStorage. It never reads typed values or passwords.
(function () {
    'use strict';

    var script = document.currentScript;
    if (!script || !script.src || window.adhdScreenHelp) {
        return;
    }

    var named = script.getAttribute('data-help-desk');
    var helpDesk = named === null ? new URL(script.src).origin : helpDeskFrom(named);
    if (!helpDesk) {
        console.warn('Screen help is off: data-help-desk is not an https address.');
        return;
    }

    // https, or http on this computer for development
    function helpDeskFrom(address) {
        try {
            var url = new URL(address);
            var local = /^(localhost|127\.0\.0\.1|\[::1\])$/.test(url.hostname);
            return url.protocol === 'https:' || (url.protocol === 'http:' && local) ? url.origin : null;
        } catch (error) {
            return null;
        }
    }

    // The page tools come from the help desk, or from beside a site's own copy of this file
    var pageToolsAddress = named === null ? helpDesk + '/js/page-tools.js' : new URL('page-tools.js', script.src).href;
    var storageKey = 'adhd-screen-help';
    var resultKey = 'adhd-screen-help-result';
    var marker = '#adhd-help=';
    var stopped = false;
    var current = null;   // the running session
    var bar = null;
    var pushed = null;
    var question = null;
    var focusBefore = null;
    var attempt = 0;      // the newest connect(); an older one that answers late is dropped

    // The chat opens its link in a tab. A frame of the same site shares this tab's sessionStorage,
    // but help belongs to the page the person sees, and in a frame a click on Allow could be stolen.
    var framed = window.top !== window.self;

    function loadPageTools(done, failed) {
        if (window.adhdPageTools) {
            done();
            return;
        }
        var tools = document.createElement('script');
        tools.src = pageToolsAddress;
        tools.onload = done;
        tools.onerror = failed;
        document.head.appendChild(tools);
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

    var buttonStyle = 'background:#fff;color:#1F4E8C;border:0;border-radius:6px;min-height:32px;padding:4px 14px;cursor:pointer;font:600 14px sans-serif;flex:none';

    function button(text, click) {
        var b = document.createElement('button');
        b.type = 'button';
        b.textContent = text;
        b.style.cssText = buttonStyle;
        b.addEventListener('click', click);
        return b;
    }

    function hideBar() {
        if (bar) {
            bar.remove();
            bar = null;
            document.body.style.marginTop = pushed || '';
        }
    }

    function showBar(session) {
        hideBar();   // an older session's Stop button would stop the wrong one
        bar = document.createElement('div');
        bar.setAttribute('role', 'status');
        bar.style.cssText = 'position:fixed;left:0;right:0;top:0;z-index:2147483647;box-sizing:border-box;min-height:44px;background:#1F4E8C;color:#fff;font:600 14px sans-serif;padding:6px 14px;display:flex;justify-content:space-between;align-items:center';
        // Make room, so the bar does not cover the top of the page
        pushed = document.body.style.marginTop;
        document.body.style.marginTop = ((parseFloat(getComputedStyle(document.body).marginTop) || 0) + 44) + 'px';
        var text = document.createElement('span');
        text.textContent = (session.aiName || 'The assistant') + ' is helping you on this page';
        bar.appendChild(text);
        bar.appendChild(button('Stop', function () {
            attempt++;   // also drops a connect() that has not answered yet
            end(session, true);
        }));
        document.body.appendChild(bar);
    }

    // A box over the page with a text and buttons. Its controls have no data-ai-id, so the
    // assistant can neither see nor press them.
    function showQuestion(role, words, buttons) {
        hideQuestion();
        focusBefore = document.activeElement;
        question = document.createElement('div');
        question.setAttribute('role', role);
        question.setAttribute('aria-label', 'Screen help');
        question.setAttribute('aria-describedby', 'adhd-help-question');
        question.tabIndex = -1;
        question.addEventListener('keydown', function (event) {
            if (event.key === 'Escape') {
                event.preventDefault();
                event.stopPropagation();   // Escape must not also close something on the page
                buttons[buttons.length - 1].click();   // the last button: No or Close
            }
        });
        question.style.cssText = 'position:fixed;left:50%;top:60px;transform:translateX(-50%);z-index:2147483647;box-sizing:border-box;width:min(460px,calc(100vw - 24px));background:#fff;color:#191919;border:3px solid #1F4E8C;border-radius:8px;box-shadow:0 8px 30px rgba(0,0,0,.35);font:400 16px/1.45 sans-serif;padding:16px 18px';
        var text = document.createElement('p');
        text.id = 'adhd-help-question';
        text.style.cssText = 'margin:0 0 14px';
        text.textContent = words;
        var row = document.createElement('div');
        row.style.cssText = 'display:flex;gap:10px';
        buttons.forEach(function (b) {
            b.style.border = '2px solid #1F4E8C';
            row.appendChild(b);
        });
        question.appendChild(text);
        question.appendChild(row);
        document.body.appendChild(question);
        // On the box, not on Allow: a key pressed by accident must not allow anything
        question.focus({ preventScroll: true });
    }

    function hideQuestion() {
        if (question) {
            var back = question.contains(document.activeElement) ? focusBefore : null;
            question.remove();
            question = null;
            focusBefore = null;
            if (back && back.isConnected && back.focus) {
                back.focus({ preventScroll: true });
            }
        }
    }

    // A link came in. It may be someone else's, so nothing is sent before the person allows it.
    function ask(code) {
        showQuestion('alertdialog',
            'The help desk assistant (' + new URL(helpDesk).host + ') wants to see and use this page for up to 30 minutes. Allow this only if you just asked for it in the help desk.',
            [
                button('Allow', function () {
                    hideQuestion();
                    var started = connect(code);
                    var mine = attempt;
                    started.then(function (ok) {
                        // Not when Stop or a newer link came first, or a newer link is being asked about
                        if (!ok && mine === attempt && !question) {
                            showQuestion('status', 'Screen help could not start. The link works once, for 2 minutes. In the help desk chat, allow help again to get a new one.',
                                [button('Close', hideQuestion)]);
                        }
                    });
                }),
                button('No', function () {
                    attempt++;   // also drops an older link that has not connected yet
                    if (current && !bar) {
                        end(current, true);   // or one that is still loading the page tools
                    }
                    hideQuestion();
                })
            ]);
    }

    function end(session, tellHelpDesk) {
        stopped = true;
        generation++;   // a waiting step of this session must not run in a later one
        current = null;
        forget();
        hideBar();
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

    // Resolves to false when the page tools could not be loaded
    function start(session) {
        var mine = ++generation;
        stopped = false;
        current = session;
        return new Promise(function (resolve) {
            loadPageTools(function () {
                if (mine === generation) {
                    showBar(session);
                    loop(session, mine);
                }
                resolve(mine === generation);
            }, function () {
                if (mine === generation) {
                    end(session, true);
                }
                resolve(false);
            });
        });
    }

    // Exchanges a code for a session, without asking: the caller knows where the code came from.
    // Also works after Stop, and replaces a session that is still running.
    function connect(code) {
        if (framed || typeof code !== 'string' || !/^[A-Za-z0-9_-]{20,200}$/.test(code)) {
            return Promise.resolve(false);
        }
        var mine = ++attempt;
        return fetch(helpDesk + '/screen-help/connect', {
            method: 'POST',
            mode: 'cors',
            credentials: 'omit',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ code: code })
        }).then(function (response) {
            // Wrong site, or a used or expired code
            return response.ok ? response.json() : null;
        }).then(function (session) {
            if (!session || !session.token) {
                return false;
            }
            if (mine !== attempt) {
                // Stop, or a newer connect(), came first: give this session back
                call('stop', session, { method: 'POST' }).catch(function () { /* nothing */ });
                return false;
            }
            if (current) {
                end(current, true);
            }
            keepResult(null);
            try { sessionStorage.setItem(storageKey, JSON.stringify(session)); } catch (error) { /* nothing */ }
            return start(session);
        }).catch(function () { return false; });
    }

    // Takes a code out of the address bar and asks about it
    function takeLink() {
        var hash = location.hash || '';
        var at = hash.indexOf(marker);
        if (at < 0) {
            return;
        }
        var code = hash.substring(at + marker.length);
        history.replaceState(null, document.title, location.pathname + location.search + hash.substring(0, at));
        if (!framed) {
            ask(code);
        }
    }

    function begin() {
        takeLink();

        // Another page of the same site in the same tab: carry on
        var existing = read();
        if (existing && existing.token && !current && !framed) {
            start(existing);
        }
    }

    // The page was already open when the customer followed the link: only the part after
    // the # changed, so the page did not load again
    window.addEventListener('hashchange', takeLink);

    window.adhdScreenHelp = {
        connect: connect,
        active: function () {
            return current !== null && new Date(current.untilUtc).getTime() > Date.now();
        }
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', begin);
    } else {
        begin();
    }
})();
