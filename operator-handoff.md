# Operator Handoff

This backend polls the **GitHub Actions API for selected repositories owned by
a GitHub organization**, normalizes the results into a JSON snapshot, and serves
the API. With no repository filters configured, every non-archived repository is
selected. Polling is read-only; the admin-gated merge endpoint is its only GitHub mutation.

There are two published images: this backend, and the `fixportal-ci-frontend` board UI. The
backend image includes a copy of the board and serves it at `/board`, so the Azure deployment
runs the backend alone. Docker Compose still runs both; the frontend's nginx
proxies `/api` to the backend over the Compose network. For frontend source
development, use the frontend repository and point it at the backend on
`http://localhost:5049`.

## Configuration model

Settings are bound from configuration. `appsettings.json` supplies the
`GitHub`, `Dashboard`, and `ReviewSignals` defaults; `MergeState`, `Admin`, `Entra`,
`IdeIntegration`, and `Cors` use code defaults unless host configuration sets
them. A host overrides any value with an environment variable whose name is
the config path with `:` replaced by `__` (double underscore) — e.g.
`GitHub:Token` becomes `GitHub__Token`. The Azure deployment uses environment
variables for its secrets, owner, sign-in settings, refresh cadence, allowed origins, and production
reviewer list (see **Deploying to Azure**); the remaining settings come from
`appsettings.json`.

| Setting | Default | What it does |
|---|---|---|
| `GitHub:Owner` | `FixPortal` | The GitHub organization whose repositories are enumerated. **The one setting most forks change.** |
| `GitHub:Token` | *(empty)* | Fine-grained PAT (see **GitHub**). `Contents: Read and write` is required for the merge endpoint; read-only permissions are enough for polling. The app fails fast at startup if it is empty, in **every** mode (`Program.cs`); when `GitHubApp:AppId` and `GitHubApp:PrivateKeyPem` are both set, GitHub calls use the App credentials instead of this token. |
| `GitHubApp:AppId` | *(empty)* | Numeric App ID. Set with `PrivateKeyPem` to select App mode (see **GitHub**). |
| `GitHubApp:PrivateKeyPem` | *(empty)* | PEM contents, not a path. Set with `AppId` to select App mode. |
| `GitHubApp:InstallationId` | *(empty)* | Optional. Discovered once via `GET /orgs/{owner}/installation` when unset. |
| `Dashboard:RefreshSeconds` | `20` | Snapshot refresh cadence. Must be > 0. The collector issues conditional GETs (see **GitHub**), so a tight cadence stays well within the rate budget. |
| `Dashboard:SnapshotPath` | `App_Data/dashboard-snapshot.json` | Last-known-good snapshot, relative to the content root. |
| `Dashboard:ExcludeArchived` | `true` | Skip archived repositories. |
| `Dashboard:IncludeRepositories` | *(empty)* | Include names matching any case-insensitive `*`/`?` glob. Set as `Dashboard__IncludeRepositories__0`, etc. |
| `Dashboard:ExcludeRepositories` | *(empty)* | Exclude names matching any case-insensitive `*`/`?` glob. Set as `Dashboard__ExcludeRepositories__0`, etc. |
| `Dashboard:IncludeTopics` | *(empty)* | Include repositories with a topic matching any configured pattern. Set as `Dashboard__IncludeTopics__0`, etc. |
| `Dashboard:ExcludeTopics` | *(empty)* | Exclude repositories with a topic matching any configured pattern. Set as `Dashboard__ExcludeTopics__0`, etc. |
| `Dashboard:IncludeReusable` | `false` | Hide reusable (`_*.yml`) and Dependabot workflows. |
| `Dashboard:IncludeCodeQl` | `true` | Keep CodeQL default-setup workflows in the board. |
| `Dashboard:MetricsEnabled` | `true` | Run the slow Lizard code-metrics worker (NLOC / cyclomatic complexity). |
| `Dashboard:MetricsRefreshSeconds` | `43200` | Metrics cadence (12 h). Each pass shallow-clones every selected repo. |
| `Dashboard:MergedPrEnabled` | `true` | Track the org's most-recently-merged PR. |
| `Dashboard:MergedPrRefreshSeconds` | `150` | Merged-PR cadence (2.5 min). |
| `Dashboard:JobLanes` | deploys, packages | Named lanes that surface matching workflow **jobs** (by name pattern) as their own status chips. |
| `ReviewSignals:Reviewers` | *(empty)* | Per-reviewer status pills (CodeRabbit, Gitar, CodeQL, …) on each open PR. Empty by default — the feature is off and issues no GitHub requests until reviewers are configured. Full option reference: **[README.md § Review signals](README.md#review-signals-reviewsignals)**. |
| `MergeState:Enabled` | `true` | Run the merge-state enrichment worker that backs the board's "ready to merge" filter. On by default, unlike review signals (`MergeStateOptions.cs:8-14`). |
| `MergeState:RefreshSeconds` | `120` | Merge-state sweep cadence. Must be > 0, validated at startup (`MergeStateOptions.cs:23`, `:29`). The merge-state cache expires after 3x this value (`Program.cs`). |
| `ReviewSignals:Enabled` / `ReviewSignals:RefreshSeconds` / `ReviewSignals:ReserveBudgetPoints` | `true` / `150` / `1000` | Master switch, cadence, and GraphQL points kept in reserve. See **[README.md § Review signals](README.md#review-signals-reviewsignals)**. |
| `Cors:AllowedOrigins` | *(empty)* | Origins allowed to read the anonymous public snapshot; configure as `Cors__AllowedOrigins__0`, etc. The merge endpoint does not allow cross-origin browser requests. |
| `Entra:TenantId` / `Entra:ClientId` | *(empty)* | Microsoft sign-in for the private admin snapshot and merge endpoint. Set both or neither. See **[docs/configuration.md § Microsoft sign-in](docs/configuration.md#microsoft-sign-in)**. |
| `Admin:AdminKey` / `IdeIntegration:ApiKey` | *(empty)* | Optional shared secrets: the first for the private admin snapshot and merge endpoint, as an alternative to Microsoft sign-in, and the second for IDE v1 endpoints. Keep them out of source. |

There is **no hardcoded repository list** — the board auto-discovers repos under
`GitHub:Owner`, then applies the optional filters above. The repository-name and
topic include lists intersect when both are configured, and either exclude list
wins over an include match. Empty include lists impose no restriction. New matching
repos and workflows therefore appear without a deployment change.

## GitHub

The collector authenticates outbound in one of two modes. **Production runs as a
GitHub App**; the PAT path remains supported and is the simpler start for a fork or a
local run.

### Option A - GitHub App (what production uses)

1. Create an organization-owned App. It needs **no webhook events**: these are polling
   credentials, not an event receiver.
2. Grant read-only `actions`, `checks`, `metadata`, `pull_requests` and `statuses`,
   plus **read and write `contents`** for the merge endpoint. Add `security_events`
   for a `CodeScanning` reviewer and
   `secret_scanning_alerts` for a `SecretScanning` one. Those last two are separate
   grants: `security_events` covers code scanning only, and a missing
   `secret_scanning_alerts` makes GitHub answer that route **404, not 403**, so the
   count reads as absent rather than forbidden and the pill sits at `pending` with
   nothing in the logs.
3. Install it on the organization, then set `GitHubApp__AppId` and
   `GitHubApp__PrivateKeyPem` (PEM contents, not a path). `GitHubApp__InstallationId`
   is optional - discovered once when unset, so a reinstall needs no configuration
   change.

Two things that catch people out. Widening the **App** does not widen an existing
**installation**: the organization has to accept the request, and a moved installation
`updated_at` is the proof it took (`gh api apps/<slug> -q .permissions` and
`gh api orgs/<owner>/installations` read different things). And installation tokens are
cached for up to an hour, so restart the active revision to make a new grant effective
now.

To enable merging on an existing installation, change **Contents** to **Read and
write** under the App's repository permissions, save, and approve the requested
permission on the organization installation. Verify the installation itself now
reports `contents: write`, then restart the active backend revision so its cached
installation token is replaced immediately.

Prefer this mode. A fine-grained PAT cannot read check runs at all, and because that
field shares one GraphQL document with the rest of the review facts, the failure takes
**every** review pill down for that repository - not only the check-run-derived ones.
The GraphQL points budget is also metered per user, so a PAT-authenticated dashboard
competes with whoever is running `gh` at a terminal; an installation gets its own.

### Option B - fine-grained personal access token

Used whenever either App setting is absent. In App mode GitHub calls use the App
credentials, not `GitHub:Token` (which must still be non-empty to start), so check
which mode is live before re-issuing a token to fix a symptom.

1. Create it: GitHub → your avatar → **Settings** → **Developer settings** →
   **Personal access tokens** → **Fine-grained tokens** → **Generate new token**.
2. Scope it:
   - **Resource owner** → the organization that hosts the repos (the
     `GitHub:Owner` value).
   - **Repository access** → **All repositories** (so newly created matching repos
     are picked up automatically), or **Only select repositories** to limit the board.
   - **Permissions** → **Repository permissions**:
     - **Actions** — workflow-run status (the core signal). Setting this
       auto-adds **Metadata: Read-only**, a mandatory dependency — leave it.
     - **Pull requests** — open PRs and the most-recently-merged PR.
     - **Contents — Read and write** — rebase merging through
       `POST /api/dashboard/merge`; read access also covers `git clone` for the
       Lizard code-metrics worker.
     - **Code scanning alerts** — open CodeQL alert counts, needed only if
       `ReviewSignals` configures a `CodeScanning` reviewer. Without it that
       reviewer reports "not yet reviewed" (`pending`) on every pull request;
       no other review signal is affected.
   - Leave every other permission at **No access**. `Contents` is the only write
     permission; a classic PAT's nearest scope, `repo`, is broader and should not
     be used for this service.
3. Generate and copy the token (shown once).

> **Permission ↔ data mapping.** With **Actions** only, private repos show
> workflow signals but no PRs and no metrics. Add **Pull requests: Read** for PR
> data and **Contents: Read** for metrics; merging needs **Contents: Read and
> write**. A missing read permission degrades the affected snapshot section
> rather than blanking the repo.

The dashboard never exposes the token to the browser; all GitHub calls happen
server-side in the background collector.

`POST /api/dashboard/merge` is the only write path. It requires either a Microsoft access
token with the `access_as_user` scope, from a user who holds the `CiAdmin` role, or the
configured `X-Admin-Key`. It accepts one pull request at a time, validates the repository
against the current dashboard snapshot, and always requests a rebase merge. A browser uses
the token. A client that uses the shared key must add it on a server; never expose that key
to browser JavaScript. Its status codes (`200`, `400`, `401`, `404`, `409`, `502`, `503`),
the `Admin:AdminKey` (>= 16 characters when set) and `IdeIntegration:ApiKey` (>= 32
characters, unpadded, distinct from the admin key) rules,
and the snapshot contract fixtures are documented in the README under
[Merge endpoint responses](README.md#merge-endpoint-responses). The Container App is
pinned to one replica (`deploy/bicep/main.bicep`); do not raise `maxReplicas`,
because the snapshot and merge gates are in-process state.

> **Rate limits & conditional requests.** A fine-grained PAT allows 5000 REST
> requests/hour. The collector caches an ETag per URL and re-validates with
> `If-None-Match`; GitHub answers an unchanged resource with `304 Not Modified`,
> which it does **not** charge against the primary rate limit. A stable org
> therefore costs almost nothing per cycle — only changed resources spend budget
> — which is what makes the 20s `RefreshSeconds` default safe (the shipped Azure
> Bicep sets 30s). The frontend polls
> the in-memory snapshot (not GitHub) on a 30s interval, so the browser
> never touches the rate budget.

## Running locally via Docker Compose

Both the frontend and backend can be run locally with
[docker-compose.yml](docker-compose.yml). The current public GHCR images can be
pulled anonymously; no `docker login` or package-read token is required.

### Configure Environment and Run
Once authenticated, configure the collector and start the containers.

`GITHUB_OWNER` is **required under Compose specifically**, even though `GitHub:Owner`
ships with a default of `FixPortal` in `appsettings.json`. The reason is the indirection:
`docker-compose.yml` sets `GitHub__Owner: ${GITHUB_OWNER}`, and an unset variable
substitutes as an **empty string**, which overrides the default with nothing. The backend
then exits at startup logging
`GitHub:Owner must be configured (e.g. set GitHub__Owner).` Running the image directly,
without that env mapping, the default applies and no owner need be supplied.

The credential beside it depends on the mode. The shipped compose file is **PAT-only**:
the only GitHub settings its `backend` service forwards are `GitHub__Token` and `GitHub__Owner`
(`docker-compose.yml:9-10`), and it has no `env_file`, so `.env` values reach the container
only when the compose file references them as `${NAME}`. For App mode, add
`GitHubApp__AppId: ${GITHUBAPP_APPID}`, `GitHubApp__PrivateKeyPem: ${GITHUBAPP_PRIVATEKEYPEM}`
and, optionally, `GitHubApp__InstallationId: ${GITHUBAPP_INSTALLATIONID}` to the
`backend.environment` block, and define those variables in `.env` (see the commented
block in `.env.example`). `GitHub__Token` must still be non-empty to start
(`Program.cs`) but is ignored for GitHub calls once the App is selected. The frontend
starts either way, so a dead backend behind a live UI means the configuration is
incomplete.

Microsoft sign-in is optional. Compose forwards `ENTRA_TENANT_ID` and `ENTRA_CLIENT_ID` from
`.env` as `Entra__TenantId` and `Entra__ClientId`. With both unset, sign-in is off. With only
one set, the backend exits at startup. The redirect URI to register for this stack is
`http://localhost:8082/auth`; the rest of the app registration is in
[docs/configuration.md](docs/configuration.md#microsoft-sign-in).

The simplest route is a `.env` file, which Compose auto-loads from the project
directory:

```powershell
Copy-Item .env.example .env
# Edit .env: set GITHUB_TOKEN and GITHUB_OWNER (PAT mode; see above for App mode)
docker compose up -d
```

Or set them in the shell instead:

```powershell
# The classic or fine-grained PAT used by the C# application to read repository metrics and API data
$env:GITHUB_TOKEN = "your_github_pat"  

# The target GitHub organization to query (e.g., "FixPortal")
$env:GITHUB_OWNER = "FixPortal"        

docker compose up -d
```

The board is then at `http://localhost:8082` and the snapshot API at
`http://localhost:5049/api/dashboard/snapshot`.

### Troubleshooting Port Conflicts
Both services publish on `127.0.0.1` only (`127.0.0.1:8082:8080` for the
frontend, `127.0.0.1:5049:8080` for the backend) because the snapshot endpoint is
unauthenticated and must not be offered to the LAN. If either host port is
already taken, change the **host** side of the mapping in
[docker-compose.yml](docker-compose.yml)
— e.g. `"127.0.0.1:8083:8080"` — and keep the `127.0.0.1:` prefix. Do not drop it
to bind on all interfaces.

## Deploying to Azure

The app runs on **Azure Container Apps** (ACA). A push to `main` (or a manual
run of the CI workflow from `main`) builds the app once on a GitHub-hosted
`ubuntu-latest` runner, pushes a
commit-tagged image to GHCR, imports that exact image into an existing Azure
Container Registry, and deploys it into an existing Container Apps managed
environment via `deploy/bicep/main.bicep`.

ACA is used rather than App Service because a fresh subscription ships with **0
App Service compute quota** (which even the Free tier counts against), whereas
Container Apps uses a separate quota model that works without a quota request.

- The image is pulled by a **user-assigned identity** holding **AcrPull** on the
  registry — no registry credentials are stored.
- **`minReplicas: 1`** keeps one replica always running so the in-process
  refresh worker stays alive.
- The GitHub token is a container-app **secret** (`github-token`), written from
  the `DASHBOARD_GH_TOKEN` GitHub secret on each deploy. The snapshot path is
  baked into the image (`/app/data`, ephemeral — it rebuilds within
  `RefreshSeconds` of a restart).

### Deployer-specific configuration (no infra identifiers in source)

The Bicep template and CI workflow carry **no** subscription, resource-group,
registry, or identity literals. The CI deploy reads them from **GitHub Actions
repository Secrets and Variables** (Settings → Secrets and variables → Actions).
The infra identifiers are kept as **Secrets** — not because an RG name or
resource ID is itself sensitive, but so they are **masked in the (public) Actions
logs** rather than echoed in the `az` command lines. Only the public custom
domain is a plain **Variable**. Set them once per deployment:

**Secrets** (masked everywhere in logs):

| Secret | Example | What |
|---|---|---|
| `AZURE_CLIENT_ID` / `AZURE_TENANT_ID` / `AZURE_SUBSCRIPTION_ID` | *(GUIDs)* | OIDC login for the deploy identity (set by the bootstrap script). |
| `DASHBOARD_GH_TOKEN` | *(PAT)* | Fine-grained PAT fallback, written into the container-app secret on each deploy (set by the bootstrap script). Use `Contents: Read and write` when the merge endpoint is enabled. |
| `AZURE_RESOURCE_GROUP` | `rg-myapp-prod` | Resource group the container app is deployed into (set by the bootstrap script). |
| `CI_ADMIN_KEY` | *(random, at least 16 characters)* *(optional)* | Written into the container-app secret `admin-key` on each deploy (`Admin__AdminKey`). Lets a server-side client use the admin snapshot and merge endpoints. Unset, the deploy omits the secret and no key is accepted. |
| `CI_IDE_API_KEY` | *(random, at least 32 characters)* | Written into the container-app secret `ci-ide-api-key` on each deploy. Must be non-empty with no leading or trailing whitespace, or the deploy fails (`ci.yml`). |
| `DASHBOARD_GH_APP_PRIVATE_KEY` | *(PEM contents)* *(optional)* | GitHub App private key. With the `DASHBOARD_GH_APP_ID` variable it selects GitHub App mode; the deploy writes it to `GitHubApp__PrivateKeyPem`. |
| `CORS_ALLOWED_ORIGINS` | *(origins)* *(optional)* | Origins passed to the `corsAllowedOrigins` Bicep array, emitted as `Cors__AllowedOrigins__N`. |
| `ACR_NAME` | `myregistry` | Registry that receives the image imported from GHCR. |
| `ACR_LOGIN_SERVER` | `myregistry.azurecr.io` | Login server the image is pulled from. |
| `ACA_ENVIRONMENT_ID` | `/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.App/managedEnvironments/<env>` | Existing managed environment that hosts the app. |
| `PULL_IDENTITY_ID` | `/subscriptions/<sub>/.../userAssignedIdentities/<id>` | User-assigned identity holding AcrPull. |
| `CUSTOM_DOMAIN_CERT_ID` | `/subscriptions/<sub>/.../managedCertificates/<cert>` *(optional)* | Managed cert for the custom domain (see note below). |

**Variables** (public, not masked):

| Variable | Example | What |
|---|---|---|
| `DASHBOARD_GH_APP_ID` | *(numeric App ID)* *(optional)* | GitHub App ID; sets `GitHubApp__AppId`. Used with the `DASHBOARD_GH_APP_PRIVATE_KEY` secret. |
| `ENTRA_TENANT_ID` | `00000000-0000-0000-0000-000000000000` *(optional)* | Directory whose users may sign in; sets `Entra__TenantId`. The deploy fails if `ENTRA_CLIENT_ID` is not set too. |
| `ENTRA_CLIENT_ID` | `00000000-0000-0000-0000-000000000000` *(optional)* | Application (client) ID of the board's app registration; sets `Entra__ClientId`. The deploy fails if `ENTRA_TENANT_ID` is not set too. |
| `CUSTOM_DOMAIN_NAME` | `ci.example.org` *(optional)* | Custom domain for the ingress — already public (it is the URL). Leave **unset/empty** to serve on the generated FQDN. |

> **Admin access is closed by default.** With neither `CI_ADMIN_KEY` nor the `ENTRA_*`
> variables set, the deploy succeeds, the public board works, and the private snapshot and
> merge endpoints answer every caller with `401`.

> **Custom domain.** A managed certificate cannot be provisioned inline in Bicep
> (chicken-and-egg with the binding), so bind the domain once out-of-band with
> `az containerapp hostname bind`, then copy the resulting managed-cert resource
> ID into `CUSTOM_DOMAIN_CERT_ID`. Declaring both in the Bicep means incremental
> deploys **preserve** the binding instead of stripping it. With
> `CUSTOM_DOMAIN_NAME` empty, the binding is skipped entirely.

### One-time setup

> **Bootstrap before the first push to `main`.** The `deploy` job fires on every
> push to `main` — including the merge commit that first lands this pipeline. If
> the bootstrap has not run, that first deploy fails at `azure/login` (no
> secrets). It is harmless and self-recovering, but to avoid a confusing red
> first run, complete the steps below before merging.

1. Authenticate locally: `az login` and `gh auth login`.
2. Create the fine-grained PAT (see **GitHub**).
3. From the repo root, run the bootstrap once (PowerShell 7). It creates a
   resource group, an Entra app with a GitHub OIDC federated credential, grants
   it Contributor on that group, and sets five repository **Secrets**
   (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`,
   `DASHBOARD_GH_TOKEN`, `AZURE_RESOURCE_GROUP`):

   ```
   ./scripts/bootstrap-azure.ps1 -GitHubToken '<the-PAT>'
   ```

4. Set the remaining infra **Secrets** from the table above (`gh secret set
   ACR_NAME --body '...'`, etc.) and the `CUSTOM_DOMAIN_NAME` **Variable**.
   On Windows, set values that start with `/` (the resource IDs) from
   **PowerShell**, not Git Bash — Bash rewrites a leading slash into a path.
5. Ensure the deploy identity can build into the registry and deploy into the
   target environment's resource group. If the registry / managed environment
   live in a **different** resource group from the one the bootstrap created,
   grant the deploy identity Contributor on that group too:

   ```
   az role assignment create --assignee <AZURE_CLIENT_ID> --role Contributor --scope /subscriptions/<sub>/resourceGroups/<rg>
   ```

6. Push to `main` (or run **Actions → CI → Run workflow**). The `deploy` job
   builds the image, deploys the container app, and probes it.

### Secret rotation

Every runtime secret follows the same shape: a **GitHub Actions secret** is the
source of truth, and the deploy writes it into a **container-app secret** that
backs an environment variable. Rotating any of them is therefore "update the
Actions secret, redeploy".

| Actions secret | Container-app secret | Env var | What it is |
|---|---|---|---|
| `DASHBOARD_GH_TOKEN` | `github-token` | `GitHub__Token` | Fine-grained PAT fallback; `Contents: Read and write` is required for merging. Ignored in production GitHub App mode. |
| `CI_ADMIN_KEY` *(optional)* | `admin-key` | `Admin__AdminKey` | Shared key for `/api/dashboard/snapshot/admin` and `/api/dashboard/merge`, as an alternative to Microsoft sign-in. Any client that calls either endpoint **must present the same value**. Rotate both together or admin calls start returning 401. |

To rotate either:

1. Generate the new value (a new fine-grained PAT, or a new random admin key).
2. `gh secret set DASHBOARD_GH_TOKEN --body '<new-PAT>'` (or `CI_ADMIN_KEY`).
   For the admin key, set the **same** value on every client that calls either
   admin endpoint in the same change.
3. Re-run the CI workflow on `main`. The deploy rewrites the container-app secret.

To stop accepting an admin key, work in two deploys:

1. Set the `CI_ADMIN_KEY` Actions secret to a new random value that nobody holds, and re-run
   the CI workflow. From here the old key is refused.
2. Delete the `CI_ADMIN_KEY` Actions secret and re-run the CI workflow. The deploy then leaves
   the `admin-key` secret out of the container app.

Step 2 has not been tried yet. Container Apps may refuse to drop a secret that an active
revision still uses. If that deploy fails, set `CI_ADMIN_KEY` to another random value that
nobody holds and redeploy. That refuses everyone just as well.

Microsoft sign-in has no secret to rotate.

> ACA caches secrets on the running revision: if you rotate an Actions secret
> without a full redeploy, restart the revision (`az containerapp revision
> restart`) for the new value to take effect.

#### Rotation log

- **2026-07-28 — `CI_ADMIN_KEY` local exposure (rotated 2026-08-18).** The
  `CI_ADMIN_KEY` value was mistakenly pasted into this repo's local `.env` as
  `GITHUB_TOKEN`. Exposure was **local-only**: the `.env` file is gitignored,
  the value never left the machine, and the entry has since been replaced with
  a real PAT. Rotation (executed 2026-08-18 — see the next entry) is a
  **two-sided change**: set the
  new value as the `CI_ADMIN_KEY` Actions secret here **and** in every other
  service that sends it as `X-Admin-Key`, then redeploy them close together. The
  admin snapshot returns 401 in the gap between the deploys, and a client that
  resolves its key from a Key Vault secret only does so at revision start, so
  each side needs a full redeploy (or a revision restart) for the new key to
  take effect.
- **2026-08-18 — rotation executed.** New key generated and set as the
  `CI_ADMIN_KEY` Actions secret in both places, then both services redeployed
  (ci-backend run 32189969489, deploy `fixportal-prod`). Verified: ci-backend
  ACA secret `admin-key` matches the new value; `GET /api/dashboard/snapshot/admin`
  returns 200 with the new key and 401 with a wrong key; the client's Key Vault
  secret was updated and its new revision resolved it at start.

## Validation

1. Open `https://<fqdn>/board` and confirm the board renders. Use `/board` and not `/`: this
   host used to answer `/` with a permanent redirect, which a browser may still remember.
   Then check the sign-in settings the board will use:

   ```
   curl -i https://<fqdn>/api/dashboard/auth
   ```

   - `200 OK` with the directory, client and scope when sign-in is configured, or
   - `204 No Content` when it is off.
2. Call the snapshot endpoint and check the status:

   ```
   curl -i https://<fqdn>/api/dashboard/snapshot
   ```

   - `204 No Content` before the first successful refresh, or
   - `200 OK` with a JSON snapshot once a refresh has completed (within
     `Dashboard:RefreshSeconds` of startup).
3. Click a workflow chip to confirm it deep-links to the right GitHub Actions run.

If a card shows "unknown" after the first refresh window, the token most likely
lacks the permission for that data type — recheck the **Permission ↔ data
mapping** note under **GitHub**. If a previously-valid token expires or GitHub is
briefly unreachable, the refresh logs the failure and **keeps the last known
good snapshot** rather than blanking the board; the ageing "updated … ago"
timestamp signals the staleness until the next good refresh.

> `/scalar` and `/openapi` are mapped only in the Development environment, so
> they are not available on a production deployment by design.
