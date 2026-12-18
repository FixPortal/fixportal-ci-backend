![Build](https://github.com/FixPortal/fixportal-ci-backend/actions/workflows/ci.yml/badge.svg)
![License](https://img.shields.io/github/license/FixPortal/fixportal-ci-backend)

# FixPortal CI Dashboard — Backend API

> The backend for an **org-wide GitHub dashboard**. Point it at a
> GitHub org and it auto-discovers repositories and workflows, optionally narrows
> the sweep by repository-name or GitHub-topic filters, polls the GitHub Actions
> API server-side, and exposes a single snapshot of build, deploy, package, PR,
> and code-metrics signals over `GET /api/dashboard/snapshot`. Any client can
> render that snapshot; the open-source
> [`@fix-portal/ci-frontend`](https://github.com/FixPortal/fixportal-ci-frontend)
> board is one such UI. This service is a pure ASP.NET Core API with no
> database — all GitHub calls are server-side.

## What it does

Give it a `GitHub:Owner` and a token, and by default it surfaces — for
**every** non-archived repo in that org, with no per-repo configuration:

- **Workflow status** — latest run state per workflow (success / failure /
  running / no-CI), with deep links out to the run.
- **Job lanes** — named lanes (e.g. *Deploys*, *Packages*) that break out
  matching workflow **jobs** as their own status chips, configurable by name
  pattern.
- **Open PRs** and the org's **most-recently-merged PR**.
- **Code metrics** — NLOC and cyclomatic complexity per repo via
  [Lizard](https://github.com/terryyin/lizard), refreshed on a slow cadence.
- **A "No CI" treatment** for repos with no workflows, plus a hide toggle.

Polling remains read-only. The sole mutation is the admin-only
`POST /api/dashboard/merge`, which performs a rebase merge for a repository in
the current dashboard snapshot. The token never reaches the browser, and the
board keeps the last-known-good snapshot if a refresh fails rather than blanking.

## Architecture

A single deployable ASP.NET Core API. Background hosted services enrich an
in-memory snapshot on independent cadences; the HTTP endpoint just hands out the
latest snapshot.

The container image also carries the open-source board,
[`@fix-portal/ci-frontend`](https://github.com/FixPortal/fixportal-ci-frontend), and serves
it on every path outside `/api` (`Hosting/BoardUi.cs`). The board and the API then share one
origin, and the canonical board address is `/board`. An unknown `/api` path or a missing
asset is a `404`, never the board's page. Any other client can still read the public
snapshot cross-origin.

The deployment runs a **single replica** (`minReplicas: 1`, `maxReplicas: 1`,
`deploy/bicep/main.bicep`): the snapshot and merge gates live in process memory, so
this service does not scale out.

```mermaid
graph LR
    subgraph App["ASP.NET Core API"]
        direction TB
        RW["DashboardRefreshWorker (20s)<br/>workflows + states"]
        MW["MetricsEnrichmentWorker (12h)<br/>Lizard NLOC / CCN"]
        PW["MergedPrEnrichmentWorker (150s)"]
        JW["JobLaneEnrichmentWorker ×N (150s)<br/>deploys / packages"]
        RSW["ReviewSignalEnrichmentWorker (150s)<br/>review pills"]
        MSW["MergeStateEnrichmentWorker (120s)<br/>PR merge state"]
        SNAP[("In-memory snapshot<br/>+ last-known-good file")]
        API["public snapshot + private admin API"]
        RW --> SNAP
        MW --> SNAP
        PW --> SNAP
        JW --> SNAP
        RSW --> SNAP
        MSW --> SNAP
        SNAP --> API
    end
    GH["GitHub API<br/>(App token or PAT)"]
    SPA["Board UI<br/>(any snapshot consumer,<br/>e.g. @fix-portal/ci-frontend)"]
    RW -.poll.-> GH
    MW -.clone.-> GH
    PW -.poll.-> GH
    JW -.poll.-> GH
    RSW -.poll.-> GH
    MSW -.poll.-> GH
    API -.admin rebase merge.-> GH
    API -.snapshot CORS.-> SPA
```

| Layer | Tech |
|---|---|
| API | .NET 10, ASP.NET Core **minimal API**, NodaTime, OpenAPI + Scalar (dev only) |
| Metrics | Lizard (`1.22.2`), run against shallow clones |
| Host | Azure Container Apps (single always-on replica) |
| CI | GitHub Actions — .NET build/test, scheduled Stryker mutation testing, CodeQL, Dependabot |

## Compatibility

| Runtime | Support |
|---|---|
| .NET 10 | Required — no down-level targets |
| Docker (any OCI host) | Supported via multi-stage `Dockerfile` (non-root, port 8080) |
| Azure Container Apps | Primary deployment target |

## Quick start — Docker Compose (full stack)

The easiest way to run a complete dashboard instance. Requires **Docker** and a
GitHub fine-grained PAT (see [operator-handoff.md](operator-handoff.md#github)
for exact scopes).

```
cp .env.example .env
# Edit .env: set GITHUB_TOKEN and GITHUB_OWNER
docker compose up
```

Both steps are required — the backend fails fast on startup if `GITHUB_TOKEN` or
`GITHUB_OWNER` is unset, with `GitHub:Owner must be configured (e.g. set
GitHub__Owner).` Compose auto-loads `.env` from the project directory; exported
environment variables work equally well.

To let people sign in with Microsoft, also set `ENTRA_TENANT_ID` and `ENTRA_CLIENT_ID` in
`.env`. Leave both out to keep sign-in off. See [Admin access](#admin-access-admin-entra).

**The shipped `docker-compose.yml` is PAT-only.** The only GitHub settings its `backend`
service forwards are `GitHub__Token` and `GitHub__Owner` (`docker-compose.yml:9-10`), and it
has no `env_file`, so a `.env` entry reaches the container only if the compose file
references it as `${NAME}`. To run App mode under Compose, add these lines to the
`backend.environment` block and put the matching variables in `.env` (names are
yours to choose; the keys on the left are the real settings, see
`GitHubAppOptions.cs:27-41`):

```yaml
      GitHubApp__AppId: ${GITHUBAPP_APPID}
      GitHubApp__PrivateKeyPem: ${GITHUBAPP_PRIVATEKEYPEM}
      GitHubApp__InstallationId: ${GITHUBAPP_INSTALLATIONID}   # optional
```

`GITHUB_TOKEN` must still be set to a non-empty value, because startup validation
requires `GitHub:Token` in every mode (`Program.cs`). A multi-line PEM may be
written with literal `\n` sequences (`GitHubAppOptions.cs:35-39`).

Open `http://localhost:8082` for the board. The backend snapshot API is at
`http://localhost:5049/api/dashboard/snapshot`. Both ports are published on
`127.0.0.1` only — the snapshot endpoint is unauthenticated, so it is not offered
to the LAN.

The `frontend` service uses the board UI image published from
[fixportal-ci-frontend](https://github.com/FixPortal/fixportal-ci-frontend).
Both images are on GHCR and updated on every push to `main`.

## Quick start (API only / development)

Prerequisites: **.NET 10 SDK** and a fine-grained GitHub PAT (see
[operator-handoff.md](operator-handoff.md#github) for exact scopes — read-only
permissions are enough for polling; merging requires **Contents: Read and write**).

```
# 1. Configure the token (user secrets keep it out of source)
cd src/FixPortal.Ci.Backend.Api
dotnet user-secrets init
dotnet user-secrets set "GitHub:Token" "<your-GitHub-PAT>"
dotnet user-secrets set "GitHub:Owner" "<your-org>"

# 2. Run the API (http profile listens on http://localhost:5049)
dotnet run
```

The snapshot is then at `http://localhost:5049/api/dashboard/snapshot`. The board's files
are added when the image is built, so under `dotnet run` every non-API path is a `404`. To
run a board UI against a local API, see
[fixportal-ci-frontend](https://github.com/FixPortal/fixportal-ci-frontend).

## Configuration

Settings are bound from configuration. `src/FixPortal.Ci.Backend.Api/appsettings.json`
supplies the `GitHub`, `Dashboard`, and `ReviewSignals` defaults; `MergeState`,
`Admin`, `Entra`, `IdeIntegration`, and `Cors` use code defaults unless host configuration
sets them. The one most forks change is
`GitHub:Owner`. Any value can be overridden by an environment variable using
`__` for `:` (e.g. `GitHub__Token`). The full table — owner, token, refresh cadences, archived/
reusable/CodeQL filters, metrics, merged-PR tracking, and job lanes — is
documented in **[operator-handoff.md](operator-handoff.md#configuration-model)**.

### Authentication (`GitHub`, `GitHubApp`)

This section covers the dashboard's own access to GitHub. For who may use the admin
endpoints, see [Admin access](#admin-access-admin-entra).

The dashboard authenticates **outbound** to GitHub in one of two modes. There is no
inbound GitHub auth: the App subscribes to no webhook events and is polling credentials
only.

| Mode | Selected when | Credential |
|---|---|---|
| GitHub App *(recommended)* | `GitHubApp:AppId` **and** `GitHubApp:PrivateKeyPem` are both non-blank | Installation token, minted per hour |
| Personal access token | either App setting is missing | `GitHub:Token` |

The App wins whenever both of its settings are present, and GitHub calls then use the
App credentials instead of `GitHub:Token`. The token must still be non-empty: startup
validation rejects an empty one in every mode (`Program.cs`).

| Setting | Required | Notes |
|---|---|---|
| `GitHubApp__AppId` | for App mode | Numeric App ID |
| `GitHubApp__PrivateKeyPem` | for App mode | PEM contents, not a path |
| `GitHubApp__InstallationId` | no | Discovered once via `GET /orgs/{owner}/installation` when unset, so a reinstall needs no configuration change |
| `GitHub__Token` | always (startup validation) | Used for GitHub calls in PAT mode only |

**A fine-grained PAT degrades every review pill, not only the check-run ones.** A PAT
cannot read check runs at all: `statusCheckRollup` answers *"Resource not accessible by
personal access token"* per node, and the PAT UI offers no "Checks" permission to grant.
That field shares one GraphQL document with `reviews`, `reviewThreads` and `comments`
(`Integrations/GitHub/GitHubOrgClient.cs`), and the client treats any `errors` array as a
failed call — so the whole repository's signals fall back to last-known-good, including
the Secret Scanning pill, which is fetched over REST. Treat PAT mode as degraded, not as
missing one source.

The second reason is budget: the GraphQL points allowance is metered **per user**, so a
PAT-authenticated dashboard competes with whoever is running `gh` at a terminal. An
installation gets its own. Both reasons are recorded in full on `GitHubAppOptions`.

### Admin access (`Admin`, `Entra`)

The private snapshot and the merge endpoint accept either of two credentials. Both are
optional and off by default, and with neither configured the endpoints refuse every caller.

| Credential | Turned on by | Sent as |
|---|---|---|
| Microsoft sign-in | `Entra__TenantId` and `Entra__ClientId`, both set | `Authorization: Bearer <access token>` with the `access_as_user` scope, from a user who holds the `CiAdmin` app role |
| Shared admin key | `Admin__AdminKey` | `X-Admin-Key`, added on a server and never in a browser |

Microsoft sign-in is what lets the served board show private repositories and merge, because
the board can then sign a person in without holding a shared key. The app registration it
needs is described in [docs/configuration.md](docs/configuration.md#microsoft-sign-in).

### Repository selection (`Dashboard`)

Repository filters are optional and empty by default. Name and topic includes are
separate gates: when both are configured, a repository must match both. A match in
either exclude list always wins. Patterns are case-insensitive and support `*` and
`?` (not `**`, brace expansion, or negation).

| Setting | Environment variable form | Meaning |
|---|---|---|
| `Dashboard:IncludeRepositories` | `Dashboard__IncludeRepositories__0` | Include repository names matching any configured glob. |
| `Dashboard:ExcludeRepositories` | `Dashboard__ExcludeRepositories__0` | Exclude repository names matching any configured glob. |
| `Dashboard:IncludeTopics` | `Dashboard__IncludeTopics__0` | Include repositories with at least one topic matching any configured pattern. |
| `Dashboard:ExcludeTopics` | `Dashboard__ExcludeTopics__0` | Exclude repositories with at least one topic matching any configured pattern. |

For example, this examines production API repositories while omitting internal ones:

```json
"Dashboard": {
  "IncludeRepositories": [ "api-*" ],
  "IncludeTopics": [ "production" ],
  "ExcludeTopics": [ "internal" ]
}
```

The equivalent environment variables are
`Dashboard__IncludeRepositories__0=api-*`,
`Dashboard__IncludeTopics__0=production`, and
`Dashboard__ExcludeTopics__0=internal`. Add `__1`, `__2`, and so on for more
patterns. Blank entries, and entries with leading or trailing whitespace, are rejected at startup.

### Review signals (`ReviewSignals`)

A top-level `ReviewSignals` section (a sibling of `Dashboard`, not nested under
it) adds a per-reviewer status pill — e.g. a CodeRabbit or Gitar pass, a CodeQL
scan — to each open pull request in the snapshot. It ships **off in effect**:
`ReviewSignals:Reviewers` is an empty array by default, and with no reviewers
configured the enrichment worker issues zero GitHub requests. Set the real
values in deployment configuration, not `appsettings.json`, the same way as
`GitHub:Token`.

| Setting | Default | What it does |
|---|---|---|
| `ReviewSignals:Enabled` | `true` | Master switch. Even when `true`, the worker stays idle until `Reviewers` is non-empty. |
| `ReviewSignals:RefreshSeconds` | `150` | Enrichment cadence, independent of `Dashboard:RefreshSeconds` — the pills refresh on their own schedule, not the 20 s board loop. The last-known-good cache expires after 3× this interval, so a persistently failing fetch drops to no pills rather than showing a stale pass. |
| `ReviewSignals:ReserveBudgetPoints` | `1000` | GraphQL points left unspent for everything else on the same GitHub identity (the 5,000/hour budget is metered per user, so a PAT shares it with anyone running `gh`). A sweep that would dip below it skips repositories and logs a Warning; seeing that Warning means something has regressed. Must be `>= 0`; `0` disables the reserve (`ReviewSignalsOptions.cs:153-165`, validated at `:191-194`). |
| `ReviewSignals:ExcludedAuthors` | `dependabot`, `dependabot[bot]`, `renovate`, `renovate[bot]` | Pull-request authors (matched case-insensitively) whose PRs carry no review signals at all. Both spellings of each bot ship by default: GraphQL reports a Bot node's login **without** the `[bot]` suffix, which is a REST-ism, so a suffix-only list would never match. |
| `ReviewSignals:Reviewers` | *(empty)* | The reviewers to report — see below. |

Each entry in `Reviewers` is:

| Field | Meaning |
|---|---|
| `Name` | Display label on the pill, e.g. `"CodeRabbit"`. |
| `BotLogin` | The reviewing bot's GitHub login. Required when `Source` is `ReviewThreads`; matched against unresolved review-thread authors and PR participants. |
| `RequiredLabel` | When set, this reviewer only applies to pull requests carrying that label — how CodeRabbit is scoped to HIGH-tier PRs only. Absent means every pull request. |
| `WaivedLabel` | When set, a pull request carrying that label stops waiting on this reviewer: `pending` becomes `disabled`. Only `pending` is relaxed — open findings still read `outstanding` — and only for `ReviewThreads` reviewers; a scanning source's `pending` means its endpoint was unreadable and stays visible. For an owner's deliberate waiver, e.g. a re-sync opened with `@coderabbitai ignore`; a label because applying one needs triage access, so an author cannot waive their own review. |
| `WaivedBodyDirective` | When set, a pull request whose description contains this text (case-insensitive), written by an org owner or member, waives this reviewer exactly as `WaivedLabel` does: only `pending` relaxes, to `disabled`. For the reviewer's own opt-out directive, e.g. `@coderabbitai ignore`. Restricted to owners and members so an outside author cannot waive their own review. Default: unset (`ReviewSignalsOptions.cs:55-67`). |
| `CommentsCountAsParticipation` | Default `false`. When `true`, an issue comment from `BotLogin` dated after the head commit counts as participation (for reviewers such as Gitar that announce a clean result as a plain comment). Requires a non-blank `BotLogin`, enforced at startup (`ReviewSignalsOptions.cs:69-78`, `:207-208`). See below. |
| `CodeScanningCheckCountsAsParticipation` | Default `false`. When `true`, a successful code-scanning check on the head commit is itself evidence the reviewer ran (for GitHub Code Quality, which is silent on a clean pull request). Says "the scan ran", never "the scan was happy" (`ReviewSignalsOptions.cs:80-98`). See below. |
| `Source` | `ReviewThreads` (default) reads unresolved review-thread authorship; `CodeScanning` reads open code-scanning alert counts on the PR's head ref instead (used for CodeQL) and ignores `BotLogin`; `SecretScanning` reads the repository's open secret-scanning alert count and likewise ignores `BotLogin`. |
| `PublicOnly` | When `true`, the reviewer is omitted entirely on private repositories — no pill, and nothing for the ready-to-merge verdict to wait on. For GitHub's scanning products, which are paid on private repos and free on public ones. |

FixPortal's worked example, set via deployment configuration:

```json
"ReviewSignals": {
  "Enabled": true,
  "RefreshSeconds": 150,
  "ExcludedAuthors": [ "dependabot", "dependabot[bot]", "renovate", "renovate[bot]" ],
  "Reviewers": [
    { "Name": "CodeRabbit", "BotLogin": "coderabbitai", "RequiredLabel": "review-high", "WaivedLabel": "review-waived", "WaivedBodyDirective": "@coderabbitai ignore" },
    { "Name": "Gitar", "BotLogin": "gitar-bot", "CommentsCountAsParticipation": true },
    { "Name": "CodeQL", "Source": "CodeScanning", "PublicOnly": true },
    { "Name": "Code Quality", "BotLogin": "github-code-quality", "CodeScanningCheckCountsAsParticipation": true, "PublicOnly": true },
    { "Name": "Secret Scanning", "Source": "SecretScanning", "PublicOnly": true }
  ]
}
```

The `Reviewers` entries mirror `deploy/bicep/main.bicep` (reviewer indexes 0
to 4). `Enabled`, `RefreshSeconds` and `ExcludedAuthors` are not set by the bicep;
they come from the `appsettings.json` defaults shown in the table above.

CodeQL, Code Quality and Secret Scanning carry `PublicOnly` because GitHub's scanning products are paid on
private repositories and were switched off org-wide on 2026-08-04. Their
endpoints answer 403/404 on a private repo, which this worker reads as
`Pending` — a state such a repo can never leave, so every private pull request
was pinned to "not ready" and the board's Ready-to-merge pill disappeared
estate-wide. `SecretScanning` is repository-scoped rather than PR-scoped: the
alerts route takes no ref filter, so one open alert reports on every open pull
request in that repository.

**Code Quality is the awkward one, and its two halves come from different
places.** Both observed on `fixportal-ci-backend` PR #85 (2026-08-12). The
product was disabled estate-wide later that day, then re-enabled on the seven
analysable public repositories, this one included, on 2026-08-14 — see *GitHub
Code Quality runs here* below. What follows describes how the reviewer behaved
while it ran, which is once again how it behaves today:

- Its **findings are review threads** authored by `github-code-quality` — two on
  that pull request — and are *not* alerts: `code-scanning/alerts` returned `0`
  open at the same moment. The CodeQL reviewer therefore does not cover it, and
  the two entries are not redundant.
- It is nonetheless **delivered by the code-scanning pipeline**: its workflow run
  is named "Code Quality: PR #85" but its path is
  `dynamic/github-code-scanning/codeql`. And it says *nothing at all* when it
  finds nothing — no review, no thread, no comment.

That combination is why it needs `CodeScanningCheckCountsAsParticipation`. On a
clean pull request there is no authored evidence it ran, so without that flag it
is indistinguishable from a reviewer that never ran and holds `Pending` forever —
blocking the ready-to-merge verdict on exactly the pull requests that are ready.
The flag says "the scan ran", never "the scan was happy": unresolved threads are
still decided first, so a green check cannot mask an open finding.

`CommentsCountAsParticipation` exists for Gitar, which reports findings as review
threads but announces a clean result as a plain issue comment — without the flag
it holds `Pending` on exactly the pull requests that are ready to merge. The
comment's presence is the whole signal; its content is never inspected.

Each reviewer resolves to one of **four** pill states, not three:

| State | Meaning |
|---|---|
| `clean` | The reviewer demonstrably ran against the pull request's **current head commit** and left nothing outstanding. A review of an earlier commit does not keep a PR clean after a later push — participation is re-checked against the head commit on every sweep. |
| `outstanding` | The reviewer has open items — unresolved review threads or open code-scanning alerts — `count` on the pill says how many. |
| `pending` | Required here, but there is no evidence it has run yet. **Not a pass** — a paused or rate-limited reviewer lands here, indistinguishable from one that simply has not started. |
| `disabled` | Not required on this pull request, e.g. `RequiredLabel` is set and the PR lacks that label, or `WaivedLabel` is set, the PR carries it, and the reviewer never ran. |

Reviewer sources need read access to what they read. In **App mode** that is
`security_events` for a `CodeScanning` reviewer and the separate
`secret_scanning_alerts` for a `SecretScanning` one; in **PAT mode** it is the
**Code scanning alerts: read** permission, with the degradation described under
[Authentication](#authentication-github-githubapp) applying to every pill. See
[operator-handoff.md](operator-handoff.md#github).

> `security_events` does **not** cover secret scanning. Without
> `secret_scanning_alerts`, GitHub answers that route **404, not 403**, so the count
> reads as "no such repository" rather than "not permitted", the alert count comes back
> null, and the pill sits at `pending` with nothing in the logs.

## Deployment

CI deploys to **Azure Container Apps** on every push to `main`. The publish job
builds the image once on a GitHub-hosted `ubuntu-latest` runner, pushes
`sha-<full commit SHA>` to GHCR, and
the deploy job imports that exact image into ACR before
`deploy/bicep/main.bicep` ships it. The Bicep template
and workflow carry **no** subscription, registry, or resource identifiers — those
come from GitHub Actions **repository Secrets** (kept as secrets so they are
masked in the public Actions logs), so the template is reusable as-is. One-time
bootstrap (OIDC, secrets), the full secret/variable list, and the custom-domain
dance are all in **[operator-handoff.md](operator-handoff.md#deploying-to-azure)**.

The deploy also requires the `CI_IDE_API_KEY` repository secret, with no leading
or trailing whitespace. It becomes the `ci-ide-api-key` Container Apps secret and
backs `IdeIntegration__ApiKey` for the authenticated `/api/ide/v1` API.

To host elsewhere, the `Dockerfile` is a standard multi-stage build (non-root,
port 8080) that runs on any container platform. The build uses public NuGet
dependencies and needs no registry credentials:

```shell
docker build -t fixportal-ci-backend .
```

The build copies the board from the public `fixportal-ci-frontend` image, pinned by digest
in the `Dockerfile`.

At runtime `GitHub:Token` is required. `GitHub:Owner` defaults to `FixPortal` when you run the image directly, so set it to your organisation; under Docker Compose it must be set explicitly (see `operator-handoff.md`). Every option and its default is listed in [`docs/configuration.md`](docs/configuration.md), and every endpoint with its authentication, status codes and response shape in [`docs/api-reference.md`](docs/api-reference.md).

## Testing

```
dotnet tool restore
dotnet csharpier check .
dotnet build FixPortal.Ci.Backend.slnx --configuration Release
dotnet test --solution FixPortal.Ci.Backend.slnx --configuration Release --no-build
```

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Backend container exits at startup with `OptionsValidationException: GitHub:Owner must be configured` (frontend stays up) | Under Compose, `GitHub__Owner: ${GITHUB_OWNER}` substitutes **empty** when the variable is unset, overriding the `FixPortal` default that ships in `appsettings.json` — so no `.env` in the project directory and nothing exported means no owner. Same for the mode's credential | `cp .env.example .env`, then fill in `GITHUB_OWNER` and `GITHUB_TOKEN` (required in every mode). App mode under Compose additionally needs the `GitHubApp__*` lines added to `docker-compose.yml` first (see [Quick start — Docker Compose](#quick-start--docker-compose-full-stack)); the shipped file forwards only `GitHub__Token` and `GitHub__Owner`. Then `docker compose up -d` |
| Snapshot returns stale data after a workflow run | Refresh worker polls every `Dashboard:RefreshSeconds` (20 s by default; the shipped Azure Bicep sets 30 s); run completed between polls | Wait up to one interval, or restart to force an immediate poll |
| Snapshot endpoint returns `204 No Content` | No snapshot yet — the first poll has not completed, or every poll has failed | Allow ~5 s after startup; if it persists, check the container logs for `GitHubAuthException` |
| `MetricsEnrichmentWorker` logs `git clone` errors | Credential lacks **Contents** read | App mode: grant `contents` and accept the request on the installation. PAT mode: re-issue with Contents (read) and update `GitHub__Token` — which is **ignored** in App mode, so check which mode is live first |
| Merge endpoint returns `502` with a GitHub authorization failure | Credential lacks **Contents: Read and write** | App mode: grant `contents: write`, save, and accept the request on the organization installation. PAT mode: re-issue with Contents (read and write). Restart the backend revision to replace a cached installation token immediately |
| PRs not appearing | Credential lacks **Pull requests** read | App mode: grant `pull_requests`. PAT mode: re-issue with Pull requests (read) and update `GitHub__Token` |
| Secret Scanning pill stuck at `pending`, nothing in the logs | The installation has `security_events` but not `secret_scanning_alerts`. GitHub answers that route **404, not 403**, so the count returns null and the "unreadable" warning never fires | Grant `secret_scanning_alerts` on the App, then **accept the request on the installation** — widening the App alone does nothing. `gh api apps/<slug> -q .permissions` and `gh api orgs/<owner>/installations` read different things; a moved installation `updated_at` is the proof it took. Installation tokens are cached up to an hour, so restart the active revision to pick it up now |
| Review pills degraded or absent across every repository | Running in PAT mode: a PAT cannot read check runs, and that failure takes the whole GraphQL document with it | Move to App mode — see [Authentication](#authentication-github-githubapp) |
| CORS errors in the browser | Board UI origin not in `Cors:AllowedOrigins` | Add origin via `Cors__AllowedOrigins__0` (or the equivalent `Cors:AllowedOrigins` configuration key) |
| `401 Unauthorized` from GitHub API | **PAT mode**: token expired, revoked, or not a GitHub PAT (fine-grained start `github_pat_`, classic `ghp_`). **App mode**: the private key no longer matches the App, or the App was uninstalled | PAT mode: generate a new fine-grained PAT and update the secret or env var. App mode: re-issue `GitHubApp__PrivateKeyPem` from the App's settings page and confirm the installation still exists — `GitHub__Token` is ignored here and changing it will not help |

## Contributing

PRs welcome. Branch from `main`; CI runs actionlint, formatting, build and xUnit
tests on every PR, and CodeQL runs through GitHub's default setup. Stryker runs
weekly (Saturdays, 02:45 UTC) and on manual dispatch.

### GitHub Code Quality runs here — free on public repos, AI findings off

Current state: `configured`, `ai_findings_option: disabled`, since 2026-08-14 —
one of the seven analysable public FixPortal repositories re-enabled that day
(read back from the repo's `code-quality/setup` API: `state: configured`,
`languages: [csharp]`, `schedule: weekly`).

This section has been wrong twice, in opposite directions. It first argued this
repository was a documented exception because Code Quality is free on public
repositories and only the paid private-repository products were switched off
org-wide on 2026-08-04. A 2026-08-12 correction then declared that premise
wrong — "Code Quality is a paid product regardless of repository visibility" —
and the product was disabled on all eight public repositories. **The correction
was itself wrong**, refuted 2026-08-14 by GitHub's own pricing page: *"$10 USD
per committer / month plus usage-based billing for AI features and Actions
minutes. Public repositories: $0 per committer + usage-based billing for
AI-powered work."* The seven analysable public repositories were re-enabled the
same day with `ai_findings_option: disabled` — the AI credit meter is the one
that costs on public, and it is off.

The note is kept rather than deleted because it was the artefact a later audit
would have read to justify each wrong state in turn.

`fixportal-workflows` deliberately stays `not-configured`: its `/languages` API
returns `{}` and Code Quality supports only Java, JS, TS, Python, Ruby, C# and
Go, so it can never produce a finding — and leaving it `configured` parked
`ai_findings_option` at `null`, which is UNKNOWN, not disabled. All private
repositories stay `not-configured`: on private the $10/committer licence meters
every unique active committer org-wide, so enabling it anywhere private needs an
explicit decision (one org member = $10/month total, not per repo).

The board's Code Quality review pill reads this product's review threads, so it
has a live source on the seven configured public repositories again — including
this one, where 20 open findings resurfaced on re-enable (97 `note` / 11
`warning` estate-wide, zero security severity; dismissable in the GitHub UI
only — the API has no dismissal path). `CodeScanningCheckCountsAsParticipation`
above documents how the pill treats a clean scan.

```
dotnet tool restore
dotnet csharpier format .
dotnet build FixPortal.Ci.Backend.slnx --configuration Release
dotnet test --solution FixPortal.Ci.Backend.slnx --configuration Release --no-build
```

Merge style is **rebase-merge** — squash and merge commits are not used.

Notable changes are recorded in [CHANGELOG.md](CHANGELOG.md).

## License

[Apache-2.0](LICENSE) © 2026 Chris Dowling.

## Appendix

### Container images

The backend image publishes to GHCR on every push to `main`, tagged `:latest`
and `:sha-<full commit SHA>`.

| Image | Pull command |
|---|---|
| Backend API | `docker pull ghcr.io/fixportal/fixportal-ci-backend:latest` |
| Board UI | `docker pull ghcr.io/fixportal/fixportal-ci-frontend:latest` |

### Related repositories

| Repository | Purpose |
|---|---|
| [`FixPortal/fixportal-ci-frontend`](https://github.com/FixPortal/fixportal-ci-frontend) | Open-source board UI — reference snapshot consumer |

### Merge endpoint responses

All errors are JSON `{ "error": "<message>" }`; every response carries
`Cache-Control: private, no-store` (`DashboardEndpoints.cs`).
Checks run in this order: admin credential, request body, snapshot, repository, GitHub call.

| Status | Body | When |
|---|---|---|
| `200` | `{ "merged": true, "sha": "<merge commit sha>" }` | GitHub returned 200 with `merged` true and a non-blank sha |
| `400` | `Invalid request body.` / `Pull number must be greater than zero.` / `Head SHA is required.` | Unparseable or null body, `pullNumber <= 0`, blank `headSha` |
| `401` | `Unauthorized.` | Neither a correct `X-Admin-Key` nor a valid access token with the `CiAdmin` role and the `access_as_user` scope, or neither is configured (fail-closed) |
| `404` | `Repository not found.` | `repo` (case-insensitive) is not in the current snapshot |
| `409` | GitHub's message | GitHub answered 405 or 409 (conflict or blocked required check). The pull request is also marked not mergeable (`CONFLICTING`/`DIRTY`) in the cached merge state and served snapshot |
| `502` | `GitHub merge request failed.` or GitHub's message | GitHub auth/rate-limit/transport/JSON failure, or any other non-merged GitHub answer |
| `503` | `No dashboard snapshot available yet.` | No snapshot has been produced yet |

Concurrent requests for the same repository and pull number are serialised.

### Key constraints

| Setting | Rule | Source |
|---|---|---|
| `Admin:AdminKey` | Empty is valid and fails closed (admin endpoints return 401). When set, at least 16 characters, checked at startup. | `Program.cs` |
| `Entra:TenantId`, `Entra:ClientId` | Both empty is valid and turns sign-in off. Otherwise both must be set, each a GUID in lower case with hyphens, checked at startup. | `EntraOptions.cs` |
| `IdeIntegration:ApiKey` | Empty is valid (`/api/ide/v1/*` returns 401, a startup warning is logged). When set: at least 32 characters, no leading or trailing whitespace, not containing `{{` or `${`, not starting with `@Microsoft.KeyVault(`, and not equal to `Admin:AdminKey`. | `IdeIntegrationOptions.cs:7-14`, `Program.cs` |

### Snapshot contract fixtures

`contracts/dashboard-snapshot.v1.json` (public) and
`contracts/dashboard-snapshot.admin.v1.json` (admin) are the versioned wire-shape
fixtures for `GET /api/dashboard/snapshot` and `/api/dashboard/snapshot/admin`.
They are linked into the test project (`FixPortal.Ci.Backend.Api.Tests.csproj`) and
compared against the live endpoint output by `DashboardSnapshotContractFixtureTests.cs:41, 225`,
so a change to the snapshot shape fails that test until the fixture is updated.
The `fixportal-ci-frontend` repository checks its parser against `dashboard-snapshot.v1.json`
in its own CI and release workflows (`npm run test:backend-contract`, `ci.yml:95` and
`release.yml:103` there), so a shape change here is a contract change for the frontend.

### Key endpoints

| Endpoint | Description |
|---|---|
| `GET /api/dashboard/snapshot` | Anonymous public projection: private repositories are removed server-side unless the security-sensitive `Admin:ExposePrivateToGuests=true` escape hatch is deliberately set. CORS applies; returns `204` before a snapshot exists. Use that escape hatch only on a private, trusted network. |
| `GET /api/dashboard/auth` | Anonymous. The directory, client and scope a browser needs to start a Microsoft sign-in, or `204` when sign-in is off. |
| `GET /api/dashboard/snapshot/admin` | Full private-inclusive snapshot. Requires `X-Admin-Key` or an access token with the `CiAdmin` role and the `access_as_user` scope; every response is `Cache-Control: private, no-store` and `Vary: X-Admin-Key, Authorization`. |
| `POST /api/dashboard/merge` | Rebase-merges one pull request using `{ "repo", "pullNumber", "headSha" }`, rejecting the request if the PR head has moved. Requires `X-Admin-Key` or an access token with the `CiAdmin` role and the `access_as_user` scope. Cross-origin browser POST is blocked, so a browser must call it from the same origin. A client that uses the shared key must add it on a server. Status codes and bodies: see [Merge endpoint responses](#merge-endpoint-responses). |
| `GET /api/health` | Anonymous credential health: `200` healthy or `503` degraded, without exposing the underlying GitHub error. |
| `GET /api/ide/v1/snapshot` | Full IDE projection. Requires `X-CI-IDE-Key`; `Cache-Control: no-store`, `Vary: X-CI-IDE-Key`, and supports ETag conditional requests. |
| `GET /api/ide/v1/repositories/{repository}/runs/{runId}/diagnosis` | Failure diagnosis for an IDE snapshot run. Requires `X-CI-IDE-Key`; `Cache-Control: no-store` and `Vary: X-CI-IDE-Key`. |
| `GET /*` (non-API) | The board, from the files in the image. `404` for a missing file, and for every page when the image was built without the board. |
