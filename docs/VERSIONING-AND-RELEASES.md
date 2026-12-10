# Versioning and Automatic Releases

Query Gate uses Semantic Versioning (`MAJOR.MINOR.PATCH`) automated with **Release Please** and GitHub Actions, publishing multi-architecture container images (`linux/amd64` and `linux/arm64`) to GitHub Container Registry (`ghcr.io/arjunreddy-001/query-gate`).

## 1. Version Sources of Truth

| Component | Location | Purpose |
| --- | --- | --- |
| Release manifest | `.release-please-manifest.json` | Tracks the current released version (initialized at `0.1.0`) |
| Release config | `release-please-config.json` | Configures changelog generation and `.csproj` XML updates |
| .NET project | `DbAccessManager.csproj` (`<Version>`) | Embedded into `DbAccessManager.dll` as `AssemblyInformationalVersion` |
| Container image | `Dockerfile` (`APP_VERSION`, `GIT_SHA`) | Passed during Docker build and surfaced in `/platform/settings?tab=updates` |

At runtime, `AppVersionInfo` reads `AssemblyInformationalVersionAttribute` so the running application always knows its exact `Version` and short `CommitSha`.

## 2. How Automatic Versioning Works

Versioning is driven by **Conventional Commits** merged into `main`:

| Commit Prefix | Version Bump | Example |
| --- | --- | --- |
| `fix:` | Patch (`0.1.0` to `0.1.1`) | `fix: prevent stale maintenance banner on reconnect` |
| `feat:` | Minor (`0.1.0` to `0.2.0`) | `feat: add scheduled in-app updates for SuperAdmin` |
| `feat!:` or `BREAKING CHANGE:` | Minor while `0.x`, Major once `>= 1.0.0` | `feat!: drop legacy v0 API routes` |
| `chore:`, `docs:`, `test:`, `refactor:` | Included in changelog without forcing a bump | `docs: document automatic versioning` |

### Automated Release Flow

1. Developers merge PRs or push commits using Conventional Commits to `main`.
2. `.github/workflows/release.yml` runs `googleapis/release-please-action` on every push to `main`.
3. Release Please automatically opens (or updates) a **Release PR** that:
   - Computes the next SemVer number from commits since the last tag.
   - Updates `CHANGELOG.md`, `.release-please-manifest.json`, and `<Version>` in `DbAccessManager.csproj`.
4. When a maintainer merges the **Release PR**, Release Please:
   - Creates the Git tag `vX.Y.Z`.
   - Publishes a GitHub Release with generated release notes.
5. In the same workflow run, the `publish-images` job builds and pushes multi-arch Docker images to:
   - `ghcr.io/arjunreddy-001/query-gate:X.Y.Z`, `:X.Y`, `:X`, and `:latest`
   - `ghcr.io/arjunreddy-001/query-gate-updater:X.Y.Z`, `:X.Y`, and `:latest`
6. Running Query Gate instances check the GitHub Releases API in `/platform/settings?tab=updates` and immediately see newer upgrade releases and release notes.

## 3. Initial Public Registry Setup (One-Time)

After the first release workflow publishes packages to GitHub Container Registry:

1. Open GitHub -> **Packages** for `arjunreddy-001`.
2. Select `query-gate` -> **Package settings** -> **Change visibility** -> **Public**.
3. Repeat for `query-gate-updater` so single-command VPS installs and in-app updates can pull images without a GitHub token.

## 4. Manual or Hotfix Releases

If you need to rebuild or publish a specific version manually without waiting for a Release PR:

1. **Via GitHub Actions UI**: Open **Actions -> Release -> Run workflow**, optionally enter the version (without leading `v`, for example `0.1.1`), and click **Run workflow**.
2. **Via Git Tag**:
   ```bash
   git tag -a v0.1.1 -m "Release v0.1.1"
   git push origin v0.1.1
   ```
   Pushing any `v*` tag triggers `publish-images` directly in `.github/workflows/release.yml`.

## 5. Moving from 0.x to 1.0.0

When Query Gate is ready for `1.0.0`, either:
- Add `Release-As: 1.0.0` in a commit footer (on an empty or feature commit) to tell Release Please to open a `1.0.0` Release PR, or
- Update `.release-please-manifest.json` and `DbAccessManager.csproj` to `1.0.0` alongside `"bump-minor-pre-major": false` in `release-please-config.json`.
