(function () {
    var root = document.documentElement;
    var store = {
        get: function (k) { try { return localStorage.getItem(k); } catch (e) { return null; } },
        set: function (k, v) { try { localStorage.setItem(k, v); } catch (e) { } }
    };
    function theme() {
        var t = store.get('dbam-theme');
        if (t === 'dark' || t === 'light') return t;
        return window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
    }
    function nav() { return store.get('dbam-nav') === 'pinned' ? 'pinned' : 'compact'; }
    function syncMonaco(t) {
        if (window.monaco && window.monaco.editor) {
            window.monaco.editor.setTheme(t === 'dark' ? 'vs-dark' : 'vs');
        }
    }
    function apply() {
        var t = theme();
        if (root.getAttribute('data-theme') !== t) root.setAttribute('data-theme', t);
        if (root.getAttribute('data-nav') !== nav()) root.setAttribute('data-nav', nav());
    }
    function setTheme(next) {
        var normalized = next === 'dark' ? 'dark' : 'light';
        store.set('dbam-theme', normalized);
        apply();
        syncMonaco(normalized);
        return normalized;
    }
    function toggleTheme() {
        return setTheme(theme() === 'dark' ? 'light' : 'dark');
    }
    window.dbamTheme = {
        get: theme,
        set: setTheme,
        toggle: toggleTheme
    };
    apply();

    // Enhanced navigation to static pages can reset <html> attributes; re-apply the saved state.
    new MutationObserver(apply).observe(root, { attributes: true, attributeFilter: ['data-theme', 'data-nav'] });

    if (window.matchMedia) {
        var mq = window.matchMedia('(prefers-color-scheme: dark)');
        var onSystemThemeChange = function () {
            if (!store.get('dbam-theme')) {
                apply();
                syncMonaco(theme());
            }
        };
        if (mq.addEventListener) mq.addEventListener('change', onSystemThemeChange);
        else if (mq.addListener) mq.addListener(onSystemThemeChange);
    }

    function closeMobileNav() {
        root.removeAttribute('data-mobile-nav');
        var sidebar = document.getElementById('app-navigation');
        var backdrop = document.querySelector('.mobile-nav-backdrop');
        var toggles = document.querySelectorAll('[data-mobile-nav-toggle]');
        if (sidebar) sidebar.classList.remove('mobile-open');
        if (backdrop) backdrop.classList.remove('mobile-open');
        toggles.forEach(function (btn) { btn.setAttribute('aria-expanded', 'false'); });
    }

    function closeTopbarDropdowns() {
        var openDropdowns = document.querySelectorAll('details.topbar-workspace[open], details.topbar-user[open]');
        openDropdowns.forEach(function (d) {
            d.removeAttribute('open');
        });
    }

    function closeExportDropdowns(blurInside) {
        document.querySelectorAll('.export-dropdown.is-open').forEach(function (el) {
            el.classList.remove('is-open');
        });
        if (blurInside && document.activeElement && document.activeElement.closest && document.activeElement.closest('.export-dropdown')) {
            if (document.activeElement.blur) document.activeElement.blur();
        }
    }

    function handleTopbarDropdownOutside(e) {
        var openDropdowns = document.querySelectorAll('details.topbar-workspace[open], details.topbar-user[open]');
        if (!openDropdowns.length) return;
        var target = e.target;
        if (target && target.nodeType === 3) target = target.parentNode;
        openDropdowns.forEach(function (d) {
            var summary = d.querySelector('summary');
            if (summary && summary.contains(target)) {
                return;
            }
            if (!d.contains(target) || (target.closest && target.closest('.topbar-menu a, .topbar-menu button'))) {
                d.removeAttribute('open');
            }
        });
    }

    document.addEventListener('click', handleTopbarDropdownOutside, true);
    document.addEventListener('pointerdown', function (e) {
        var openDropdowns = document.querySelectorAll('details.topbar-workspace[open], details.topbar-user[open]');
        if (!openDropdowns.length) return;
        var target = e.target;
        if (target && target.nodeType === 3) target = target.parentNode;
        openDropdowns.forEach(function (d) {
            var summary = d.querySelector('summary');
            if (summary && summary.contains(target)) {
                return;
            }
            if (!d.contains(target)) {
                d.removeAttribute('open');
            }
        });
    }, true);

    function toggleMobileNav() {
        var isOpen = root.getAttribute('data-mobile-nav') === 'open';
        var next = !isOpen;
        if (next) {
            root.setAttribute('data-mobile-nav', 'open');
        } else {
            root.removeAttribute('data-mobile-nav');
        }
        var sidebar = document.getElementById('app-navigation');
        var backdrop = document.querySelector('.mobile-nav-backdrop');
        var toggles = document.querySelectorAll('[data-mobile-nav-toggle]');
        if (sidebar) sidebar.classList.toggle('mobile-open', next);
        if (backdrop) backdrop.classList.toggle('mobile-open', next);
        toggles.forEach(function (btn) { btn.setAttribute('aria-expanded', next ? 'true' : 'false'); });
    }

    // Inline handlers are blocked by the CSP, so clicks are delegated from the document.
    document.addEventListener('click', function (e) {
        var exportMenuBtn = e.target.closest && e.target.closest('.export-dropdown > button');
        if (exportMenuBtn) {
            if (exportMenuBtn.disabled) return;
            var dd = exportMenuBtn.closest('.export-dropdown');
            var willOpen = dd && !dd.classList.contains('is-open');
            closeExportDropdowns(!willOpen);
            if (dd && willOpen) dd.classList.add('is-open');
            return;
        }
        var exportItem = e.target.closest && e.target.closest('.export-dropdown-item');
        if (exportItem || !(e.target.closest && e.target.closest('.export-dropdown'))) {
            closeExportDropdowns(!!exportItem);
        }

        var navToggle = e.target.closest && e.target.closest('[data-mobile-nav-toggle]');
        if (navToggle) {
            toggleMobileNav();
            return;
        }

        if (e.target.closest && e.target.closest('[data-nav-group-toggle]')) return;

        var navClose = e.target.closest && e.target.closest('[data-mobile-nav-close],.mobile-nav-backdrop');
        if (navClose) {
            closeMobileNav();
            return;
        }

        var navLink = e.target.closest && e.target.closest('#app-navigation nav a');
        if (navLink) {
            closeMobileNav();
        }

        var t = e.target.closest && e.target.closest('[data-theme-toggle],[data-nav-toggle]');
        if (!t) return;
        if (t.hasAttribute('data-theme-toggle')) {
            toggleTheme();
        } else {
            store.set('dbam-nav', nav() === 'pinned' ? 'compact' : 'pinned');
            apply();
            if (document.activeElement && document.activeElement.blur) document.activeElement.blur();
        }
    });

    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') {
            closeMobileNav();
            closeTopbarDropdowns();
            closeExportDropdowns(true);
        }
    });

    document.addEventListener('enhancedload', function () {
        closeMobileNav();
        closeTopbarDropdowns();
        closeExportDropdowns(true);
    });
    window.addEventListener('popstate', function () {
        closeMobileNav();
        closeTopbarDropdowns();
    });

    // Detect OS for keyboard shortcuts (mac vs other)
    var isMac = typeof navigator !== 'undefined' && /Mac|iPhone|iPad|iPod/.test(navigator.platform || navigator.userAgent);
    if (isMac) root.setAttribute('data-os', 'mac');
    else root.setAttribute('data-os', 'other');

    // Draggable splitter between the SQL editor and the results.
    var SPLIT_H_KEY = 'dbam-ws-split-h';
    var SPLIT_V_KEY = 'dbam-ws-split-v';
    var MIN_EDITOR_H = 120;
    var MIN_RESULTS_H = 105;
    var MIN_EDITOR_W = 280;
    var MIN_RESULTS_W = 285;
    var drag = null;
    function getBodyDirectionIsHoriz(body, isHorizOverride) {
        if (body && window.getComputedStyle) {
            var cs = window.getComputedStyle(body);
            if (cs.display === 'flex' || cs.display === 'inline-flex') {
                return cs.flexDirection === 'row' || cs.flexDirection === 'row-reverse';
            }
        }
        return typeof isHorizOverride === 'boolean' ? isHorizOverride : !!(body && body.classList.contains('ws-body-horizontal'));
    }
    function isSplitContainerReady(body, isHoriz) {
        if (!body || body.classList.contains('results-hidden')) return false;
        var rect = body.getBoundingClientRect();
        if (isHoriz) return rect.width >= (MIN_EDITOR_W + MIN_RESULTS_W);
        return rect.height >= (MIN_EDITOR_H + MIN_RESULTS_H);
    }
    function clampSplitPx(value, isHoriz, body) {
        var num = parseFloat(value);
        if (!Number.isFinite(num) || num <= 0) return null;
        if (isHoriz) {
            var parentW = body ? body.getBoundingClientRect().width : 0;
            if (parentW < (MIN_EDITOR_W + MIN_RESULTS_W)) return null;
            var maxW = Math.max(MIN_EDITOR_W, parentW - MIN_RESULTS_W);
            return Math.min(maxW, Math.max(MIN_EDITOR_W, Math.round(num)));
        }
        var parentH = body ? body.getBoundingClientRect().height : 0;
        if (parentH < (MIN_EDITOR_H + MIN_RESULTS_H)) return null;
        var maxH = Math.max(MIN_EDITOR_H, parentH - MIN_RESULTS_H);
        return Math.min(maxH, Math.max(MIN_EDITOR_H, Math.round(num)));
    }
    function ensureSplitResizeObserver(body) {
        if (!body || body._dbamSplitRo || typeof ResizeObserver === 'undefined') return;
        var roRaf = 0;
        var lastW = 0;
        var lastH = 0;
        body._dbamSplitRo = new ResizeObserver(function () {
            if (roRaf) cancelAnimationFrame(roRaf);
            roRaf = requestAnimationFrame(function () {
                roRaf = 0;
                if (!document.body.contains(body)) return;
                var rect = body.getBoundingClientRect();
                var rw = Math.round(rect.width);
                var rh = Math.round(rect.height);
                if (rw === lastW && rh === lastH) return;
                lastW = rw;
                lastH = rh;
                applySavedSplitSize();
                if (window.dbam && window.dbam.editorLayout) {
                    window.dbam.editorLayout('main');
                }
            });
        });
        body._dbamSplitRo.observe(body);
    }
    function applySavedSplitSize(isHorizOverride) {
        var body = document.querySelector('.ws-body');
        if (!body) return;
        ensureSplitResizeObserver(body);
        var pane = body.querySelector('.ws-editor-pane');
        if (!pane) return;
        var isHoriz = getBodyDirectionIsHoriz(body, isHorizOverride);
        // Keep dataset.hFlex / dataset.vFlex as raw unclamped preferences from localStorage or drag.
        if (!pane.dataset.hFlex) {
            var savedH = parseFloat(store.get(SPLIT_H_KEY));
            if (Number.isFinite(savedH) && savedH > 0) pane.dataset.hFlex = Math.round(savedH) + 'px';
        }
        if (!pane.dataset.vFlex) {
            var savedV = parseFloat(store.get(SPLIT_V_KEY));
            if (Number.isFinite(savedV) && savedV > 0) pane.dataset.vFlex = Math.round(savedV) + 'px';
        }
        if (!isSplitContainerReady(body, isHoriz)) {
            pane.style.flex = '';
            return;
        }
        if (isHoriz) {
            var hPx = pane.dataset.hFlex ? clampSplitPx(pane.dataset.hFlex, true, body) : null;
            pane.style.flex = hPx !== null ? ('0 0 ' + hPx + 'px') : '';
        } else {
            var vPx = pane.dataset.vFlex ? clampSplitPx(pane.dataset.vFlex, false, body) : null;
            pane.style.flex = vPx !== null ? ('0 0 ' + vPx + 'px') : '';
        }
    }
    window.dbamTheme.syncSplitSize = applySavedSplitSize;
    function startSplitDrag(s, clientX, clientY) {
        var body = s.closest('.ws-body');
        var pane = body ? body.querySelector('.ws-editor-pane') : document.getElementById('sql-editor');
        if (!pane) return false;
        var isHoriz = body ? getBodyDirectionIsHoriz(body) : !!s.closest('.ws-body-horizontal');
        drag = {
            isHoriz: isHoriz,
            x: clientX,
            y: clientY,
            w: pane.getBoundingClientRect().width,
            h: pane.getBoundingClientRect().height,
            pane: pane,
            moved: false
        };
        document.body.style.userSelect = 'none';
        return true;
    }
    function moveSplitDrag(clientX, clientY) {
        if (!drag) return;
        if (!drag.moved && Math.abs(clientX - drag.x) < 2 && Math.abs(clientY - drag.y) < 2) return;
        drag.moved = true;
        if (drag.isHoriz) {
            var parentW = drag.pane.parentElement ? drag.pane.parentElement.getBoundingClientRect().width : 800;
            var maxW = Math.max(MIN_EDITOR_W, parentW - MIN_RESULTS_W);
            var w = Math.min(maxW, Math.max(MIN_EDITOR_W, Math.round(drag.w + (clientX - drag.x))));
            drag.pane.dataset.hFlex = w + 'px';
            drag.pane.style.flex = '0 0 ' + w + 'px';
        } else {
            var parentH = drag.pane.parentElement ? drag.pane.parentElement.getBoundingClientRect().height : 600;
            var maxH = Math.max(MIN_EDITOR_H, parentH - MIN_RESULTS_H);
            var h = Math.min(maxH, Math.max(MIN_EDITOR_H, Math.round(drag.h + (clientY - drag.y))));
            drag.pane.dataset.vFlex = h + 'px';
            drag.pane.style.flex = '0 0 ' + h + 'px';
        }
    }
    function endSplitDrag() {
        if (drag) {
            var didMove = drag.moved;
            if (didMove) {
                if (drag.isHoriz && drag.pane.dataset.hFlex) {
                    store.set(SPLIT_H_KEY, parseInt(drag.pane.dataset.hFlex, 10));
                } else if (!drag.isHoriz && drag.pane.dataset.vFlex) {
                    store.set(SPLIT_V_KEY, parseInt(drag.pane.dataset.vFlex, 10));
                }
            }
            drag = null;
            document.body.style.userSelect = '';
            if (didMove && window.dbam && window.dbam.editorLayout) {
                window.dbam.editorLayout('main');
            }
        }
    }
    document.addEventListener('mousedown', function (e) {
        var s = e.target.closest && e.target.closest('.ws-split');
        if (s && startSplitDrag(s, e.clientX, e.clientY)) e.preventDefault();
    });
    document.addEventListener('mousemove', function (e) {
        moveSplitDrag(e.clientX, e.clientY);
    });
    document.addEventListener('mouseup', endSplitDrag);

    document.addEventListener('touchstart', function (e) {
        var s = e.target.closest && e.target.closest('.ws-split');
        if (!s || !e.touches || !e.touches.length) return;
        if (startSplitDrag(s, e.touches[0].clientX, e.touches[0].clientY)) e.preventDefault();
    }, { passive: false });
    document.addEventListener('touchmove', function (e) {
        if (!drag || !e.touches || !e.touches.length) return;
        e.preventDefault();
        moveSplitDrag(e.touches[0].clientX, e.touches[0].clientY);
    }, { passive: false });
    document.addEventListener('touchend', endSplitDrag);
    document.addEventListener('touchcancel', endSplitDrag);
    document.addEventListener('dblclick', function (e) {
        var s = e.target.closest && e.target.closest('.ws-split');
        if (!s) return;
        e.preventDefault();
        drag = null;
        document.body.style.userSelect = '';
        if (window.dbam && window.dbam.toggleResults) {
            window.dbam.toggleResults();
        }
    });

    // Keep split layout flex-basis synced when orientation, visibility, or workspace mount changes
    var lastSplitBody = null;
    var lastHorizState = null;
    var lastHiddenState = null;
    function syncSplitFromDom() {
        var body = document.querySelector('.ws-body');
        if (!body) {
            lastSplitBody = null;
            lastHorizState = null;
            lastHiddenState = null;
            return;
        }
        var isHoriz = getBodyDirectionIsHoriz(body);
        var isHidden = body.classList.contains('results-hidden');
        if (lastSplitBody !== body || lastHorizState !== isHoriz || lastHiddenState !== isHidden) {
            lastSplitBody = body;
            lastHorizState = isHoriz;
            lastHiddenState = isHidden;
            applySavedSplitSize(isHoriz);
        }
    }
    var splitLayoutObserver = new MutationObserver(syncSplitFromDom);
    splitLayoutObserver.observe(root, { subtree: true, childList: true, attributes: true, attributeFilter: ['class'] });
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', syncSplitFromDom);
    } else {
        syncSplitFromDom();
    }
    window.addEventListener('load', function () {
        applySavedSplitSize();
    });
})();
