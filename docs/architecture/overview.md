# Architecture Overview — `fixportal-ci-backend`

> Derived from the knowledge graphs in `graphify-out/` (agent graph) and
> `.understand-anything/` (human graph). Both are regenerable build artifacts
> (`/graphify --update`, `/understand`) and are git-ignored. This document is the
> hand-curated reading of what those graphs surface — the *intent* and the
> *load-bearing seams*, not a file-by-file inventory.

## What this is

The backend for an **org-wide** CI/CD status board. Point it at a
GitHub org and it auto-discovers non-archived repositories and workflows,
optionally narrows the sweep by repository-name or GitHub-topic filters, polls
the GitHub Actions API **server-side** with a GitHub App installation token or a
fine-grained PAT, and exposes one
snapshot of build / deploy / package / PR / code-metrics signals over
`GET /api/dashboard/snapshot`. That anonymous endpoint is the public projection;
the private admin and IDE contracts are separately authenticated. A single deployable ASP.NET Core **minimal API**
on .NET 10, **no database** — all state is an in-memory snapshot with a
last-known-good file backstop. The board UI is a separate project, the open-source
`@fix-portal/ci-frontend`. The container image carries a published copy of it and
serves it from the same origin as the API. Any other client can still fetch the
public snapshot cross-origin.

## The spine (data flow)

```
GitHub API  (App installation token or fine-grained PAT)
        │  poll / clone
        ▼
  Integrations/GitHub/GitHubOrgClient ...... the single upstream gateway
        │   repos · workflows · runs · jobs · merged PRs
        │   wrapped by the rate-limit-conservation layer:
        │     GitHubETagStore (conditional GET / If-None-Match → 304)
        │     GitHubInventoryCache (TTL repo/workflow inventory, single-flight)
        │     PerRepoCache (per-repo enrichment results)
        ▼
  Dashboard/HostedServices/*  ............... background workers, independent cadences
        DashboardRefreshWorker (a BackgroundService, not an enrichment worker)
                                     20s  → DashboardRefreshService builds snapshot + 24h CI trend
        RepoEnrichmentWorker<T> (abstract base of the five below)
          ├─ MetricsEnrichmentWorker     12h  → LizardScanner (NLOC / cyclomatic complexity)
          ├─ MergedPrEnrichmentWorker    150s → org's most-recently-merged PR
          ├─ JobLaneEnrichmentWorker     150s → named lanes (Deploys / Packages) from matching jobs
          ├─ ReviewSignalEnrichmentWorker 150s → incremental PR reviewer/scanning signals
          └─ MergeStateEnrichmentWorker  120s → GitHub merge verdicts for open PRs
        │   write_to
        ▼
  Dashboard/Services/DashboardSnapshotState  in-memory last-known-good snapshot
        │   .ComputePublicSnapshot() ........ privacy projection — excludes private repos
        ▼
  Dashboard/Endpoints/DashboardEndpoints ... public/private snapshots, admin rebase merge, health
        │   POST /api/dashboard/merge → allow-listed GitHub rebase merge
  Ide/IdeEndpoints ........................ authenticated IDE v1 snapshot + diagnosis
  Hosting/BoardUi ......................... the board's files, for every non-API path
        ▼
  board UI ................................. same origin as the API
  other snapshot consumers ................. fetch the public snapshot cross-origin (CORS)
```

Persistence runs alongside the in-memory state:
`FileDashboardSnapshotStore` implements `IDashboardSnapshotStore`;
`SnapshotRestoreService` (an `IHostedLifecycleService`) **restores the last
snapshot on cold start** and saves on each refresh — so a restart serves stale
data immediately instead of blanking.

## Load-bearing seams (what the graph gets right)

- **`GitHubOrgClient` is the central upstream gateway**: it is the *single*
  gateway to every GitHub Actions API call. Every worker depends on it. It is
  also the largest class; its breadth is a legitimate refactor target, not a
  measurement artifact.
- **The rate-limit-conservation layer is the reason this scales to a whole org.**
  ETag conditional GETs (`GitHubETagStore`) + TTL inventory cache
  (`GitHubInventoryCache`, single-flight so concurrent callers collapse into one
  fetch) + `PerRepoCache`. Without these, polling N repos every 20s would exhaust
  the GitHub rate limit. This is rationale-backed in `operator-handoff.md`.
- **`DashboardSnapshotState` + `ComputePublicSnapshot()` is the trust boundary.**
  The in-memory snapshot holds everything; the public projection strips private
  repos before the anonymous endpoint serves it. Get this projection wrong and
  private repo names leak. It is the security-critical method in the service.
- **The merge endpoint is the sole mutation boundary.** It requires an admin
  credential, accepts only repositories in the current full snapshot, and always
  requests a rebase merge through `GitHubOrgClient`. The GitHub credential's only
  write grant is `Contents`.
- **One check decides who is an admin.** `DashboardEndpoints.IsAdmin` guards both the
  private snapshot and the merge. It accepts the shared key, or a Microsoft access token
  that carries the `access_as_user` scope and whose user holds the `CiAdmin` role. Both
  are optional, and with neither configured it refuses everyone. Authentication only
  identifies the caller, so a bad token on a public route is ignored.
- **Review and merge facts are intentionally separate.** `ReviewSignalEnrichmentWorker`
  is enabled only with a reviewer roster and incrementally refreshes changed PRs;
  `MergeStateEnrichmentWorker`, enabled by default, refreshes GitHub's merge
  verdict for open PRs. `DashboardRefreshService` combines both cached slices with the fresh PR
  list, and removes both review pills and ready-to-merge verdicts when a failed
  refresh republishes last-known-good data.
- **IDE data is a private projection, not an alternate public board.**
  `IdeEndpoints` authenticates `X-CI-IDE-Key` before projecting the snapshot or
  reading a diagnosis. Both routes use `no-store` and vary by that key; the IDE
  snapshot additionally provides an ETag for conditional requests.
- **The enrichment-worker pattern is the extension seam.** `RepoEnrichmentWorker`
  is the abstract base; each cadenced worker refreshes its cached slice on its
  own timer, and the refresh service publishes the combined snapshot. Adding a
  new signal = a new worker, no change to the endpoint contract.
- **Last-known-good is a deliberate resilience choice** — a failed refresh keeps
  the prior snapshot rather than blanking the board. Rationale-backed.

## Structural findings worth recording

- **No import cycles** across the service.
- **`DashboardRefreshService` vs `DashboardRefreshWorker` split**: the *Worker* is
  the timer/lifecycle shell (`BackgroundService`); the *Service* holds the pure
  snapshot-and-trend building logic (`BuildCiTrend`, `BuildSummary`). The trend
  logic is the most heavily tested unit in the codebase — keep it pure.
- **Cross-repo contract:** the `DashboardSnapshot` shape this API emits is the
  same contract any client (e.g. `@fix-portal/ci-frontend`) consumes. The API and
  its UI are coupled through this JSON shape and the board image the `Dockerfile`
  pins by digest. There is no shared package. Treat `DashboardModels.cs` as a published interface.
- **Lizard metrics shell out**: `LizardScanner` runs the external `lizard` tool
  via `ProcessRunner` against shallow clones — the one place the service spawns a
  subprocess and touches the filesystem (`MetricsWorkDirectory`). Slow cadence
  (12h) by design.
- The graphify (agent) graph includes the xUnit test project; this UE (human)
  graph excludes it via `.understandignore`. So graphify surfaces test-only bridge
  handlers (`CountingHandler`, `RecordingHandler`) as high-betweenness nodes —
  those are test scaffolding, not architecture.

## Layers (from the understand-anything graph)

1. **API Layer** — `Program.cs` (composition root: DI wiring, CORS, authentication) + `DashboardEndpoints` + `IdeEndpoints` + `BoardUi`
2. **Background Workers** — `RepoEnrichmentWorker` base + dashboard, metrics, merged-PR, job-lane, review-signal and merge-state workers + `SnapshotRestoreService`
3. **Domain Services** — `DashboardRefreshService`, `DashboardSnapshotState`, `FileDashboardSnapshotStore`/`IDashboardSnapshotStore`, `GitHubInventoryCache`, `PerRepoCache`, `DashboardModels`
4. **External Integrations** — `GitHubOrgClient` + `GitHubETagStore` (GitHub); `LizardScanner` + `ProcessRunner` (Lizard)
5. **Configuration** — strongly-typed Options (`GitHubOptions`, `GitHubAppOptions`, `DashboardOptions`, `JobLaneOptions`, `ReviewSignalsOptions`, `MergeStateOptions`, `AdminOptions`, `EntraOptions`, `IdeIntegrationOptions`) + appsettings + csproj/sln/build props
6. **Infrastructure & CI/CD** — `Dockerfile`, `docker-compose.yml`, `deploy/bicep/main.bicep`, `ci.yml`, `mutation.yml`, `dependabot.yml`, bootstrap/summarize scripts
7. **Documentation** — `README.md`, `operator-handoff.md`, this architecture overview

## Deploy & operations

- **Container:** multi-stage `Dockerfile` (non-root, port 8080) — runs on any
  container platform; only the GitHub credentials + owner are required.
- **Azure:** CI builds the image once on a GitHub-hosted `ubuntu-latest` runner,
  pushes it to GHCR, imports
  that exact commit-tagged image into ACR, then ships `deploy/bicep/main.bicep`
  to **Azure Container Apps** (single always-on
  replica) on every push to `main`. The Bicep template and workflow carry **no**
  subscription / registry / resource identifiers — those come from GitHub repo
  Secrets, so the template is reusable as-is. One-time OIDC bootstrap +
  secret/variable list live in `operator-handoff.md`.
- **CI quality gates:** `ci.yml` (format, build, test, GHCR publish, ACA deploy),
  CodeQL via GitHub's default setup, `mutation.yml` (weekly/manual Stryker
  mutation testing), Dependabot. CI also publishes line and branch coverage as
  a report; it does not enforce a coverage threshold. The suite's adequacy is
  evaluated through behavior-focused tests and mutation results, not a percentage
  alone.

## Where to start reading

`README.md` → `Program.cs` (composition root) → `GitHubOrgClient` (the upstream
gateway) → `DashboardRefreshService` (snapshot + CI trend build) →
`DashboardSnapshotState.ComputePublicSnapshot()` (the trust boundary) →
`DashboardEndpoints` (the contract). The `.understand-anything` dashboard tour
walks this same path in 15 steps.
