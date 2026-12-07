# The Twin's Own Octopus Project

The twin's release pipeline is defined in this repository and applied to Octopus space `Spaces-355` (clearmeasure.octopus.app) by [`.github/workflows/octopus-config.yml`](../.github/workflows/octopus-config.yml). The workflow plans on pull requests and applies on `main`. It uses the existing `OCTOPUS_URL` and `OCTOPUS_API_KEY` repository secrets (service account `ai-ops`, a Space Manager in `Spaces-355`); no API key, account or team was created for it.

## What the Terraform Creates, and What It Only Reads

Created and owned by the twin (`deploy/octopus/terraform`):
- **Project** `cmdemo1-digitaltwin`, in the existing Default Project Group, untenanted, allowing deployments with no targets.
- **Lifecycle**: the project is promoted on the existing shared `cmdemo1-lifecycle` (looked up by name, never changed): `tdd` automatic, `uat` and `prod` manual (#77). The twin's former own lifecycle `cmdemo1-digitaltwin lifecycle` was retired outside this module by Dec 6, 2026; a `removed` block (destroy = false) forgets it so an apply does not recreate it.
- **Project variables**:
  - 11 string variables (resource group, app, registry, image `<acr>.azurecr.io/cmdemo1/digitaltwin:#{Octopus.Release.Number}`, Octopus URL and space, Event Grid switch, slug, GitHub org, platform file, rollout environment).
  - 8 sensitive variables, holding the same values as the repository secrets: `Azure.*`, `Twin.OctopusApiKey`, `Twin.GitHubPat`, `Twin.WebhookSecret`, `Twin.ApiKey`.
- **Deployment process**: four Bash steps in the order below. Each runs on the `Hosted Ubuntu` pool in `octopusdeploy/worker-tools:6.6.5-ubuntu.24.04` from the `docker-hub` feed, the same setup cmdemo1's projects use, with the package `cmdemo1-digitaltwin` from the built-in feed.

| Step | Environments | What it does |
| --- | --- | --- |
| Preflight release candidate | tdd, uat, prod | Gate. The image `cmdemo1/digitaltwin:<release>` must be in ACR. A Bicep what-if of the release for this environment's twin must delete nothing |
| Deploy twin | tdd, uat, prod | `deploy/scripts/deploy-twin.sh` with `TWIN_ENVIRONMENT` = the Octopus environment: cancels a running rebuild (ADR-064; a deploy or revert is never blocked by one), deploys, and waits until the revision serves the release number |
| Register hooks and subscriptions | prod | `scripts/register-hooks.sh`, idempotent |
| Verify twin | tdd, uat, prod | `deploy/scripts/verify-twin.sh`: Healthy, serving this release, MCP answering; capacity alarms. tdd and uat also run `deploy/scripts/replay-check.sh` (bounded check only; no rebuild, ADR-064) |

### One Twin Instance per Environment (#77)

| | tdd | uat | prod |
| --- | --- | --- | --- |
| Container App | `ca-cmdemo1-twin-tdd` | `ca-cmdemo1-twin-uat` | `ca-cmdemo1-twin` |
| Size | 0.5 vCPU / 1 GiB, 1 replica | 0.5 vCPU / 1 GiB, 1 replica | 1 vCPU / 2 GiB, 1 replica |
| Database (shared server `sql-cmdemo1-twin-*`) | `sqldb-cmdemo1-twin-tdd`, Basic | `sqldb-cmdemo1-twin-uat`, Basic | `sqldb-cmdemo1-twin`, Basic |
| Intake queue (shared namespace `sb-cmdemo1-twin`) | `twin-intake-tdd` | `twin-intake-uat` | `twin-intake` |
| Key Vault secrets (shared vault) | `twin-api-key-tdd`, `webhook-secret-tdd` | `twin-api-key-uat`, `webhook-secret-uat` | the `Twin.ApiKey` and `Twin.WebhookSecret` project variables |
| Mirrors (ADR-055) | all stages | all stages | all stages |
| Polling, live webhooks, raw archive | on (own hooks, `raw-intake-archive-tdd`) | on (own hooks, `raw-intake-archive-uat`) | on |

All three are in `rg-cmdemo1-nonprod`, which is where the twin stays (ADR-056). The tdd and uat secrets are generated once by `deploy/scripts/twin-env-secrets.sh` on first deploy and are never printed. With `mirrorEnvironment=false` (`TWIN_MIRROR_ENVIRONMENT=false`), tdd and uat go back to proving releases only: no polling or webhooks, scale to zero.

Replay checks (`replay-check.sh`), required in tdd and uat before a release is promoted:
1. Three signed test webhooks are captured and processed into the journal, and intake settles with zero dead letters.
2. Replay (ADR-057/058/064), every environment: the bounded check. The newest processed raw events (`REPLAY_WINDOW`: 2000 in tdd, 5000 elsewhere) are normalized twice and must give identical facts. Facts missing from the live journal are reported as a warning. This takes a few minutes. No rebuild runs in a deploy: journal rows from before ADR-055 are reported with a pointer to the maintenance job.

Runbook "Journal compaction" (ADR-068, `deploy/octopus/terraform/runbook.tf`): in tdd, uat and prod, journal retention one day per call until no backlog is left, then reorganize, then raw retention (`deploy/scripts/journal-retention.sh`, `raw-retention.sh`, embedded in the step). Scheduled Sundays, Central time: tdd 02:45, uat 03:15, prod 03:45. The octopus-config workflow publishes its snapshot after every apply. The "Twin maintenance" workflow is the manual fallback.

Rebuilds (a forced semantic rebuild, or the full double rebuild) run only from the "Twin maintenance" workflow (`deploy/scripts/twin-rebuild.sh`), on demand.

Read only, never changed: the `tdd`, `uat` and `prod` environments, the Default Project Group, the `Hosted Ubuntu` worker pool, and the `docker-hub` and built-in feeds. No other project, lifecycle, team or user is touched.

State is kept in the private `tfstate` container of the twin's storage account in `rg-cmdemo1-nonprod`. It contains the sensitive project variables; only the deploying principal can read it.

## How a Release Flows

1. A push to `main` builds the release candidate: the image `1.0.<run>` in ACR, plus the package `cmdemo1-digitaltwin.1.0.<run>.zip`.
2. The `octopus-release` job uploads the package to the built-in feed and creates release `1.0.<run>`. The lifecycle deploys it to tdd automatically. When tdd succeeds, the job deploys the release to uat, and when uat succeeds, to prod (both are manual phases on `cmdemo1-lifecycle`, promoted the way the other cmdemo1 projects are). The job fails, and promotes no further, as soon as one deployment fails.
3. The `deploy` job no longer deploys. It runs the twin's end-to-end checks against what Octopus rolled out.

To go back to direct deploys from GitHub Actions, set the repository variables `TWIN_DEPLOY_VIA_OCTOPUS=false` and `TWIN_OCTOPUS_RELEASES=false`.

## How the Twin Sees Its Own Deployments

The twin subscribes to every event category in the space, so its own releases and deployments are ingested like any other. They map to the `twin-observer` pipeline, so they never count as cmdemo1 deployments: not in change chains, DORA metrics, stage cards or alerts. `TwinOwnDeploymentTests` covers this.
