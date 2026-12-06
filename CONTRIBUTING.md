# Contributing to Query Gate

Issues, documentation improvements and code contributions are welcome. Before starting a large change, open an [issue](https://github.com/arjunreddy-001/query-gate/issues) to describe the problem and proposed approach.

## Set up locally

1. Install the .NET 10 SDK and make a PostgreSQL instance available for the application database. Use an isolated development database, not production data.
2. Clone the repository and configure the application database connection and bootstrap administrator as described in the [README](./README.md). Keep connection strings, credentials and keys out of commits.
3. Apply migrations and run the application using the instructions in the README. See the [deployment guide](./docs/DEPLOYMENT.md) for additional configuration and hosting details.

## Make a change

1. Create a branch for your change. Keep changes focused and update relevant documentation and tests.
2. Build and run the tests:

   ```bash
   dotnet build DbAccessManager.csproj
   dotnet test tests/DbAccessManager.Tests/DbAccessManager.Tests.csproj
   ```

3. Open a pull request describing the change, how to verify it and any configuration or migration implications. Include screenshots for relevant UI changes, using only fictional or sanitized data.

## Playwright E2E tests

Browser tests in `tests/e2e/` use the `playwright` Node package with Node's built-in test runner (`node --test`), not `@playwright/test`.

### Prerequisites

Install the Node dependencies and Chromium browser once inside `tests/`:

```bash
cd tests
npm install
npx playwright install chromium
```

### Test suites

1. **Tour UI test** (`tests/e2e/tour.test.cjs`, no running server or Docker required):

   ```bash
   cd tests
   npm test
   # Or run only the Playwright tour test:
   node --test e2e/tour.test.cjs
   ```

2. **Query Workspace E2E suite** (`tests/e2e/query-workspace.test.cjs`, requires Docker):

   Orchestrated by `tests/DbAccessManager.E2EHarness`, which builds the app into a temporary directory, starts 5 Testcontainers (App PostgreSQL plus PostgreSQL, MySQL, MariaDB, and SQL Server targets), seeds data, starts the app, and executes the Playwright suite:

   ```bash
   cd tests
   npm run test:workspace
   # Pass --strict-docker to fail instead of skipping when Docker is unavailable:
   npm run test:workspace -- --strict-docker
   ```

   To run `node --test e2e/query-workspace.test.cjs` directly against an already-seeded instance, set `QUERY_GATE_URL`, `E2E_ADMIN_EMAIL`, `E2E_ADMIN_PASSWORD`, `E2E_ANALYST_EMAIL`, and `E2E_ANALYST_PASSWORD`.

3. **General browser smoke suite** (`tests/e2e/browser.test.cjs`, requires a running app):

   Defaults `QUERY_GATE_URL` to `http://localhost:5176`. When running the app via `dotnet run` (port `5175` by default), override `QUERY_GATE_URL`:

   ```bash
   cd tests
   QUERY_GATE_URL=http://localhost:5175 node --test e2e/browser.test.cjs
   ```

### Running in headed mode (watch mode)

Normal test commands (`npm run test:tour`, `npm run test:workspace`, `npm run test:e2e`, `npm run test:browser`, and direct `node --test` runs) always run with `headless: true` and `slowMo: 0`.

To open a visible browser window and watch actions step by step (default `headless: false`, `slowMo: 500` ms, sequential `--test-concurrency=1` execution):

```bash
cd tests
npm run test:tour:watch
npm run test:workspace:watch
npm run test:e2e:watch
QUERY_GATE_URL=http://localhost:5175 npm run test:browser:watch
```

To configure a custom `slowMo` delay in milliseconds (for example `250` or `1000`):

```bash
cd tests
npm run test:e2e:watch -- --slow-mo 250
# Or via flags / environment variables:
npm run test:e2e -- --headed --slow-mo 1000
HEADED=1 SLOW_MO=250 node --test e2e/browser.test.cjs
```

When reporting a problem, include reproduction steps and relevant environment details. Remove secrets and sensitive data from logs and screenshots.
