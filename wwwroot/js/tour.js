window.dbamTour = (function () {
  var instance = null;
  var reported = false;
  var cleanup = null;

  function esc(text) {
    var d = document.createElement("div");
    d.textContent = text == null ? "" : text;
    return d.innerHTML;
  }

  function stop() {
    if (cleanup) { cleanup(); cleanup = null; }
    if (instance) {
      var current = instance;
      instance = null;
      reported = true;
      try { current.destroy(); } catch (e) { }
    }
  }

  function start(steps, ref) {
    stop();
    reported = false;
    var lib = window.driver && window.driver.js && window.driver.js.driver;
    if (!lib) { ref.invokeMethodAsync("OnTourFinished"); return false; }

    var tour = null;
    var mobile = window.matchMedia("(max-width: 960px), (max-width: 1024px) and (pointer: coarse)").matches;
    function isMobileNavOpen() {
      return document.documentElement.getAttribute("data-mobile-nav") === "open";
    }
    function setMobileNav(open) {
      if (!mobile) return;
      if (open && !isMobileNavOpen()) {
        var toggle = document.querySelector("[data-mobile-nav-toggle]");
        if (toggle) toggle.click();
      } else if (!open && isMobileNavOpen()) {
        var closeBtn = document.querySelector(".mobile-nav-close[data-mobile-nav-close]") || document.querySelector("[data-mobile-nav-close]");
        if (closeBtn) closeBtn.click();
      }
    }
    function report(navigated) {
      if (reported) return;
      reported = true;
      ref.invokeMethodAsync("OnTourFinished", !!navigated);
    }

    var built = steps
      .map(function (s) {
        if (mobile && s.kind === "navigation") s.element = "[data-mobile-nav-toggle]";
        if (mobile && s.kind === "sidebar") {
          s.element = "[data-mobile-nav-toggle]";
          s.title = "Open the sidebar";
          s.body = "Open the navigation menu to explore administration.";
          s.action = "Open the sidebar to continue.";
          s.side = "bottom";
        }
        return s;
      })
      .filter(function (s) { return !s.element || document.querySelector(s.element); })
      .map(function (s) {
        function fulfilled() {
          if (s.kind === "sidebar") {
            return document.documentElement.getAttribute(mobile ? "data-mobile-nav" : "data-nav") === (mobile ? "open" : "pinned");
          }
          if (s.kind === "access") return document.querySelector(s.element).classList.contains("open");
          return false;
        }

        var step = {
          popover: {
            title: esc(s.title),
            description: esc(s.body) + (s.action ? '<div class="tour-hint">' + esc(s.action) + "</div>" : ""),
            side: s.side || "bottom",
            align: "start"
          }
        };
        if (s.element) step.element = s.element;
        if (s.action) {
          step.onHighlightStarted = function (el, activeStep) {
            if (cleanup) { cleanup(); cleanup = null; }
            if (s.kind === "access") {
              setMobileNav(true);
              if (el && el.scrollIntoView) el.scrollIntoView({ block: "center" });
            }
            else if (s.finish) setMobileNav(false);
            activeStep.popover.showButtons = fulfilled() ? ["next", "previous", "close"] : ["previous", "close"];
            var clicked = false;
            var timer;
            var moveTimer;
            var navEl = document.getElementById("app-navigation");
            var onNavTransitionEnd = null;
            function finishAdvance() {
              if (instance !== tour) return;
              if (cleanup) { cleanup(); cleanup = null; }
              tour.moveNext();
            }
            function advance() {
              if (!clicked || !fulfilled() || instance !== tour) return;
              clicked = false;
              var hasTransition = !mobile && s.kind === "sidebar" && navEl && parseFloat(getComputedStyle(navEl).transitionDuration) > 0;
              if (hasTransition) {
                onNavTransitionEnd = function (ev) {
                  if (ev.target === navEl && ev.propertyName === "width") finishAdvance();
                };
                navEl.addEventListener("transitionend", onNavTransitionEnd);
                moveTimer = setTimeout(finishAdvance, 240);
                return;
              }
              finishAdvance();
            }
            var observer = new MutationObserver(function () {
              advance();
            });
            var handler = function () {
              if (s.finish) { report(true); stop(); return; }
              if (fulfilled()) return;
              clicked = true;
              timer = setTimeout(advance, 0);
            };
            if (!s.finish) observer.observe(document.documentElement, { attributes: true, subtree: true, attributeFilter: ["class", "data-nav", "data-mobile-nav"] });
            el.addEventListener("click", handler);
            cleanup = function () {
              clearTimeout(timer);
              clearTimeout(moveTimer);
              if (navEl && onNavTransitionEnd) navEl.removeEventListener("transitionend", onNavTransitionEnd);
              observer.disconnect();
              el.removeEventListener("click", handler);
            };
          };
          step.popover.onNextClick = function () {
            if (fulfilled() && instance === tour) tour.moveNext();
          };
          step.onDeselected = function () { if (cleanup) { cleanup(); cleanup = null; } };
        }
        return step;
      });

    if (built.length === 0) { report(false); return false; }

    tour = lib({
      animate: false,
      showProgress: true,
      allowClose: true,
      disableActiveInteraction: false,
      overlayClickBehavior: function () { },
      popoverClass: "qg-tour",
      nextBtnText: "Next",
      prevBtnText: "Back",
      doneBtnText: "Finish",
      progressText: "{{current}} of {{total}}",
      steps: built,
      onCloseClick: function () {
        report(false);
        stop();
      },
      onDestroyed: function () {
        if (cleanup) { cleanup(); cleanup = null; }
        instance = null;
        report(false);
      }
    });
    instance = tour;
    tour.drive();
    return true;
  }

  return { start: start, stop: stop };
})();
