const test = require("node:test");
const assert = require("node:assert/strict");
const { launchBrowser } = require("./launch.cjs");

const BASE_URL = process.env.QUERY_GATE_URL || "http://127.0.0.1:5176";
const ADMIN_EMAIL = process.env.E2E_ADMIN_EMAIL || "e2e-admin@querygate.test";
const ADMIN_PASSWORD =
  process.env.E2E_ADMIN_PASSWORD || "E2eAdmin!Pass1234";

async function login(page, email, password) {
  await page.goto(`${BASE_URL}/Account/Login`, {
    waitUntil: "domcontentloaded",
    timeout: 20000,
  });
  await page.locator("#email").fill(email);
  await page.locator("#password").fill(password);
  await Promise.all([
    page.waitForURL((url) => !url.pathname.includes("/Account/Login"), {
      timeout: 20000,
    }),
    page.locator("button[type='submit'].btn-primary").click(),
  ]);
  await page
    .locator(".dashboard-db-card")
    .waitFor({ state: "visible", timeout: 20000 });
}

async function replayTourFromMenu(page) {
  const isMobileNavOpen = await page.evaluate(
    () => document.documentElement.getAttribute("data-mobile-nav") === "open",
  );
  if (isMobileNavOpen) {
    await page.locator(".mobile-nav-close[data-mobile-nav-close]").click();
    await page.waitForFunction(
      () => document.documentElement.getAttribute("data-mobile-nav") !== "open",
      { timeout: 5000 },
    );
  }
  await page.locator("details.topbar-user summary").click();
  const tourLink = page.locator("details.topbar-user a[href*='tour=1']");
  await tourLink.waitFor({ state: "visible", timeout: 10000 });
  await tourLink.click();
  await page
    .locator(".driver-popover-title")
    .getByText("Welcome to Query Gate", { exact: true })
    .waitFor({ state: "visible", timeout: 15000 });
}

async function runTourStepThrough(page, mobile, expectAutoStart) {
  const title = page.locator(".driver-popover-title");
  const next = page.locator(".driver-popover-next-btn");
  const prev = page.locator(".driver-popover-prev-btn");
  const closeBtn = page.locator(".driver-popover-close-btn");

  if (expectAutoStart) {
    await title
      .getByText("Welcome to Query Gate", { exact: true })
      .waitFor({ state: "visible", timeout: 20000 });
  } else {
    const autoStarted = await title
      .waitFor({ state: "visible", timeout: 4000 })
      .then(() => true)
      .catch(() => false);
    if (!autoStarted) {
      await replayTourFromMenu(page);
    }
  }

  for (const expected of [
    "Welcome to Query Gate",
    "Your navigation",
    "Your databases",
    "Make it yours",
    "Jump anywhere",
  ]) {
    await title.getByText(expected, { exact: true }).waitFor({
      state: "visible",
      timeout: 10000,
    });
    if (expected === "Make it yours") {
      const beforeTheme = await page.evaluate(() =>
        document.documentElement.getAttribute("data-theme"),
      );
      await page.locator("[data-theme-toggle]").click();
      await page.waitForFunction(
        (prevTheme) =>
          document.documentElement.getAttribute("data-theme") !== prevTheme,
        beforeTheme,
        { timeout: 5000 },
      );
      assert.equal(await title.innerText(), "Make it yours");
    }
    await next.click();
  }

  const sidebarTitle = mobile ? "Open the sidebar" : "Pin the sidebar";
  await title
    .getByText(sidebarTitle, { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  assert.equal(
    await page.locator(".driver-popover-progress-text").innerText(),
    "6 of 8",
  );
  assert.equal(await next.isVisible(), false);
  await page.keyboard.press("ArrowRight");
  assert.equal(await title.innerText(), sidebarTitle);

  await page
    .locator(mobile ? "[data-mobile-nav-toggle]" : "[data-nav-toggle]")
    .click();
  if (mobile) {
    await page.waitForFunction(
      () => document.documentElement.getAttribute("data-mobile-nav") === "open",
      { timeout: 5000 },
    );
  } else {
    await page.waitForFunction(
      () => document.documentElement.getAttribute("data-nav") === "pinned",
      { timeout: 5000 },
    );
  }

  await title
    .getByText("Administration", { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  assert.equal(await next.isVisible(), false);

  await page.locator("[data-nav-group-toggle]").first().click();
  await title
    .getByText("You are ready", { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });

  if (mobile) {
    await page.waitForFunction(
      () => document.documentElement.getAttribute("data-mobile-nav") !== "open",
      { timeout: 5000 },
    );
  }

  await prev.click();
  await title
    .getByText("Administration", { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  if (mobile) {
    const mobileOpen = await page.evaluate(
      () => document.documentElement.getAttribute("data-mobile-nav") === "open",
    );
    assert.equal(mobileOpen, true);
  }
  assert.equal(await next.isVisible(), true);

  await prev.click();
  await title
    .getByText(sidebarTitle, { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  assert.equal(await next.isVisible(), true);

  await closeBtn.click();
  await title.waitFor({ state: "hidden", timeout: 10000 });
  await page.waitForFunction(
    () => !window.location.search.includes("tour=1"),
    null,
    { timeout: 10000 },
  );

  if (expectAutoStart) {
    await page.reload({ waitUntil: "domcontentloaded", timeout: 20000 });
    await page
      .locator(".dashboard-db-card")
      .waitFor({ state: "visible", timeout: 20000 });
    await page.waitForTimeout(1200);
    assert.equal(
      await title.count(),
      0,
      "Completed tour must not auto-start after reload",
    );
  }

  await replayTourFromMenu(page);
  for (const expected of [
    "Welcome to Query Gate",
    "Your navigation",
    "Your databases",
    "Make it yours",
    "Jump anywhere",
  ]) {
    await title.getByText(expected, { exact: true }).waitFor({
      state: "visible",
      timeout: 10000,
    });
    await next.click();
  }

  await title
    .getByText(sidebarTitle, { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  if (await next.isVisible()) {
    await next.click();
  } else {
    await page
      .locator(mobile ? "[data-mobile-nav-toggle]" : "[data-nav-toggle]")
      .click();
  }

  await title
    .getByText("Administration", { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });
  if (await next.isVisible()) {
    await next.click();
  } else {
    await page.locator("[data-nav-group-toggle]").first().click();
  }

  await title
    .getByText("You are ready", { exact: true })
    .waitFor({ state: "visible", timeout: 10000 });

  const finishCta = page.locator(".hero-actions a.btn-primary");
  await finishCta.waitFor({ state: "visible", timeout: 10000 });
  await Promise.all([
    page.waitForURL(
      (url) =>
        url.pathname.endsWith("/query") || url.pathname.endsWith("/access"),
      { timeout: 20000 },
    ),
    finishCta.click(),
  ]);
  await title.waitFor({ state: "hidden", timeout: 10000 });
}

test("Query Gate product tour works end-to-end on desktop and mobile", async (t) => {
  const browser = await launchBrowser();
  t.after(() => browser.close());

  await t.test("desktop flow", async () => {
    const context = await browser.newContext({
      viewport: { width: 1280, height: 800 },
      ignoreHTTPSErrors: true,
    });
    const page = await context.newPage();
    try {
      await login(page, ADMIN_EMAIL, ADMIN_PASSWORD);
      const isFreshUser = await page
        .locator(".driver-popover-title")
        .waitFor({ state: "visible", timeout: 4000 })
        .then(() => true)
        .catch(() => false);
      await runTourStepThrough(page, false, isFreshUser);
    } finally {
      await context.close();
    }
  });

  await t.test("mobile flow", async () => {
    const context = await browser.newContext({
      viewport: { width: 390, height: 800 },
      ignoreHTTPSErrors: true,
    });
    const page = await context.newPage();
    try {
      await login(page, ADMIN_EMAIL, ADMIN_PASSWORD);
      await runTourStepThrough(page, true, false);
    } finally {
      await context.close();
    }
  });
});
