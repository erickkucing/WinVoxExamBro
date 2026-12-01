(function () {
    'use strict';

    var STYLE_ID = 'exambro-hide-native-password-reveal';
    var MARKER_KEY = '__exambroHideNativePasswordRevealApplied';
    var LISTENER_KEY = '__exambroHideNativePasswordRevealListener';

    // Keep Edge shadow pseudo-element rules separate so Blink/WebKit never drop a valid rule when another is unrecognized.
    var REVEAL_RULE = 'input::-ms-reveal { display: none !important; width: 0 !important; height: 0 !important; pointer-events: none !important; }';
    var CLEAR_RULE = 'input::-ms-clear { display: none !important; width: 0 !important; height: 0 !important; pointer-events: none !important; }';
    var CSS_TEXT = REVEAL_RULE + '\n' + CLEAR_RULE;

    function hasAdoptedSuppressionSheet() {
        var sheets = document.adoptedStyleSheets;
        if (!sheets || typeof sheets.length !== 'number') {
            return false;
        }
        for (var i = 0; i < sheets.length; i++) {
            if (sheets[i] && sheets[i][MARKER_KEY] === true) {
                return true;
            }
        }
        return false;
    }

    function tryApplyAdoptedStyleSheet() {
        try {
            if (typeof CSSStyleSheet !== 'function' || !('adoptedStyleSheets' in document)) {
                return false;
            }
            if (hasAdoptedSuppressionSheet()) {
                return true;
            }
            var sheet = new CSSStyleSheet();
            if (typeof sheet.replaceSync !== 'function') {
                return false;
            }
            sheet.replaceSync(CSS_TEXT);
            sheet[MARKER_KEY] = true;

            var existing = document.adoptedStyleSheets;
            var next = Array.prototype.slice.call(existing || []);
            next.push(sheet);
            document.adoptedStyleSheets = next;
            return hasAdoptedSuppressionSheet();
        } catch (_err) {
            return false;
        }
    }

    function attachFallbackStyle() {
        try {
            if (!document || typeof document.createElement !== 'function') {
                return;
            }
            if (typeof document.getElementById === 'function' && document.getElementById(STYLE_ID)) {
                return;
            }

            var target = document.head || document.documentElement;
            if (!target) {
                if (document.readyState === 'loading' && !document[LISTENER_KEY] && typeof document.addEventListener === 'function') {
                    document[LISTENER_KEY] = true;
                    document.addEventListener('DOMContentLoaded', attachFallbackStyle, { once: true });
                }
                return;
            }

            var styleEl = document.createElement('style');
            styleEl.id = STYLE_ID;
            styleEl.setAttribute('data-exambro', 'hide-native-password-reveal');
            styleEl.textContent = CSS_TEXT;
            target.appendChild(styleEl);
        } catch (_err) {
            // Strict CSP (e.g. style-src 'self') or detached document states must never surface uncaught errors.
        }
    }

    if (typeof document === 'undefined') {
        return;
    }

    if (!tryApplyAdoptedStyleSheet()) {
        attachFallbackStyle();
    }
})();
