// Screen help without a second tab. When a listed site opened the help desk in a window of its
// own, the chat hands the pairing code to that site's page with postMessage, so the help starts
// in the tab the customer came from.
//
//   help desk -> site   { type: 'adhd-help-hello', v: 1 }               site -> help desk   { type: 'adhd-help-ready', v: 1 }
//   help desk -> site   { type: 'adhd-help-pair', v: 1, code: '...' }   site -> help desk   { type: 'adhd-help-paired', v: 1, ok: true }
//
// Every message goes to an exact address, which the server took from the listed sites. The
// browser does not deliver it when the opener is another site. An answer counts only when it
// comes from the opener itself and from that address.
(function () {
    'use strict';

    function opener() {
        try {
            return window.opener && window.opener !== window && !window.opener.closed ? window.opener : null;
        } catch (error) {
            return null;
        }
    }

    // Sends a message to the opener and waits for the answer. Resolves to { origin, data }, or null.
    function ask(origins, message, answerType, timeoutMs) {
        var target = opener();
        if (!target || !Array.isArray(origins) || origins.length === 0) {
            return Promise.resolve(null);
        }
        return new Promise(function (resolve) {
            var timer = null;
            function finish(value) {
                clearTimeout(timer);
                window.removeEventListener('message', listen);
                resolve(value);
            }
            function listen(event) {
                var data = event.data;
                if (event.source === target && origins.indexOf(event.origin) >= 0 && data && data.type === answerType && data.v === 1) {
                    finish({ origin: event.origin, data: data });
                }
            }
            window.addEventListener('message', listen);
            timer = setTimeout(function () { finish(null); }, timeoutMs);
            origins.forEach(function (origin) {
                try { target.postMessage(message, origin); } catch (error) { /* not an address */ }
            });
        });
    }

    window.adhdOpener = {
        // The listed site that opened this window and is ready for screen help, or null
        find: function (origins, timeoutMs) {
            return ask(origins, { type: 'adhd-help-hello', v: 1 }, 'adhd-help-ready', timeoutMs || 1500)
                .then(function (answer) { return answer ? answer.origin : null; });
        },
        // Hands over the code. True when the site says that the help has started.
        pair: function (origin, code, timeoutMs) {
            return ask([origin], { type: 'adhd-help-pair', v: 1, code: code }, 'adhd-help-paired', timeoutMs || 5000)
                .then(function (answer) { return answer !== null && answer.data.ok === true; });
        }
    };
})();
