// Deploys the dashboard as an Azure Container App into an EXISTING Container Apps
// managed environment, pulling its image from an existing registry via a
// user-assigned identity that holds AcrPull. Container Apps is used (rather than
// App Service) because it shares quota with the rest of a typical estate and runs
// a single always-on replica for the in-process refresh worker.
//
// The environment-specific resource IDs below have no defaults: supply them at
// deploy time (the CI workflow passes them from GitHub Actions repository
// variables — see operator-handoff.md). This keeps deployer-specific identifiers
// out of source so the template is reusable as-is.

@description('Azure region.')
param location string = 'uksouth'

@description('Container app name (also the ingress hostname prefix).')
param appName string = 'fixportal-ci-backend'

@description('Resource ID of the existing Container Apps managed environment to host this app.')
param managedEnvironmentId string

@description('ACR login server the image is pulled from (e.g. myregistry.azurecr.io).')
param acrLoginServer string

@description('Resource ID of the user-assigned identity holding AcrPull on the registry.')
param pullIdentityId string

@description('Full container image reference (login-server/repo:tag).')
param image string

@description('GitHub org/owner that hosts the tracked repos.')
param gitHubOwner string

@description('Fine-grained GitHub PAT. Contents: Read and write enables the admin merge endpoint; other required repository permissions stay read-only.')
@secure()
param gitHubToken string

@description('''GitHub App ID. Optional — empty keeps PAT authentication.
Supplied together with gitHubAppPrivateKey, this authenticates API calls as an App
installation instead. Required to read check runs at all: a fine-grained PAT is refused
on statusCheckRollup and has no "Checks" permission to grant. It also gives the dashboard
its own GraphQL points budget instead of sharing a human's.''')
param gitHubAppId string = ''

@description('PEM contents of the GitHub App private key. Optional — empty keeps PAT authentication.')
@secure()
param gitHubAppPrivateKey string = ''

@description('''Shared key for the /api/dashboard/snapshot/admin and /api/dashboard/merge endpoints.
Optional: a client that holds the key sends it as the X-Admin-Key header. Empty turns the key
off, which leaves Microsoft sign-in as the only way in.''')
@secure()
param adminKey string = ''

@description('''Microsoft Entra directory (tenant) ID. Optional. Supplied together with entraClientId, it
lets users who hold the CiAdmin app role use the admin endpoints.''')
param entraTenantId string = ''

@description('Microsoft Entra application (client) ID of the board. Optional. No effect without entraTenantId.')
param entraClientId string = ''

@description('Shared key for the authenticated CI IDE integration API.')
@secure()
param ideApiKey string

@description('Background refresh cadence in seconds. ETag conditional GETs keep a tight cadence within the GitHub rate budget (304s are not billed).')
param refreshSeconds int = 30

@description('''Origins permitted to GET the snapshot cross-origin (the FixPortal SPA).
Emitted as Cors__AllowedOrigins__N env vars and read by the API's CORS policy.
Empty (the default) allows no cross-origin reads.''')
param corsAllowedOrigins array = []

@description('Custom domain bound to the ingress (empty — the default — disables the binding and serves on the generated FQDN).')
param customDomainName string = ''

@description('''Resource ID of the Azure-managed certificate for the custom domain.
Created out-of-band by `az containerapp hostname bind` (managed certs cannot be
provisioned inline in Bicep — chicken-and-egg with the binding). Must be declared
here so incremental deployments preserve the binding instead of stripping it.
Leave empty when customDomainName is empty.''')
param customDomainCertificateId string = ''

var enableCustomDomainBinding = !empty(customDomainName) && !empty(customDomainCertificateId)

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${pullIdentityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: managedEnvironmentId
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        // Declared so incremental `az deployment group create` runs preserve the
        // binding. The cert is created out-of-band (see customDomainCertificateId).
        // The binding is only emitted when both custom-domain settings are present.
        customDomains: enableCustomDomainBinding ? [
          {
            name: customDomainName
            bindingType: 'SniEnabled'
            certificateId: customDomainCertificateId
          }
        ] : null
      }
      registries: [
        {
          server: acrLoginServer
          identity: pullIdentityId
        }
      ]
      secrets: concat([
        {
          name: 'github-token'
          value: gitHubToken
        }
        {
          name: 'ci-ide-api-key'
          value: ideApiKey
        }
      ],
      // Only declared when supplied: an empty secret value is rejected by Container Apps,
      // so the admin key and the App credentials must be absent rather than blank when
      // unconfigured.
      empty(adminKey) ? [] : [
        {
          name: 'admin-key'
          value: adminKey
        }
      ],
      empty(gitHubAppPrivateKey) ? [] : [
        {
          name: 'github-app-private-key'
          value: gitHubAppPrivateKey
        }
      ])
    }
    template: {
      containers: [
        {
          name: 'dashboard'
          image: image
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          // /api/live fails only when no snapshot has been published for 20 refresh cycles
          // (floor 15 minutes) and no credential error explains it, so a slow GitHub refresh,
          // a cold start or a revoked token cannot restart-loop the app; 3 misses at 30s
          // spacing then restarts a genuinely stalled loop. Never point these at /api/health.
          probes: [
            {
              type: 'Startup'
              httpGet: {
                path: '/api/live'
                port: 8080
              }
              periodSeconds: 10
              failureThreshold: 10
              timeoutSeconds: 5
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/api/live'
                port: 8080
              }
              periodSeconds: 30
              failureThreshold: 3
              timeoutSeconds: 5
            }
          ]
          // CORS origins are appended as Cors__AllowedOrigins__N entries. They live
          // in the template (not set out-of-band) so an incremental deployment can't
          // strip them — the env array is fully managed here.
          env: concat([
            {
              name: 'GitHub__Owner'
              value: gitHubOwner
            }
            {
              name: 'GitHub__Token'
              secretRef: 'github-token'
            }
            {
              name: 'IdeIntegration__ApiKey'
              secretRef: 'ci-ide-api-key'
            }
            {
              name: 'Dashboard__RefreshSeconds'
              value: string(refreshSeconds)
            }
            {
              name: 'ReviewSignals__Reviewers__0__Name'
              value: 'CodeRabbit'
            }
            {
              name: 'ReviewSignals__Reviewers__0__BotLogin'
              value: 'coderabbitai'
            }
            {
              name: 'ReviewSignals__Reviewers__0__RequiredLabel'
              value: 'review-high'
            }
            // An owner's deliberate waiver (e.g. an estate re-sync opened with
            // `@coderabbitai ignore`): without it the tier keeps CodeRabbit required while
            // it has been told never to run, so the pill holds Pending and the PR never
            // reads ready. Only relaxes Pending; open findings still block.
            {
              name: 'ReviewSignals__Reviewers__0__WaivedLabel'
              value: 'review-waived'
            }
            // The same waiver, read from CodeRabbit's own directive in the description.
            // Honoured only when an org owner or member wrote the PR.
            {
              name: 'ReviewSignals__Reviewers__0__WaivedBodyDirective'
              value: '@coderabbitai ignore'
            }
            {
              name: 'ReviewSignals__Reviewers__1__Name'
              value: 'Gitar'
            }
            {
              name: 'ReviewSignals__Reviewers__1__BotLogin'
              value: 'gitar-bot'
            }
            // Gitar reports findings as review threads but announces a clean result as a
            // plain issue comment, so without this it holds Pending on every PR it passes
            // -- on exactly the PRs that are ready to merge.
            {
              name: 'ReviewSignals__Reviewers__1__CommentsCountAsParticipation'
              value: 'true'
            }
            // The three GitHub scanning products below are PublicOnly: paid on private
            // repositories and switched off org-wide on 2026-08-04, free and enabled on
            // public ones. Without the flag their endpoints 403/404 on every private repo,
            // which reads as Pending -- a state a private repo can never leave, so it
            // pinned every private pull request to "not ready".
            {
              name: 'ReviewSignals__Reviewers__2__Name'
              value: 'CodeQL'
            }
            {
              name: 'ReviewSignals__Reviewers__2__Source'
              value: 'CodeScanning'
            }
            {
              name: 'ReviewSignals__Reviewers__2__PublicOnly'
              value: 'true'
            }
            // GitHub Code Quality is a ReviewThreads reviewer, and its two halves come from
            // different places -- both observed on this repo's PR #85 (2026-08-12):
            //   * Findings arrive as REVIEW THREADS under login 'github-code-quality'
            //     (two on that PR), and NOT as alerts: code-scanning/alerts returned 0 open
            //     at the same moment. So the CodeQL reviewer above does not cover it.
            //   * It is nonetheless delivered BY the code-scanning pipeline -- the run named
            //     "Code Quality: PR #85" has path dynamic/github-code-scanning/codeql -- and
            //     it says NOTHING when it finds nothing. Hence
            //     CodeScanningCheckCountsAsParticipation: the successful scan check is the
            //     only available evidence it ran on a clean pull request. Without it the
            //     pill holds Pending on exactly the PRs that are ready to merge.
            {
              name: 'ReviewSignals__Reviewers__3__Name'
              value: 'Code Quality'
            }
            {
              name: 'ReviewSignals__Reviewers__3__BotLogin'
              value: 'github-code-quality'
            }
            {
              name: 'ReviewSignals__Reviewers__3__CodeScanningCheckCountsAsParticipation'
              value: 'true'
            }
            {
              name: 'ReviewSignals__Reviewers__3__PublicOnly'
              value: 'true'
            }
            // Repository-scoped, not pull-request scoped: the secret-scanning alerts route
            // takes no ref filter, so an open alert shows on every open PR in that repo.
            // Deliberate -- a leaked credential is not fixed by merging somewhere else.
            {
              name: 'ReviewSignals__Reviewers__4__Name'
              value: 'Secret Scanning'
            }
            {
              name: 'ReviewSignals__Reviewers__4__Source'
              value: 'SecretScanning'
            }
            {
              name: 'ReviewSignals__Reviewers__4__PublicOnly'
              value: 'true'
            }
          ], map(range(0, length(corsAllowedOrigins)), i => {
            name: 'Cors__AllowedOrigins__${i}'
            value: corsAllowedOrigins[i]
          }),
          empty(adminKey) ? [] : [
            {
              name: 'Admin__AdminKey'
              secretRef: 'admin-key'
            }
          ],
          // Sign-in only when both halves are supplied: the app refuses to start on one.
          empty(entraTenantId) || empty(entraClientId) ? [] : [
            {
              name: 'Entra__TenantId'
              value: entraTenantId
            }
            {
              name: 'Entra__ClientId'
              value: entraClientId
            }
          ],
          // App credentials only when both halves are supplied. Half-configured must look
          // UNCONFIGURED to the app, which then falls back to the PAT rather than starting
          // up and failing every request with an unsigned JWT.
          empty(gitHubAppId) || empty(gitHubAppPrivateKey) ? [] : [
            {
              name: 'GitHubApp__AppId'
              value: gitHubAppId
            }
            {
              name: 'GitHubApp__PrivateKeyPem'
              secretRef: 'github-app-private-key'
            }
          ])
        }
      ]
      // Single fixed replica: the in-process refresh worker must stay running,
      // and the snapshot is held in-container (no scale-out coordination).
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

output fqdn string = app.properties.configuration.ingress.fqdn
output appName string = app.name
