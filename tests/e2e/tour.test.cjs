const test = require("node:test");
const assert = require("node:assert/strict");
const path = require("node:path");
const { chromium } = require("playwright");

const root = path.join(__dirname, "../..");
const steps = [
  { title: "Welcome", body: "Welcome" },
  { element: "#app-navigation nav", title: "Navigation", body: "Navigation", kind: "navigation" },
  { element: ".dashboard-db-card", title: "Databases", body: "Databases" },
  { element: "[data-theme-toggle]", title: "Theme", body: "Theme" },
  { element: ".topbar-cmd-btn", title: "Command palette", body: "Command palette" },
  { element: "[data-nav-toggle]", title: "Pin the sidebar", body: "Pin", action: "Pin", kind: "sidebar" },
  { element: "[data-nav-group-toggle]", title: "Administration", body: "Access", action: "Expand", kind: "access" },
  { element: ".hero-actions a", title: "Ready", body: "Ready", action: "Finish", finish: true },
];

test("product tour works with desktop and mobile navigation", async (t) => {
  const browser = await chromium.launch({ headless: true });
  t.after(() => browser.close());

  for (const mobile of [false, true]) {
    await t.test(mobile ? "mobile menu" : "desktop pin", async () => {
      const page = await browser.newPage({ viewport: { width: mobile ? 390 : 1280, height: 800 } });
      try {
        await page.setContent(`
          <style>
            #app-navigation { width: 200px; }
            [data-mobile-nav-toggle] { display: none; }
            @media (max-width: 960px) {
              [data-mobile-nav-toggle] { display: block; }
              #app-navigation { display: none; }
              html[data-mobile-nav="open"] #app-navigation { display: block; }
              [data-nav-toggle] { display: none; }
            }
          </style>
          <button data-mobile-nav-toggle>Menu</button>
          <aside id="app-navigation"><nav><button data-nav-group-toggle>Access</button></nav>
            <button data-nav-toggle>Pin</button></aside>
          <button data-theme-toggle>Theme</button>
          <button class="topbar-cmd-btn">Commands</button>
          <div class="dashboard-db-card">Databases</div>
          <div class="hero-actions"><a href="#query">Open</a></div>
        `);
        await page.addStyleTag({ path: path.join(root, "wwwroot/lib/driver/driver.css") });
        await page.addScriptTag({ path: path.join(root, "wwwroot/lib/driver/driver.js.iife.js") });
        await page.addScriptTag({ path: path.join(root, "wwwroot/js/tour.js") });
        await page.evaluate((tourSteps) => {
          window.completed = 0;
          window.startTour = () => window.dbamTour.start(tourSteps, { invokeMethodAsync: () => { window.completed++; } });
          document.addEventListener("click", (event) => {
            if (event.target.matches("[data-nav-toggle]")) document.documentElement.setAttribute("data-nav", "pinned");
            if (event.target.matches("[data-mobile-nav-toggle]")) document.documentElement.setAttribute("data-mobile-nav", "open");
            if (event.target.matches("[data-nav-group-toggle]")) {
              setTimeout(() => event.target.classList.add("open"), 350);
            }
          });
          window.startTour();
        }, steps);

        const title = page.locator(".driver-popover-title");
        const next = page.locator(".driver-popover-next-btn");
        for (const expected of ["Welcome", "Navigation", "Databases", "Theme", "Command palette"]) {
          await title.getByText(expected, { exact: true }).waitFor();
          if (expected === "Theme") {
            await page.locator("[data-theme-toggle]").click();
            assert.equal(await title.innerText(), "Theme");
          }
          await next.click();
        }
        await title.getByText(mobile ? "Open the sidebar" : "Pin the sidebar", { exact: true }).waitFor();
        assert.equal(await page.locator(".driver-popover-progress-text").innerText(), "6 of 8");
        assert.equal(await next.isVisible(), false);
        await page.keyboard.press("ArrowRight");
        assert.equal(await title.innerText(), mobile ? "Open the sidebar" : "Pin the sidebar");
        await page.locator(mobile ? "[data-mobile-nav-toggle]" : "[data-nav-toggle]").click();
        await title.getByText("Administration", { exact: true }).waitFor();
        assert.equal(await next.isVisible(), false);
        await page.locator("[data-nav-group-toggle]").click();
        await title.getByText("Ready", { exact: true }).waitFor();
        await page.locator(".driver-popover-prev-btn").click();
        await title.getByText("Administration", { exact: true }).waitFor();
        assert.equal(await next.isVisible(), true);
        await page.locator(".driver-popover-prev-btn").click();
        await title.getByText(mobile ? "Open the sidebar" : "Pin the sidebar", { exact: true }).waitFor();
        assert.equal(await next.isVisible(), true);
        await page.locator(".driver-popover-close-btn").click();
        await page.waitForFunction(() => window.completed === 1);
        await page.evaluate(() => window.startTour());
        await title.getByText("Welcome", { exact: true }).waitFor();
        for (const expected of ["Welcome", "Navigation", "Databases", "Theme", "Command palette",
          mobile ? "Open the sidebar" : "Pin the sidebar", "Administration"]) {
          await title.getByText(expected, { exact: true }).waitFor();
          await next.click();
        }
        await title.getByText("Ready", { exact: true }).waitFor();
        await page.locator(".hero-actions a").click();
        await page.waitForFunction(() => window.completed === 2);
      } finally {
        await page.close();
      }
    });
  }
});
