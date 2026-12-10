(function () {
  function initLanding() {
    var root = document.querySelector(".landing-wrap");
    if (!root || root.dataset.landingBound === "1") return;
    root.dataset.landingBound = "1";

    // 1. Workspace Preview
    var wsActiveTab = "orders";
    var wsResultsTab = "data";
    var wsRunning = false;

    function syncWorkspace() {
      var isBlocked = wsActiveTab === "blocked";

      root.querySelectorAll("[data-ws-tab]").forEach(function (el) {
        el.classList.toggle("active", el.getAttribute("data-ws-tab") === wsActiveTab);
      });
      root.querySelectorAll("[data-ws-code]").forEach(function (el) {
        el.hidden = el.getAttribute("data-ws-code") !== wsActiveTab;
      });

      var okBadge = root.querySelector("[data-ws-outcome-ok]");
      var badBadge = root.querySelector("[data-ws-outcome-bad]");
      var maskedBadge = root.querySelector("[data-ws-masked-badge]");
      if (okBadge) okBadge.hidden = isBlocked;
      if (badBadge) badBadge.hidden = !isBlocked;
      if (maskedBadge) maskedBadge.hidden = wsActiveTab !== "customers";

      var rows = wsActiveTab === "customers" || wsActiveTab === "orders" ? 4 : isBlocked ? 0 : 1;
      var ms = isBlocked ? 2 : wsActiveTab === "explain" ? 54 : 38;
      var metaEl = root.querySelector("[data-ws-meta]");
      if (metaEl) {
        metaEl.textContent = isBlocked
          ? "2 ms \u00B7 0 row(s) \u00B7 Rejected at AST gate"
          : ms + " ms \u00B7 " + rows + " row(s) returned";
      }

      var msgAllow = root.querySelector("[data-ws-msg-allow]");
      var msgBlock = root.querySelector("[data-ws-msg-block]");
      if (msgAllow) msgAllow.hidden = isBlocked;
      if (msgBlock) msgBlock.hidden = !isBlocked;

      var msgCountEl = root.querySelector("[data-ws-msg-count]");
      if (msgCountEl) msgCountEl.textContent = "Rows returned: " + rows + " in " + ms + " ms";

      var auditIdEl = root.querySelector("[data-ws-audit-id]");
      var auditStatusEl = root.querySelector("[data-ws-audit-status]");
      if (auditIdEl) auditIdEl.textContent = isBlocked ? "#AUD-202611-94813" : "#AUD-202611-94812";
      if (auditStatusEl) {
        auditStatusEl.textContent = isBlocked
          ? "Fail-closed rejection logged before execution"
          : "Fail-closed audit write confirmed before execution";
        auditStatusEl.classList.toggle("ok", !isBlocked);
        auditStatusEl.classList.toggle("bad", isBlocked);
      }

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
        if (lbl) lbl.textContent = wsActiveTab === "blocked" ? "Checking gate..." : "Executing...";
        setTimeout(function () {
          wsRunning = false;
          wsRunBtn.disabled = false;
          if (lbl) lbl.textContent = "Run";
          syncWorkspace();
        }, 160);
      });
    }

    var wsExportBtn = root.querySelector("[data-ws-export]");
    if (wsExportBtn) {
      wsExportBtn.addEventListener("click", function () {
        var lbl = wsExportBtn.querySelector("[data-ws-export-label]");
        if (lbl) lbl.textContent = "Exported";
        setTimeout(function () {
          if (lbl) lbl.textContent = "Export";
        }, 1800);
      });
    }

    // 2. Governance Lifecycle Stepper
    var activeStep = 1;
    function syncStep() {
      root.querySelectorAll("[data-lifecycle-step]").forEach(function (card) {
        var isCurrent = Number(card.getAttribute("data-lifecycle-step")) === activeStep;
        card.classList.toggle("active", isCurrent);
        card.setAttribute("aria-selected", isCurrent ? "true" : "false");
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
      card.addEventListener("keydown", function (e) {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          activeStep = Number(card.getAttribute("data-lifecycle-step")) || 1;
          syncStep();
        }
      });
    });
    var prevStepBtn = root.querySelector("[data-lifecycle-prev]");
    var nextStepBtn = root.querySelector("[data-lifecycle-next]");
    if (prevStepBtn) prevStepBtn.addEventListener("click", function () { if (activeStep > 1) { activeStep--; syncStep(); } });
    if (nextStepBtn) nextStepBtn.addEventListener("click", function () { if (activeStep < 4) { activeStep++; syncStep(); } });

    // 3. Masking Lab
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

    // 4. Persona Tabs
    var personas = ["developers", "qa", "admins", "auditors"];
    var activePersona = "developers";
    function syncPersona() {
      root.querySelectorAll("[data-persona-tab]").forEach(function (tab) {
        var isCurrent = tab.getAttribute("data-persona-tab") === activePersona;
        tab.classList.toggle("active", isCurrent);
        tab.setAttribute("aria-selected", isCurrent ? "true" : "false");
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
      tab.addEventListener("keydown", function (e) {
        if (e.key === "Enter" || e.key === " ") {
          e.preventDefault();
          activePersona = tab.getAttribute("data-persona-tab") || "developers";
          syncPersona();
        }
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
