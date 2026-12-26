// Small helpers for the Next Generation App pages.
window.nextGen = {
    // The speech button is shown only where the browser can recognise speech
    speechSupported: function () {
        return !!(window.SpeechRecognition || window.webkitSpeechRecognition);
    },
    // Keeps the newest message in view
    scrollToEnd: function (selector) {
        document.querySelectorAll(selector).forEach(function (element) {
            element.scrollTop = element.scrollHeight;
        });
    }
};
