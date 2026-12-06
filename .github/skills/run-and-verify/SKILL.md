---
name: run-and-verify
description: "Build, test, run and browser-verify the Query Gate app. Use when asked to run the project, build, run tests, start the site, check a UI change in a browser, or when dotnet build fails with a locked DbAccessManager.exe or the site will not load."
---

# Run and verify Query Gate

.NET 10 Blazor Server app. Project: `DbAccessManager.csproj`. Tests: `tests\DbAccessManager.Tests`.

## Commands (PowerShell, no `&&`)

| Goal                   | Command                                   |
| ---------------------- | ----------------------------------------- |
| Build                  | `dotnet build DbAccessManager.csproj`     |
| Tests                  | `dotnet test tests\DbAccessManager.Tests` |
| Playwright tour test   | `cd tests` then `npm test`                |
| Playwright workspace   | `cd tests` then `npm run test:workspace`  |
| Run (http, port 5175)  | `dotnet run`                              |
| Run (https, port 7245) | `dotnet run --launch-profile https`       |

## Playwright E2E tests

Browser tests in `tests/e2e/` use `playwright` with `node --test` (not `@playwright/test`). One-time setup in `tests/`: `npm install` then `npx playwright install chromium`.

- `tests/e2e/tour.test.cjs`: standalone, no server or Docker required (`node --test e2e/tour.test.cjs`).
- `tests/e2e/query-workspace.test.cjs`: runs via `tests/DbAccessManager.E2EHarness` (`npm run test:workspace`, requires Docker for 5 Testcontainers; pass `-- --strict-docker` to fail when Docker is unavailable).
- `tests/e2e/browser.test.cjs`: smoke tests against a running app; defaults `QUERY_GATE_URL` to `http://localhost:5176` (set `QUERY_GATE_URL=http://localhost:5175` when running `dotnet run`).
- **Headed mode (watch mode)**: normal test runs always use `headless: true` and `slowMo: 0`. Use `npm run test:tour:watch`, `npm run test:workspace:watch`, `npm run test:e2e:watch`, or `npm run test:browser:watch` to run sequentially (`--test-concurrency=1`) with `headless: false` and `slowMo: 500` ms. Override delay with `-- --slow-mo <ms>` (for example `npm run test:e2e:watch -- --slow-mo 250`), pass `--headed --slow-mo <ms>` to `DbAccessManager.E2EHarness`, or set `HEADED=1 SLOW_MO=<ms>` with `node --test`.

## Procedure

1. Check for a running app first: `Get-Process DbAccessManager`. A running app locks `bin\Debug\net10.0\DbAccessManager.exe` and `dotnet build` / `dotnet test` fail with MSB3027. Ask the user to stop it, or build to another folder: `dotnet build DbAccessManager.csproj -o <scratch-folder>`.
2. Build, then run the tests. The expected baseline is 0 errors and all tests passing.
3. To verify UI in a browser, run a scratch copy on another port so the user's instance is untouched:
   `$env:ASPNETCORE_ENVIRONMENT='Development'; $env:ASPNETCORE_URLS='http://localhost:5199'; Start-Process dotnet -ArgumentList "<scratch-folder>\DbAccessManager.dll" -WorkingDirectory <repo> -WindowStyle Hidden`
   Wait about 15 seconds. Static assets are fingerprinted, so rebuild and restart after any CSS or JS edit.
4. Never write the user's password into files. If they offer login credentials for testing, use them only in the browser session.
5. After testing, stop the scratch process by port (`Get-NetTCPConnection -LocalPort 5199`, then `Stop-Process -Id`) and delete the scratch folder and logs.

## Troubleshooting

- `object already exists` on startup: the database has tables from older migrations. See the `ef-migrations` skill.
- SQL certificate error: add `TrustServerCertificate=True` to the connection string.
- Site not loading on 7245: the default profile is http on 5175. Use `--launch-profile https`.
- Crash at startup: the application PostgreSQL database is unreachable (VPN or network). Check with `Test-NetConnection <host> -Port 5432` or `nc -zv <host> 5432`.
- Errors are written to the `AppLogs` table and actions to `AuditLogs`. `psql` or `sqlcmd` can read them depending on the database.
- Settings and Query pages once failed only on the first render. See the `blazor-page-conventions` skill.
