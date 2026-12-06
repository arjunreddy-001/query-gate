const test = require("node:test");
const assert = require("node:assert/strict");
const { launchBrowser } = require("./launch.cjs");

const BASE_URL = process.env.QUERY_GATE_URL || "http://127.0.0.1:5176";
const ADMIN_EMAIL = process.env.E2E_ADMIN_EMAIL || "e2e-admin@querygate.test";
const ADMIN_PASSWORD = process.env.E2E_ADMIN_PASSWORD || "E2eAdmin!Pass1234";
const ANALYST_EMAIL =
  process.env.E2E_ANALYST_EMAIL || "e2e-analyst@querygate.test";
const ANALYST_PASSWORD =
  process.env.E2E_ANALYST_PASSWORD || "E2eAnalyst!Pass1234";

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
}

async function openQueryWorkspace(page) {
  await page.goto(`${BASE_URL}/query`, {
    waitUntil: "domcontentloaded",
    timeout: 20000,
  });
  await page
    .locator(".db-selector-btn")
    .waitFor({ state: "visible", timeout: 20000 });
  await page.waitForFunction(
    () =>
      typeof window.dbam?.editorGet === "function" &&
      window.dbam.editorGet("main") !== undefined,
    { timeout: 20000 },
  );
}

async function selectDatabase(page, dbName) {
  await page.locator(".db-selector-btn").click();
  const item = page.locator(".db-selector-item", { hasText: dbName }).first();
  await item.waitFor({ state: "visible", timeout: 10000 });
  await item.click();
  await page
    .locator(".db-selector-btn .db-name", { hasText: dbName })
    .waitFor({ state: "visible", timeout: 10000 });
}

async function setSqlAndRun(page, sql) {
  const toasts = page.locator(".toast-close");
  while ((await toasts.count()) > 0) {
    await toasts
      .first()
      .click()
      .catch(() => {});
  }
  await page.evaluate((text) => window.dbam.editorSet("main", text), sql);
  await page
    .locator(".ws-bar-group button", { hasText: "Run" })
    .first()
    .click();
}

async function waitForResultRows(page, expectedCount) {
  await page
    .locator(".results .badge", { hasText: "Success" })
    .waitFor({ state: "visible", timeout: 15000 });
  await page.waitForFunction(
    (count) =>
      document.querySelectorAll("#query-results-table tbody tr td.num")
        .length === count,
    expectedCount,
    { timeout: 15000 },
  );
  return page.locator("#query-results-table tbody tr:has(td.num)");
}

test("Query Workspace E2E across PostgreSQL, MySQL, MariaDB, and SQL Server containers", async (t) => {
  let browser;

  t.before(async () => {
    browser = await launchBrowser();
  });

  t.after(async () => {
    if (browser) await browser.close();
  });

  await t.test(
    "Admin user executes queries, Explain Plan, Dry Run, Impact, Form Mode, and Workspace tools across all 4 engines",
    async () => {
      const context = await browser.newContext({
        viewport: { width: 1400, height: 900 },
        ignoreHTTPSErrors: true,
      });
      const page = await context.newPage();

      try {
        await login(page, ADMIN_EMAIL, ADMIN_PASSWORD);
        await openQueryWorkspace(page);

        // 1. Switch across all 4 containerized engines and run JOIN / aggregate queries
        const engines = [
          {
            name: "E2E-Postgres",
            sql: "SELECT c.full_name, COUNT(o.id) AS order_count, SUM(o.amount) AS total_spend FROM customers c JOIN orders o ON o.customer_id = c.id GROUP BY c.full_name ORDER BY total_spend DESC;",
          },
          {
            name: "E2E-MySQL",
            sql: "SELECT c.full_name, COUNT(o.id) AS order_count, SUM(o.amount) AS total_spend FROM customers c JOIN orders o ON o.customer_id = c.id GROUP BY c.full_name ORDER BY total_spend DESC;",
          },
          {
            name: "E2E-MariaDB",
            sql: "SELECT c.full_name, COUNT(o.id) AS order_count, SUM(o.amount) AS total_spend FROM customers c JOIN orders o ON o.customer_id = c.id GROUP BY c.full_name ORDER BY total_spend DESC;",
          },
          {
            name: "E2E-SqlServer",
            sql: "SELECT TOP 3 c.full_name, COUNT(o.id) AS order_count, SUM(o.amount) AS total_spend FROM dbo.customers c JOIN dbo.orders o ON o.customer_id = c.id GROUP BY c.full_name ORDER BY total_spend DESC;",
          },
        ];

        for (const eng of engines) {
          await selectDatabase(page, eng.name);
          await setSqlAndRun(page, eng.sql);
          const rows = await waitForResultRows(page, 3);
          const firstCell = await rows.first().innerText();
          assert.ok(
            firstCell.includes("Bob Smith"),
            `Expected Bob Smith top spender in ${eng.name}, got: ${firstCell}`,
          );
        }

        // 2. Results grid filter & sort on E2E-Postgres
        await selectDatabase(page, "E2E-Postgres");
        await setSqlAndRun(
          page,
          "SELECT id, full_name, salary FROM customers ORDER BY id;",
        );
        await waitForResultRows(page, 3);

        const filterBox = page.locator("input[placeholder='Filter rows…']");
        await filterBox.fill("Carol");
        await waitForResultRows(page, 1);
        await filterBox.fill("");
        await waitForResultRows(page, 3);

        // 3. Explain Plan
        await page.evaluate(
          (sql) => window.dbam.editorSet("main", sql),
          "SELECT c.full_name, o.amount FROM customers c JOIN orders o ON o.customer_id = c.id;",
        );
        await page
          .locator(".ws-bar-group button", { hasText: "Explain" })
          .first()
          .click();
        await page
          .locator(".plan-container")
          .waitFor({ state: "visible", timeout: 15000 });
        const planText = await page.locator(".plan-container").innerText();
        assert.ok(
          planText.toLowerCase().includes("estimated subtree cost"),
          `Expected execution plan cost summary, got: ${planText}`,
        );

        // 4. Dry-Run DML rollback verification
        const dryRunChip = page.locator("label.chip-warn", {
          hasText: "Dry run",
        });
        await dryRunChip.click();
        await setSqlAndRun(
          page,
          "UPDATE scratch_writes SET counter = 999 WHERE label = 'seed-row-1';",
        );
        await page
          .locator(".results .badge", { hasText: "Success" })
          .waitFor({ state: "visible", timeout: 15000 });
        await page
          .locator(".results .actions button", { hasText: "Messages" })
          .click();
        const msgsText = await page.locator(".results").innerText();
        assert.ok(
          msgsText.toLowerCase().includes("rolled back"),
          "Expected dry-run rollback message",
        );
        await dryRunChip.click();

        // Verify counter is still 10
        await setSqlAndRun(
          page,
          "SELECT counter FROM scratch_writes WHERE label = 'seed-row-1';",
        );
        const counterRows = await waitForResultRows(page, 1);
        const counterVal = await counterRows.first().innerText();
        assert.ok(
          counterVal.includes("10"),
          "Expected seed-row-1 counter to remain 10 after Dry Run",
        );

        // 5. Impact Assessment modal -> Run as Dry-Run Instead
        await setSqlAndRun(
          page,
          "UPDATE scratch_writes SET counter = 888 WHERE label = 'seed-row-1';",
        );
        await page
          .locator(".modal-head", { hasText: "Execution Impact Assessment" })
          .waitFor({ state: "visible", timeout: 15000 });
        await page
          .locator(".modal-foot button", { hasText: "Run as Dry-Run Instead" })
          .click();
        await page
          .locator(".results .badge", { hasText: "Success" })
          .waitFor({ state: "visible", timeout: 15000 });

        // Turn off Dry run (activated by "Run as Dry-Run Instead")
        await dryRunChip.click();

        // 6. Production Safeguard modal on E2E-SqlServer
        await selectDatabase(page, "E2E-SqlServer");
        await page
          .locator(".prod-safeguard-banner")
          .waitFor({ state: "visible", timeout: 10000 });
        await page
          .locator(".prod-watermark-overlay")
          .waitFor({ state: "visible", timeout: 10000 });

        // Toggle off Impact chip so Production Safeguard modal triggers directly
        await page.locator("button.chip-toggle", { hasText: "Impact" }).click();
        await setSqlAndRun(
          page,
          "UPDATE dbo.scratch_writes SET counter = 777 WHERE label = 'seed-row-1';",
        );
        await page
          .locator(".modal-head", {
            hasText: "Production Safeguard: Destructive Action",
          })
          .waitFor({ state: "visible", timeout: 10000 });
        const confirmBtn = page.locator(".modal-foot button", {
          hasText: "Confirm & Execute",
        });
        assert.equal(
          await confirmBtn.isDisabled(),
          true,
          "Confirm button must remain disabled before typing database name",
        );
        await page
          .locator(".modal-foot button", { hasText: "Run as Dry-Run Instead" })
          .click();
        await page
          .locator(".results .badge", { hasText: "Success" })
          .waitFor({ state: "visible", timeout: 15000 });

        // 7. Form Mode parameterized query on E2E-Postgres
        await dryRunChip.click();
        await selectDatabase(page, "E2E-Postgres");
        await page.evaluate(
          (sql) => window.dbam.editorSet("main", sql),
          "SELECT id, status, amount FROM orders WHERE status = :status ORDER BY id;",
        );
        await page
          .locator(".ws-bar-group button", { hasText: "Form" })
          .first()
          .click();
        await page
          .locator(".form-mode-view")
          .waitFor({ state: "visible", timeout: 10000 });
        await page.locator(".form-mode-field input").first().fill("paid");
        await page
          .locator(".form-mode-head button", { hasText: "Run Form" })
          .click();
        await waitForResultRows(page, 2);

        // Exit Form Mode back to SQL editor
        await page
          .locator(".form-mode-head button", { hasText: "Edit SQL" })
          .click();
        await page
          .locator("#sql-editor")
          .waitFor({ state: "visible", timeout: 10000 });

        // 8. Save Query, Saved tab, History tab, Index Advisor, ER Diagram
        await page
          .locator("button[aria-label='Save to query library']")
          .click();
        await page
          .locator(".modal-head", { hasText: "Save query" })
          .waitFor({ state: "visible", timeout: 10000 });
        await page
          .locator(".modal-body input[maxlength='120']")
          .fill("E2E Paid Orders");
        await page.locator(".modal-foot button", { hasText: /^Save$/ }).click();

        await page
          .locator("#workspace-panel .tab", { hasText: "Saved" })
          .click();
        await page
          .locator("#workspace-panel .tree-item", {
            hasText: "E2E Paid Orders",
          })
          .waitFor({ state: "visible", timeout: 10000 });

        await page
          .locator("#workspace-panel .tab", { hasText: "History" })
          .click();
        await page
          .locator("#workspace-panel .tree-item", { hasText: "SELECT" })
          .first()
          .waitFor({ state: "visible", timeout: 10000 });

        await page
          .locator("#workspace-panel .tab", { hasText: "Objects" })
          .click();
        const directIndexesBtn = page.locator("button.oe-tool-indexes");
        if (await directIndexesBtn.isVisible()) {
          await directIndexesBtn.click();
        } else {
          await page
            .locator("button[aria-label='More explorer actions']")
            .click();
          await page.locator(".oe-menu-indexes").click();
        }
        await page
          .locator(".modal-head", { hasText: "Indexes & Performance Advisor" })
          .waitFor({ state: "visible", timeout: 10000 });
        await page
          .locator(".modal-foot button", { hasText: /^Close$/ })
          .click();

        const directErBtn = page.locator("button.oe-tool-er");
        if (await directErBtn.isVisible()) {
          await directErBtn.click();
        } else {
          await page
            .locator("button[aria-label='More explorer actions']")
            .click();
          await page.locator(".oe-menu-er").click();
        }
        await page
          .locator(".er-modal")
          .waitFor({ state: "visible", timeout: 10000 });
        await page.locator(".er-modal button[title='Close']").click();

        // 9. Security Gate denial & multi-line ErrorLine display
        await setSqlAndRun(page, "DROP USER evil_actor;");
        await page
          .locator(".results .badge", { hasText: "Denied" })
          .waitFor({ state: "visible", timeout: 15000 });
        assert.ok(
          (await page.locator(".results .alert.bad").innerText()).length > 0,
        );

        await setSqlAndRun(
          page,
          "SELECT id\nFROM customers\nWHERE missing_column = 1;",
        );
        await page
          .locator(".results .badge", { hasText: "Error" })
          .waitFor({ state: "visible", timeout: 15000 });
        const errBanner = await page.locator(".results .alert.bad").innerText();
        assert.ok(
          errBanner.includes("(line 3)"),
          `Expected (line 3) in error banner, got: ${errBanner}`,
        );
      } finally {
        await context.close();
      }
    },
  );

  await t.test(
    "Analyst user without UNMASK sees redacted PII columns across engines",
    async () => {
      const context = await browser.newContext({
        viewport: { width: 1400, height: 900 },
        ignoreHTTPSErrors: true,
      });
      const page = await context.newPage();

      try {
        await login(page, ANALYST_EMAIL, ANALYST_PASSWORD);
        await openQueryWorkspace(page);

        for (const dbName of ["E2E-Postgres", "E2E-MySQL"]) {
          await selectDatabase(page, dbName);
          await setSqlAndRun(
            page,
            "SELECT full_name, email, phone, ssn, credit_card FROM customers ORDER BY id;",
          );
          await waitForResultRows(page, 3);

          await page
            .locator(".ws-status", { hasText: "Masked" })
            .waitFor({ state: "visible", timeout: 10000 });
          const tableText = await page
            .locator("#query-results-table")
            .innerText();
          assert.ok(
            !tableText.includes("alice.johnson@example.com"),
            `Plaintext email must be masked in ${dbName}`,
          );
          assert.ok(
            !tableText.includes("4111-1111-1111-4242"),
            `Plaintext credit card must be masked in ${dbName}`,
          );
        }
      } finally {
        await context.close();
      }
    },
  );
});
