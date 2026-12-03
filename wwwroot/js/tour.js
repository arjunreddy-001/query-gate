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
    function report() {
      if (reported) return;
      reported = true;
      ref.invokeMethodAsync("OnTourFinished");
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
            activeStep.popover.showButtons = fulfilled() ? ["next", "previous", "close"] : ["previous", "close"];
            var clicked = false;
            var timer;
            function advance() {
              if (!clicked || !fulfilled() || instance !== tour) return;
              clicked = false;
              if (cleanup) { cleanup(); cleanup = null; }
              tour.moveNext();
            }
            var observer = new MutationObserver(function () {
              advance();
            });
            var handler = function () {
              if (s.finish) { report(); stop(); return; }
              if (fulfilled()) return;
              clicked = true;
              timer = setTimeout(advance, 0);
            };
            if (!s.finish) observer.observe(document.documentElement, { attributes: true, subtree: true, attributeFilter: ["class", "data-nav", "data-mobile-nav"] });
            el.addEventListener("click", handler);
            cleanup = function () {
              clearTimeout(timer);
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

    if (built.length === 0) { report(); return false; }

    tour = lib({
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
      onDestroyed: function () {
        if (cleanup) { cleanup(); cleanup = null; }
        instance = null;
        report();
      }
    });
    instance = tour;
    tour.drive();
    return true;
  }

  return { start: start, stop: stop };
})();
