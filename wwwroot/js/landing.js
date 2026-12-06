(function () {
  function initLanding() {
    var root = document.querySelector(".landing-wrap");
    if (!root || root.dataset.landingBound === "1") return;
    root.dataset.landingBound = "1";

    // 1. Hero Gate Simulator
    var engineNames = {
      postgres: "PostgreSQL 16",
      sqlserver: "SQL Server 2022",
      mysql: "MySQL 8.0"
    };
    var heroScenario = "select";
    var heroUnmask = false;
    var heroRunning = false;

    function syncHero() {
      root.querySelectorAll("[data-sim-scenario]").forEach(function (btn) {
        btn.classList.toggle("active", btn.getAttribute("data-sim-scenario") === heroScenario);
      });
      root.querySelectorAll("[data-sim-code]").forEach(function (el) {
        el.hidden = el.getAttribute("data-sim-code") !== heroScenario;
      });
      var unmaskBtn = root.querySelector("[data-sim-unmask-btn]");
      if (unmaskBtn) {
        unmaskBtn.hidden = heroScenario !== "masking";
        unmaskBtn.classList.toggle("active", heroUnmask);
        var openIcon = unmaskBtn.querySelector("[data-sim-eye='open']");
        var closedIcon = unmaskBtn.querySelector("[data-sim-eye='closed']");
        var lbl = unmaskBtn.querySelector("[data-sim-unmask-label]");
        if (openIcon) openIcon.hidden = !heroUnmask;
        if (closedIcon) closedIcon.hidden = heroUnmask;
        if (lbl) lbl.textContent = heroUnmask ? "UNMASK permission active" : "Masked view (default)";
      }
      var badgeBlock = root.querySelector("[data-sim-badge='blocked']");
      var badgePass = root.querySelector("[data-sim-badge='pass']");
      var badgeMask = root.querySelector("[data-sim-badge='mask']");
      if (badgeBlock) badgeBlock.hidden = heroScenario !== "blocked";
      if (badgePass) badgePass.hidden = heroScenario === "blocked";
      if (badgeMask) badgeMask.hidden = !(heroScenario === "masking" && !heroUnmask);

      root.querySelectorAll("[data-sim-output]").forEach(function (el) {
        el.hidden = el.getAttribute("data-sim-output") !== heroScenario;
      });
      root.querySelectorAll("[data-sim-mask-body]").forEach(function (el) {
        var mode = el.getAttribute("data-sim-mask-body");
        el.hidden = heroUnmask ? mode !== "unmasked" : mode !== "masked";
      });
      var elapsedEl = root.querySelector("[data-sim-elapsed]");
      if (elapsedEl) {
        elapsedEl.textContent = (heroScenario === "blocked" ? 2 : heroScenario === "masking" ? 31 : 24) + " ms";
      }
    }

    root.querySelectorAll("[data-sim-engine]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var eng = btn.getAttribute("data-sim-engine") || "postgres";
        root.querySelectorAll("[data-sim-engine]").forEach(function (b) {
          b.classList.toggle("active", b === btn);
        });
        var targetEl = root.querySelector("[data-sim-target]");
        if (targetEl) targetEl.textContent = engineNames[eng] || "PostgreSQL 16";
      });
    });

    root.querySelectorAll("[data-sim-scenario]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        heroScenario = btn.getAttribute("data-sim-scenario") || "select";
        heroUnmask = false;
        syncHero();
      });
    });

    var heroUnmaskBtn = root.querySelector("[data-sim-unmask-btn]");
    if (heroUnmaskBtn) {
      heroUnmaskBtn.addEventListener("click", function () {
        heroUnmask = !heroUnmask;
        syncHero();
      });
    }

    var heroRunBtn = root.querySelector("[data-sim-run]");
    if (heroRunBtn) {
      heroRunBtn.addEventListener("click", function () {
        if (heroRunning) return;
        heroRunning = true;
        heroRunBtn.disabled = true;
        var label = heroRunBtn.querySelector("[data-sim-run-label]");
        if (label) label.textContent = "Evaluating gate...";
        setTimeout(function () {
          heroRunning = false;
          heroRunBtn.disabled = false;
          if (label) label.textContent = "Run through gate";
          syncHero();
        }, 180);
      });
    }

    // 2. Workspace Sandbox Preview
    var wsActiveTab = "orders";
    var wsResultsTab = "data";
    var wsRunning = false;

    function syncWorkspace() {
      root.querySelectorAll("[data-ws-tab]").forEach(function (el) {
        el.classList.toggle("active", el.getAttribute("data-ws-tab") === wsActiveTab);
      });
      root.querySelectorAll("[data-ws-code]").forEach(function (el) {
        el.hidden = el.getAttribute("data-ws-code") !== wsActiveTab;
      });
      var maskedBadge = root.querySelector("[data-ws-masked-badge]");
      if (maskedBadge) maskedBadge.hidden = wsActiveTab !== "customers";

      var rows = wsActiveTab === "customers" || wsActiveTab === "orders" ? 4 : 1;
      var ms = wsActiveTab === "explain" ? 54 : 38;
      var metaEl = root.querySelector("[data-ws-meta]");
      if (metaEl) metaEl.textContent = ms + " ms \u00B7 " + rows + " row(s) returned";
      var msgCountEl = root.querySelector("[data-ws-msg-count]");
      if (msgCountEl) msgCountEl.textContent = "Rows returned: " + rows + " in " + ms + " ms";

      root.querySelectorAll("[data-ws-results-tab]").forEach(function (btn) {
        btn.classList.toggle("btn-primary", btn.getAttribute("data-ws-results-tab") === wsResultsTab);
      });
      root.querySelectorAll("[data-ws-results-pane]").forEach(function (pane) {
        pane.hidden = pane.getAttribute("data-ws-results-pane") !== wsResultsTab;
      });
      root.querySelectorAll("[data-ws-data-table]").forEach(function (tbl) {
        tbl.hidden = tbl.getAttribute("data-ws-data-table") !== wsActiveTab;
      });
    }

    root.querySelectorAll("[data-ws-tab]").forEach(function (el) {
      el.addEventListener("click", function () {
        wsActiveTab = el.getAttribute("data-ws-tab") || "orders";
        wsResultsTab = wsActiveTab === "explain" ? "explain" : "data";
        syncWorkspace();
      });
    });

    root.querySelectorAll("[data-ws-results-tab]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        wsResultsTab = btn.getAttribute("data-ws-results-tab") || "data";
        syncWorkspace();
      });
    });

    var wsRunBtn = root.querySelector("[data-ws-run]");
    if (wsRunBtn) {
      wsRunBtn.addEventListener("click", function () {
        if (wsRunning) return;
        wsRunning = true;
        wsRunBtn.disabled = true;
        var lbl = wsRunBtn.querySelector("[data-ws-run-label]");
        if (lbl) lbl.textContent = "Executing...";
        setTimeout(function () {
          wsRunning = false;
          wsRunBtn.disabled = false;
          if (lbl) lbl.textContent = "Run (F5)";
          syncWorkspace();
        }, 150);
      });
    }

    var wsExportBtn = root.querySelector("[data-ws-export]");
    if (wsExportBtn) {
      wsExportBtn.addEventListener("click", function () {
        var lbl = wsExportBtn.querySelector("[data-ws-export-label]");
        if (lbl) lbl.textContent = "Export (Exported!)";
        setTimeout(function () {
          if (lbl) lbl.textContent = "Export \u25BE";
        }, 2000);
      });
    }

    // 3. Governance Lifecycle Stepper
    var activeStep = 1;
    function syncStep() {
      root.querySelectorAll("[data-lifecycle-step]").forEach(function (card) {
        card.classList.toggle("active", Number(card.getAttribute("data-lifecycle-step")) === activeStep);
      });
      root.querySelectorAll("[data-lifecycle-panel]").forEach(function (panel) {
        panel.hidden = Number(panel.getAttribute("data-lifecycle-panel")) !== activeStep;
      });
      var prev = root.querySelector("[data-lifecycle-prev]");
      var next = root.querySelector("[data-lifecycle-next]");
      var counter = root.querySelector("[data-lifecycle-counter]");
      if (prev) prev.disabled = activeStep <= 1;
      if (next) next.disabled = activeStep >= 4;
      if (counter) counter.textContent = "Step " + activeStep + " of 4";
    }

    root.querySelectorAll("[data-lifecycle-step]").forEach(function (card) {
      card.addEventListener("click", function () {
        activeStep = Number(card.getAttribute("data-lifecycle-step")) || 1;
        syncStep();
      });
    });
    var prevStepBtn = root.querySelector("[data-lifecycle-prev]");
    var nextStepBtn = root.querySelector("[data-lifecycle-next]");
    if (prevStepBtn) prevStepBtn.addEventListener("click", function () { if (activeStep > 1) { activeStep--; syncStep(); } });
    if (nextStepBtn) nextStepBtn.addEventListener("click", function () { if (activeStep < 4) { activeStep++; syncStep(); } });

    // 4. Masking Lab
    var maskPreset = "pci";
    var maskUnmask = false;
    function syncMaskLab() {
      root.querySelectorAll("[data-mask-preset]").forEach(function (btn) {
        btn.classList.toggle("active", btn.getAttribute("data-mask-preset") === maskPreset);
      });
      root.querySelectorAll("[data-mask-body]").forEach(function (tbody) {
        tbody.hidden = tbody.getAttribute("data-mask-body") !== maskPreset;
      });
      var switchBtn = root.querySelector("[data-mask-unmask]");
      if (switchBtn) {
        switchBtn.classList.toggle("active", maskUnmask);
        var openEye = switchBtn.querySelector("[data-mask-eye='open']");
        var closedEye = switchBtn.querySelector("[data-mask-eye='closed']");
        var lbl = switchBtn.querySelector("[data-mask-unmask-label]");
        if (openEye) openEye.hidden = !maskUnmask;
        if (closedEye) closedEye.hidden = maskUnmask;
        if (lbl) lbl.textContent = maskUnmask ? "Role with UNMASK Privilege" : "Role with Default Redaction";
      }
      root.querySelectorAll("[data-mask-val]").forEach(function (el) {
        var kind = el.getAttribute("data-mask-val");
        el.hidden = maskUnmask ? kind !== "unmasked" : kind !== "masked";
      });
    }

    root.querySelectorAll("[data-mask-preset]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        maskPreset = btn.getAttribute("data-mask-preset") || "pci";
        syncMaskLab();
      });
    });
    var maskUnmaskBtn = root.querySelector("[data-mask-unmask]");
    if (maskUnmaskBtn) {
      maskUnmaskBtn.addEventListener("click", function () {
        maskUnmask = !maskUnmask;
        syncMaskLab();
      });
    }

    // 5. Persona Tabs
    var personas = ["developers", "qa", "admins", "auditors"];
    var activePersona = "developers";
    function syncPersona() {
      root.querySelectorAll("[data-persona-tab]").forEach(function (tab) {
        tab.classList.toggle("active", tab.getAttribute("data-persona-tab") === activePersona);
      });
      root.querySelectorAll("[data-persona-panel]").forEach(function (panel) {
        panel.hidden = panel.getAttribute("data-persona-panel") !== activePersona;
      });
      var idx = personas.indexOf(activePersona);
      var prev = root.querySelector("[data-persona-prev]");
      var next = root.querySelector("[data-persona-next]");
      var counter = root.querySelector("[data-persona-counter]");
      if (prev) prev.disabled = idx <= 0;
      if (next) next.disabled = idx >= personas.length - 1;
      if (counter) counter.textContent = "Role " + (idx + 1) + " of " + personas.length;
    }

    root.querySelectorAll("[data-persona-tab]").forEach(function (tab) {
      tab.addEventListener("click", function () {
        activePersona = tab.getAttribute("data-persona-tab") || "developers";
        syncPersona();
      });
    });
    var prevPersonaBtn = root.querySelector("[data-persona-prev]");
    var nextPersonaBtn = root.querySelector("[data-persona-next]");
    if (prevPersonaBtn) {
      prevPersonaBtn.addEventListener("click", function () {
        var idx = personas.indexOf(activePersona);
        if (idx > 0) { activePersona = personas[idx - 1]; syncPersona(); }
      });
    }
    if (nextPersonaBtn) {
      nextPersonaBtn.addEventListener("click", function () {
        var idx = personas.indexOf(activePersona);
        if (idx >= 0 && idx < personas.length - 1) { activePersona = personas[idx + 1]; syncPersona(); }
      });
    }
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initLanding);
  } else {
    initLanding();
  }
  document.addEventListener("blazor:enhancedload", initLanding);
})();
