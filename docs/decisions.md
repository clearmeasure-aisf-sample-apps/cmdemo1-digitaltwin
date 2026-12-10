# Architectural Decisions — `cmdemo1-digitaltwin`

This document records the architectural, infrastructure, and modeling decisions made while building and deploying the `cmdemo1` DevOps Digital Twin.

---

## ADR-001: Target Framework — .NET 11.0 GA (`net11.0`)

- **Context**: Prompt specifies `.NET 11` (newest SDK available, or preview if not GA).
- **Observation**: `.NET 11.0.100` (runtime `11.0.0`, released 2026-11-10) is GA along with `Microsoft.EntityFrameworkCore.* 11.0.0`, `Microsoft.AspNetCore.Mvc.Testing 11.0.0`, and `mcr.microsoft.com/dotnet/{sdk,aspnet}:11.0` container images.
- **Decision**: Target `net11.0` across all projects (`global.json` pins `11.0.100` with `rollForward: latestFeature`, `Directory.Build.props` enables `TreatWarningsAsErrors` and `AnalysisLevel=latest-recommended`).
- **Consequences**: Zero fallback to .NET 10 needed; full C# 14 / .NET 11 minimal APIs, `TimeProvider`, `[LoggerMessage]` source generators, and `ModelContextProtocol.AspNetCore 2.4.0` support.

---

## ADR-002: Twin Placement One Level Above `cmdemo1`

- **Context**: Jeffrey Palermo's architecture intent requires the digital twin to sit **one level above** `cmdemo1` so it observes `cmdemo1` rather than becoming a deployable inside `cmdemo1-system` (avoiding a circular "twin of a twin").
- **Decision**:
  - Model the explicit hierarchy: `Platform` (`Clear Measure Demo Platform`) > `System` (`cmdemo1`) > `Pipelines` (`app-ui`, `app-dashboard`, `system-gitops`, `measurement-scorecard`, `factory-agentic`) > `DeploymentStages` (`tdd`, `uat`, `prod`, `pool`) > `HostingBoundaries` (`cae-cmdemo1-tdd`, `cae-cmdemo1-prod-ekdi`, `swa-centralus`) > `Workloads / Revisions / AzureResources`.
  - Model `cmdemo1-digitaltwin` as `IsTwinObserver = true` (`PlatformObserver` directly under `Platform`), explicitly outside `cmdemo1`'s deployable list.
  - Still register a GitHub repo webhook on `cmdemo1-digitaltwin` so pushes/CI runs on this repository are immediately observable on the Platform Observer strip and event ticker.

---

## ADR-003: Standalone Container Apps Environment (`cae-cmdemo1-twin`) Due to Deployment Stack Deny Assignments

- **Context**: Live inventory of `rg-cmdemo1-nonprod` revealed that `stack-cmdemo1-tdd` and `stack-cmdemo1-uat` apply `denyWriteAndDelete` deny assignments to `cae-cmdemo1-tdd`, `sql-cmdemo1-tdd-5tu77`, `sql-cmdemo1-uat-72l7x`, and all stack-owned resources, excluding only `id-cmdemo1-deploy-nonprod` (`a806a2b6-...`). Our deployment service principal is `Contributor` on `rg-cmdemo1-nonprod` and `rg-cmdemo1-prod` and is **not** in those `excludedPrincipals`.
- **Decision**:
  - Deploy the twin into its own dedicated Consumption Container Apps environment `cae-cmdemo1-twin` and Log Analytics workspace `log-cmdemo1-twin` inside `rg-cmdemo1-nonprod`, using incremental ARM deployment (`deploy-cmdemo1-twin`) rather than joining `cae-cmdemo1-tdd` or altering `cmdemo1` deployment stacks.
  - Pin `minReplicas: 1, maxReplicas: 1` on `ca-cmdemo1-twin` so it continuously receives webhooks and runs background reconciliation timers.

---

## ADR-004: Persistence — Dedicated Azure SQL (`Basic` 5 DTU) + EF Core

- **Context**: Storage must persist across Container App restarts and support full backfill/rebuild from live sources. Options considered:
  1. New DB on existing `sql-cmdemo1-tdd-5tu77`: blocked by `stack-cmdemo1-tdd` `denyWriteAndDelete`.
  2. SQLite on Azure Files SMB volume: `PRAGMA journal_mode=WAL` cannot safely run over Azure Files CIFS without file-locking risk (`SQLITE_BUSY` / I/O errors).
  3. Azure SQL Serverless free offer: `cmdemo1-system/infra/modules/sql.bicep` notes that an always-on polling workload exhausts the 100,000 vCore-seconds/month free allowance in ~2 days and then **auto-pauses** until next month unless set to `BillOverUsage`.
  4. Dedicated Azure SQL logical server `sql-cmdemo1-twin-<suffix>` (`centralus`, since `southcentralus` has subscription SQL provisioning restrictions) with `Basic` 5 DTU / 2 GB (`sqldb-cmdemo1-twin`).
- **Decision**: Use Option 4 — dedicated Azure SQL `Basic` (fixed ~$5/month, always-on, zero auto-pause risk, zero stack deny conflicts) with EF Core (`Microsoft.EntityFrameworkCore.SqlServer`) in production, and SQLite (`Microsoft.EntityFrameworkCore.Sqlite`) for fast local development and xUnit tests.
- **Secret Bootstrap without Owner RBAC**: Because the service principal has `Contributor` only (cannot create `Microsoft.Authorization/roleAssignments`), store the generated SQL admin password in an access-policy Key Vault (`kvcmdemo1twin<suffix>`, `enableRbacAuthorization: false`) so CI/CD stays 100% idempotent without manual secrets.

---

## ADR-005: Container Registry Auth via ACR Admin Credentials (`acrcmdemo1chu4gq`)

- **Context**: `acrcmdemo1chu4gq` is Basic SKU (ACR scope-map tokens require Premium SKU) and not protected by a deployment stack deny assignment. Our `Contributor` service principal cannot create `AcrPull` `roleAssignments` for a Managed Identity. Pushing to GHCR creates private packages by default with no REST API to mark them public.
- **Decision**: Push `cmdemo1/digitaltwin:<version>` to `acrcmdemo1chu4gq.azurecr.io`, enable the ACR admin user (`az acr update --admin-enabled true`), and pass the ACR password as a Container Apps secret (`acr-password`). Existing `cmdemo1` apps continue using their Managed Identities unaffected.

---

## ADR-006: Azure Event Grid Registration Limitation & Resource Graph Reconciliation Backstop

- **Context**: Live capability probing showed `Microsoft.EventGrid` is `NotRegistered` on subscription `4a4dfa6d-d434-4b9e-8a88-63bbf61cfb69`, and our RG-scoped `Contributor` service principal receives `AuthorizationFailed` (`Microsoft.EventGrid/register/action` over `/subscriptions/...`). Additionally, Azure Container Apps does not emit its own Event Grid system-topic events.
- **Decision**:
  - Implement `/hooks/azure` (including Event Grid `SubscriptionValidationEvent` handshake, CloudEvents `OPTIONS`, and `ResourceWrite/Delete/Action` normalization) AND maintain `infra/eventgrid.bicep` + `scripts/register-hooks.sh` so Event Grid system topics are automatically deployed whenever `Microsoft.EventGrid` is registered.
  - Treat **Azure Resource Graph (`resources` + `resourcechanges` 14-day timeline)** plus **ARM Container Apps & Revisions polling** as the guaranteed primary Azure observer. If a subscription Owner runs `az provider register --namespace Microsoft.EventGrid` and re-runs the deploy workflow, Event Grid push delivery activates automatically with zero code changes.

---

## ADR-007: DDD Bounded Contexts, Vocabulary, and State Axes

Following the domain research in the prompt's prior-art references:
- **Vocabulary**: Always use **platform** consistently across all domain concepts, UI copy, and APIs. Separate `DeploymentStage` (`tdd`, `uat`, `prod`, `pool`) from `HostingBoundary` (`cae-cmdemo1-tdd`, `cae-cmdemo1-prod-ekdi`) from `EnvironmentInstance`. Separate `SourceChange` (PR) from `DeliveryExecution` (Octopus deployment) from `Release` (Octopus snapshot).
- **Envelope & Idempotency**: Store every observation in an append-only `ObservedEvents` journal using a CloudEvents/CDEvents-style envelope keyed uniquely by `IdempotencyKey = "{source}:{sourceEventId}"`.
- **DORA Rules**: Match Octopus Insights semantics — a deployment with `HasGuidedFailure == true` counts as a failure in Change Fail Rate even when the server task ends `Success`; exclude `Pull requests` channel runs from production DORA metrics; compute Failed Deployment Recovery Time from failed completion to next success in the same project + stage.
- **Auth Boundaries**: Keep the dashboard (`/`, `/api/dashboard/state`, `/api/twin/summary`, `/api/twin/graph`, `/hubs/twin`, `/api/stream`, `/llms.txt`) public read for zero-friction wallboard viewing; protect query/admin endpoints (`/api/events`, `/api/pipelines`, `/api/environments/*`, `/api/drift`, `/api/workitems`, `/api/deployments`, `/api/metrics`, `/api/explain`, `/api/admin/*`) and the Streamable HTTP MCP endpoint (`/mcp`) with `X-Twin-Key: <TWIN_API_KEY>`; protect ingestion hooks with `WEBHOOK_SECRET` (HMAC-SHA256 for GitHub, `X-Webhook-Secret` header for Octopus, secret token for Azure Event Grid).

---

## ADR-008: GitHub Shared-Token Rate Budget (`<= 1,500 REST calls/hr`) & Conditional Caching

- **Context**: `GH_PAT` (`cm-ai-ops-bot`) is shared with `cmdemo1-workorders`, `cmdemo1-dashboard`, `cmdemo1-system`, and other automation. Early naive polling across 10 repositories + full Project #679 GraphQL queries every 60-120s risked exhausting the 5,000/hr core REST and GraphQL pools.
- **Decision**:
  1. **Webhooks First**: Rely on `/hooks/github` as the primary real-time feed. Webhook follow-up refreshes coalesce per-repository (`15s` window) and sync only that repository rather than polling all 10 repos.
  2. **Zero-Quota Public GitOps Reads**: Fetch `cmdemo1-system` files (`system.json`, `versions.json`, `status/*.json`) from `raw.githubusercontent.com` using `If-None-Match` ETags (0 `api.github.com` quota consumed).
  3. **Conditional ETag Requests**: Every `api.github.com` GET sends `If-None-Match`; `304 Not Modified` responses consume zero GitHub rate-limit quota and reuse the cached body.
  4. **GraphQL Batching**: Combine repository metadata, default branch head commits, recent PRs, open issue counts, and recent GitHub deployments across all repositories into a single aliased GraphQL query rather than ~40 separate REST calls.
  5. **Conservative Intervals**: Full backfill once at startup, incremental repo/actions reconciliation every **10 minutes** (`600s`, stretched 3x in backoff mode), and slim Project #679 GraphQL board reconciliation every **5 minutes** (`300s`).
  6. **Automatic Backoff & Pause**: Read `X-RateLimit-*` headers on every response. Below `1,000` remaining (or >= 900 twin calls/hr), enter `backoff` mode; below `500` remaining (or >= 1,400 twin calls/hr), enter `paused` mode until reset without clearing cached repository/webhook projections. Expose live quota metrics in `/api/twin/summary` (`gitHubQuota`) and the dashboard top bar.
  7. **CI/CD Restraint**: `scripts/register-hooks.sh` checks `/rate_limit` first, skips `PATCH` when an active hook already targets `/hooks/github`, and avoids tight polling loops in deployment scripts.

---

## ADR-009: Onion Architecture Project Layout

- **Context**: The original `Domain` / `Application` / `Infrastructure` split put every adapter (EF Core, GitHub, Octopus, Azure) in one project, and ports lived in Application, so nothing stopped the domain or use cases from depending on integration code.
- **Decision**:
  - `DigitalTwin.Core` holds the domain model, the deterministic normalizers and domain services, the intake model, and every port. It has no project or package references (BCL only).
  - `DigitalTwin.Application` holds use cases and references only Core (plus `Microsoft.Extensions.*` abstractions).
  - Each external dependency gets its own adapter project referencing only Core: `GitHub`, `Octopus`, `Azure`, `Probes` (HTTP probes of cmdemo1 endpoints), `Persistence` (EF Core), and `Messaging` (Wolverine).
  - `DigitalTwin.Api` is the only composition root. Each adapter exposes an `AddTwinXxx` registration plus its own options class (`GitHubOptions`, `OctopusOptions`, …), replacing the shared `TwinOptions`.
  - `ArchitectureTests` checks both the csproj references and the compiled assembly references. It fails the build if Core references anything, if Application references an adapter or an integration package, if adapters reference each other, or if a new `src/` project isn't classified.
- **Consequences**: The Application use cases depend only on ports, so the Wolverine handler calls the `IIntakeEventApplier` port (implemented in Application) instead of referencing Application from Messaging.

---

## ADR-010: Guaranteed Event Capture — Raw Intake Table + Wolverine Transactional Outbox

- **Context**: Before this change, webhooks normalized and wrote straight into the journal and acknowledged afterwards. A crash, bug or redeploy between receipt and write lost the event, and webhook senders only redeliver on a non-2xx response.
- **Decision**:
  - Webhook receivers only verify the signature or shared secret, wrap the raw body in a `RawIntakeEvent` (headers allowlisted, so signatures and secrets are never stored), and call `IIntakePublisher`.
  - `WolverineIntakePublisher` opens one SQL transaction. It inserts the gzipped raw row into `twin.raw_intake_events`, enlists Wolverine's outbox in the same transaction (`DatabaseEnvelopeTransaction`), publishes `TwinIntakeCaptured(rawEventId)`, and commits. The HTTP response is `200` only after the commit; any exception returns `503`.
  - Pollers, probes and drift reconciliation publish through the same path via `ObservedEventIntake`, which first drops idempotency keys already in the journal so raw volume and SQL load stay small.
  - `TwinIntakeCapturedHandler` → `IntakeEventApplier` normalizes deterministically, appends with dedupe on `IdempotencyKey`, pushes SignalR/SSE, and schedules coalesced follow-up refreshes (20s minimum per target, which keeps the GitHub rate budget unchanged).
  - Failures get 3 retries with cooldown (1s, 5s, 15s), then `MoveToErrorQueue` (Wolverine dead-letter table); the raw row records attempts and `dead_lettered_at`. Admin endpoints replay dead letters and rebuild the journal from the raw table.
- **Order independence**: when observations share an idempotency key, the journal keeps the earliest one (`ObservedEventPrecedence`: lowest `IngestedAt`, then a content tie-break). Live processing (parallel, retries, replays) and rebuild-in-capture-order therefore produce the same journal.
- **Consequences**: The raw table is the system of record and the event journal is a pure projection of it. Reconciled snapshots (repos, runs, deployments, Azure resources) remain current-state reads written by pollers; losing one is self-healing on the next poll, so they are not part of the rebuild.

---

## ADR-011: Transport — SQL Server Transport Now, Azure Service Bus by Configuration Later

- **Context**: `Microsoft.ServiceBus` is not registered on the subscription, and the deployment service principal is `Contributor` on the two resource groups only (it can't register providers or create role assignments).
- **Decision**: `Twin:Messaging:Transport` selects the transport:
  - `SqlServer`: Wolverine's SQL Server transport, a `wolverine.wolverine_queue_twin_intake` table in `sqldb-cmdemo1-twin`, polled every 1s. This is what the deployed twin uses.
  - `LocalDurable`: an in-process durable local queue backed by the same SQL message store, for dev and integration tests.
  - `AzureServiceBus`: queue `twin-intake` on `sb-cmdemo1-twin`, using a user-assigned managed identity (`id-cmdemo1-twin`, Service Bus Data Owner). `infra/servicebus.bicep` is deployed only when `deployServiceBus=true`, which also switches the container app's transport and identity. The emulator can be used through `ServiceBusConnectionString`.
  - The outbox, inbox, raw table and dead letters stay in SQL Server for every transport. The message only carries the raw-row ID, so switching transports needs no code change.
- **Consequences**: Enabling Service Bus requires a subscription Owner to run `az provider register --namespace Microsoft.ServiceBus` and grant `roleAssignments/write` (or pre-create the role assignment), then deploy with `deployServiceBus=true`.

---

## ADR-012: One Container App with Separated Hosted Services (Not Split Yet)

- **Context**: Splitting intake and processor into two container apps in `cae-cmdemo1-twin` was considered.
- **Decision**: Keep a single `ca-cmdemo1-twin` app. Intake (webhook endpoints), the processor (Wolverine listener), pollers (`TwinPollingHostedService`) and the follow-up scheduler run as separate hosted services, and `Twin:Messaging:ProcessorEnabled` / `Twin:EnableBackgroundWorkers` let the same image run as intake-only or processor-only.
- **Why**:
  - SignalR/SSE fan-out originates in the processor. A split would need a backplane (Azure SignalR or Redis, which means more providers and resources we can't register) or a notification queue back to the web app.
  - The webhook URL registered on 9 GitHub repos and in Octopus belongs to the web app.
  - The durability guarantee comes from commit-before-ack plus the SQL-backed queue, not from process isolation: a crashed processor loses nothing.
  - A second always-on app roughly doubles compute cost.
- **Consequences**: The split is configuration-only later (same image, two apps, different roles, `SqlServer` or `AzureServiceBus` transport). The integration test "processor down while webhooks arrive" already runs an intake-only host followed by a processor-only host against one database.

---

## ADR-013: Integration Tests on Real SQL Server via Testcontainers

- **Decision**: The integration tests use Testcontainers SQL Server (one container per run, a fresh database per test host) and Wolverine tracked sessions (`TrackActivity().ExecuteAndWaitAsync`) to wait for processing. They run with no Azure credentials, and `TWIN_TEST_SQLSERVER` can point them at an existing server. EF unit tests still use in-memory SQLite.
- **Covered**: duplicate delivery and webhook/poll overlap (captured 3 times, applied once); processor down while webhooks arrive (SQL Server transport, processed later); forced failure → 3 retries → dead letter → replay; rebuild from raw yields an identical journal; `503` when capture can't commit.

---

## ADR-014: Startup and Journal Hardening After the First Durable-Intake Deploy

- **What happened**: The first deploy of the durable intake (image `1.0.15`) crash-looped. Wolverine's envelope-storage schema migration exceeded the default 30s SQL command timeout on the Basic-tier database (DTU stayed below 60%, and there was no blocking). Each restart repeated the migration, so the old revision kept serving and the post-deploy checks ran against it. With a 600s timeout the same image migrated in about 110s and then started normally. Once live, the intake dead-lettered 3 poller batches with `DbUpdateException`: some observations (for example Octopus audit messages) exceeded the journal's column limits. The previous code's row-by-row fallback had silently dropped those observations.
- **Decision**:
  - Wolverine uses its own connection string with a minimum 300s command timeout (`Twin:Messaging:WolverineCommandTimeoutSeconds`). Intake capture keeps the normal timeout, so a stuck insert still returns `503` quickly.
  - The duplicate JasperFx resource-setup pass is removed, leaving one Wolverine storage migration per startup. The startup probe allows up to about 7.5 minutes.
  - The journal fits values to column limits using EF model metadata. Over-long idempotency keys get a deterministic SHA-256 suffix (collision-free and rebuild-stable), and full detail stays in `PayloadJson`. Dead-letter records keep the innermost exception message.
  - CI waits until the latest revision is ready and `/health` reports the build version before verifying, dumps revision logs if it isn't, and replays dead letters after a successful deploy.
  - The `Diagnose Digital Twin Container App` workflow (manual, read-only, secrets masked) is kept for revision status, logs, SQL tier/DTU and intake failures.

---

## ADR-015: Event Grid System Topics Managed in Code

- **Context**: `Microsoft.EventGrid` was registered on the subscription (by a subscription Owner) between 06:03 and 15:08 UTC on 2026-11-21. `register-hooks.sh` deployed `infra/eventgrid.bicep` automatically whenever it saw the provider as `Registered`, so the 15:08 and 15:40 deploys created and updated the Event Grid system topics and subscriptions in `rg-cmdemo1-nonprod` and `rg-cmdemo1-prod`, even though the instruction for this work was not to run Event Grid infra.
- **Decision**: The deploy now only reports the provider state and the existing system topics (read-only). Deploying Event Grid infra requires `ENABLE_EVENT_GRID_DEPLOY=true`, and the script no longer attempts `az provider register`. The topics and subscriptions that already exist were left in place: they deliver to `/hooks/azure`, and those events go through the durable intake like every other webhook.
- **Decision (Jeffrey, 2026-11-21)**: Keep `eg-twin-rg-cmdemo1-nonprod` and `eg-twin-rg-cmdemo1-prod` and manage them in code. `ENABLE_EVENT_GRID_DEPLOY` now defaults to `true` in `ci-deploy.yml` (a repo variable `ENABLE_EVENT_GRID_DEPLOY=false` turns it off). Before each deploy, `register-hooks.sh` runs `what-if` and refuses any Create/Delete of an existing topic. Afterwards it checks that the topic's resource ID and `metricResourceId` (assigned at creation) are unchanged (no recreate) and prints the subscription state and 24h delivery metrics. CI also proves the path end to end: a harmless tag change on the twin-owned `log-cmdemo1-twin` in `rg-cmdemo1-nonprod` must arrive through `/hooks/azure` and appear in the event journal.

---

## ADR-016: Event-Sourced Read Models (Pollers Are Event Producers Only)

- **Context**: Pollers wrote current-state tables directly, so a rebuild could restore only the event journal, and state history was lost.
- **Decision**:
  - The `ITwinStore` port no longer exposes read-model writes, and an architecture test enforces that.
  - Pollers report what they observe through `StateObservationPublisher`, which compares each entity's content hash with the projection's last hash (volatile fields excluded per kind in `StateKinds`). Only material changes become `twin.state.observed` events, captured through the durable intake like webhooks.
  - Upsert kinds emit one event per entity. Replace-set kinds (Azure resources, workloads, freezes, drift, webhook statuses) emit one event per scope carrying the complete set.
  - The projector in Persistence applies events latest-wins on (observation time, event key), tracked in `TwinProjectionVersions`. Re-applying is idempotent, so a crash between journal append and projection is harmless.
  - The intake listeners run sequentially, so live application order equals capture order, which is the order a rebuild replays.
  - On the first start, existing rows are seeded into the raw store as baseline state observations, so history outside the pollers' windows survives a rebuild.
- **Rebuild**: `/api/admin/rebuild` runs under a gate that pauses live application. It fingerprints every read model and the journal, clears them, replays the processed raw rows, fingerprints again, and reports `identical`. Rows still queued behind the gate are left for live processing. The rebuild runs detached, so an HTTP timeout cannot abort it.
- **Not projected**: ingestion cursors and the GitHub quota are operational telemetry.

## ADR-017: Time Travel by Folding State Observations

- **Context**: Point-in-time questions ("what was in uat at 14:00?", "which resources existed yesterday?") need state history. ADR-016 makes every read-model change an event, so the journal already holds that history.
- **Decision**:
  - Read models are reached through `ITwinReadModel`, implemented by the live store and by `PointInTimeReadModel`.
  - For `asOf`, `ITwinStore.GetLatestStateEventsAsync` returns the newest state observation per (kind, subject) at or before that instant: a `RANK()` window over the new `IX_ObservedEvents_StateAsOf` index on SQL Server. Drift additionally folds its full history, because the live projection keeps detection and resolution times.
  - The fold reuses the projection's latest-wins rule (`StateObservations.IsNewer`), so as-of-now equals the live tables, which a test checks.
  - `TwinQueryService` resolves `asOf` once per request into a `TwinReadScope` (model plus "now"), so DORA windows and relative ages are computed at that instant.
  - Built models are cached briefly per instant, which keeps a dashboard replay cheap.
- **Not historical**: ingestion cursors (empty as of a past instant), the GitHub quota and the intake queue are live operational telemetry.
- **Rebuild interplay**: live intake messages that cannot enter the projection gate within 20 seconds (a rebuild is running) throw `IntakeApplyDeferredException`, which Wolverine reschedules indefinitely instead of dead-lettering. A rebuild replays raw rows page by page: appending is earliest-wins and projecting is latest-wins, so batching gives the identical result with far fewer database round trips.

## ADR-018: Change Chains Anchored on Release Candidates

- **Context**: the dashboard showed each pipeline's current versions but not how one change moved through work, PR, build, release and the three stages, or where it failed.
- **Decision**:
  - `ChangeChainBuilder` (Core, pure) links read models into chains. The anchor is a release candidate: a pipeline's Octopus release or versioned build (`^\d+(\.\d+)+$`, so `-pr` environment builds are excluded).
  - cmdemo1 builds release candidates from PR branches before merge, so PRs link by merge commit or head branch. Work items link by the PR's linked issue, the branch's issue number, or the RC version.
  - Each stage keeps its latest attempt plus counts of attempts and failures, so a recovered failure stays visible.
  - The chain's correlation ids are the journal's own chain ids. A new `IX_ObservedEvents_ChainId` index serves the timeline lookup.
  - Chains are computed from whichever read model the request resolves to, so `asOf` applies unchanged.
  - The twin's own pipeline is excluded. The dashboard shows at most six chains, favoring ones that reached a build.

## ADR-019: Bounded Journal Payloads and a Cheap Rebuild on the Basic Tier

- **Context**: on the 5 DTU / 2 GB Basic database the journal grew to 668 MB within a day (71k events), almost all of it raw GitHub webhook bodies copied uncompressed into `PayloadJson`. A live rebuild then spent more than 20 minutes just streaming those payloads for its fingerprint, with live intake paused the whole time.
- **Decision**:
  - The journal keeps source payloads up to 4 KB. Larger ones become a stub with their size and SHA-256, because the raw intake table already keeps every original, compressed. Nothing reads source payloads from the journal; state observations keep theirs.
  - The rebuild clears tables with `TRUNCATE` instead of fully logged deletes.
  - The journal fingerprint is computed in the database, hashing payloads up to 16 KB and taking only the length of larger ones, so it never reads off-row LOB pages.
  - The public dashboard state no longer carries event payloads.
  - The live rebuild check runs only on a manual `verify_rebuild` run, in two passes: read models identical, then identical everywhere.
- **Open**: the raw intake table has no retention yet (about 86 MB after a day); it is the source of truth for rebuilds, so retention needs snapshots first.

## ADR-020: Source Event Catalog Verified Against Official Names

- **Context**: domain events were defined only implicitly by the normalizers. Nothing checked that the source event names exist, or showed which source events the twin drops.
- **Decision**:
  - `SourceEventCatalog` (Core) lists each exact source event (GitHub event + action, Octopus category, Event Grid event type, Resource Graph change type) with its twin event type, DDD domain event and bounded context.
  - Snapshots of the official names (GitHub docs, our Octopus instance's `/api/events/categories` and `/api/events/groups`, Microsoft Learn) live in `docs/sources`. Tests check catalog names against them, run each row through the normalizer, and generate the tables in `docs/event-mapping.md`.
  - Octopus categories journaled in volume under the generic fallback now have explicit mappings, as do the remaining Azure resource event types.
  - GitHub `release` deletion maps to `artifact.deleted`, not `artifact.published`.
- **Consequence**: the first rebuild after this change re-normalizes those journal entries under their new types. Read models are unaffected, which the two-pass rebuild check confirms.

## ADR-021: A Rebuild Never Drops State the Raw Store Cannot Reproduce

- **Context**: the first live rebuild that actually cleared tables (2026-11-22 01:57 UTC) came back with fewer rows than it started with, for example 1,216 to 282 pipeline runs. Two causes:
  - The baseline seeder used "no projection versions yet" as its "not seeded" signal. Webhook-driven refreshes had projected state before it ran, so rows from before event sourcing never reached the raw store.
  - Eight backfill batches were dead-lettered while an earlier rebuild held the projection gate (before deferral existed), so they were never processed.
- **Decision**:
  - The seeder records an explicit `projection-baseline` marker. It publishes only rows whose content hash differs from the projection, so running it late is safe.
  - Every rebuild first folds the raw store's state observations in memory, using the time-travel fold, and compares entity keys per kind with the live read models. It aborts without clearing anything if a live row cannot be reproduced, unless `force=true`.
  - `GET /api/admin/rebuild/preflight` exposes the same comparison read-only.
- **Recovery**: the lost rows are re-observed by the deploy's full backfill and the dead-letter replay. History older than the sources' API windows is no longer in the twin's read models, though the sources still hold it.

## ADR-022: Raw Intake Retention With a Blob Archive

- **Context**: the raw intake table is the system of record for rebuilds and grows by roughly 20k events a day. The database stays on the Basic tier, capped at 2 GB.
- **Decision**:
  - A daily retention job moves whole UTC days of processed raw events older than 30 days into a private, cool-tier Blob container (`stcmdemo1twin*`, `raw-intake-archive`), one gzip JSON-lines file per day.
  - Each day file is merged with any earlier file for that day, written completely before it replaces the old one, then read back and checked. Only after that are its rows deleted from SQL, so an interrupted run never loses events.
  - `RawIntakeHistory` feeds rebuilds and preflights from the archive first, then SQL, reading each event once.
  - Retention and rebuild never overlap: they share a `MaintenanceLock`.
- **Credentials**: the deploy principal has no `roleAssignments/write`, so Bicep reads the account key with `listKeys()` and passes it only as a Container App secret. It never appears in logs or the repository.
- **Locally**: the archive is a directory (`FileSystem` provider), so integration tests need no Azure.
- **Size budget (follow-up)**: measured live, the raw table grows by roughly 120 MB of compressed events a day, so 30 days can't stay in a 2 GB database. Retention therefore also archives the oldest complete days while the raw table exceeds `MaxRawMb` (500). The 30-day window is an upper bound, and the archive keeps the full history either way.
- **State volume (follow-up)**: most state observations on 2026-11-22 were churn, not change:
  - Work items alternated between two producers: the board sync and the `workitems.json` fallback.
  - Azure tags came back from Resource Graph with nondeterministic key order.
  - `containers.json` embeds a `generated` timestamp.
  - Webhook `lastDeliveryAt` changes on every delivery.

  The fallback now keeps the board's fields, payloads are canonicalized (`StableJson`), and `lastDeliveryAt` is volatile.

## ADR-023: Side-Table Rebuilds With an Atomic Swap

- **Context**: rebuilding in place paused live intake for the whole rebuild (about 7 minutes per pass on the Basic tier). Projections went stale meanwhile, every poll re-published changed state against stale hashes, and a deploy that landed mid-rebuild left tables half rebuilt.
- **Decision**:
  - The rebuild writes a fresh copy of the journal and read models into the `shadow` schema, created from the EF model (`ShadowTwinDbContext`), so keys and indexes match.
  - Live intake keeps applying to dbo. Rows processed meanwhile are replayed into the shadow in catch-up rounds; journal appends are earliest-wins and projections latest-wins, so order doesn't matter.
  - The final round runs under the projection gate, compares shadow and live fingerprints, and swaps all rebuilt tables into dbo with `ALTER SCHEMA … TRANSFER` in one transaction. Ingestion cursors stay put.
  - The swap happens only when the read models are identical, or with `force`; otherwise the shadow is discarded. This supersedes the preflight as the safety guard; the preflight remains available read-only.
- **Interruptions**: a cancel, an exception or a restart before the swap leaves live state untouched. The startup discards leftover shadow tables, and CI defers deploys while a rebuild runs.
- **Follow-up (live run 2026-11-22)**: intake kept flowing for the whole 27-minute rebuild, and the dashboard answered every request. The final step then timed out at the 30 s default: the journal fingerprint scanned about 300 MB of payloads, and the swap waited on readers. The shadow was discarded and live was untouched. The journal fingerprint now reads only two narrow covering indexes (idempotency keys, which embed the content hash for state observations; type, subject and time). Final-step commands allow 5 minutes.

## ADR-024: Signals and Configuration Changes From High-Value Source Events

- **Decision**: Octopus document events map by their related document type (deployment process, variable sets, interruptions, releases, runbooks, triggers, project settings). Journal events that explain a change attach to its chain stages as `ChainSignal`s at query time, matched by the journal's chain ids, so read models and rebuilds are unaffected. Octopus configuration changes are listed by `GET /api/config-changes` and MCP `get_config_changes`.
- **Shadow swap (phase 2 follow-up)**: the live and shadow fingerprints under the gate now run in parallel. The verified live run held the gate for 130 s (live 84 s, shadow 43 s).

## ADR-025: Repository Issue Sweep and Daily Reconciliation

- **Finding**: cmdemo1-dashboard#1011 (closed 2026-11-22 00:42 UTC, PR #1018) was missing from work items. It is on no GitHub Project (`projectItems` is empty), and work items came only from Project #679 and `workitems.json`, which covers cmdemo1-workorders and its first 150 items.
- **Decision**:
  - The GitHub poller also sweeps each observed repository's issues every 10 minutes (updated-since cursor, ETag-cached).
  - `ISourceReconciler`s in the GitHub and Octopus adapters compare the twin with each source daily and trigger a targeted refresh where it drifted.
  - The report is exposed by API, MCP and the dashboard.
- **Tests**: integration tests are offline. The test host routes the `github`, `github-raw` and `octopus` HTTP clients to an unavailable stub and blanks GitHub tokens, so tests never reach external APIs even when the environment has credentials.

## ADR-026: DORA Keys From Change Chains

- **Decision**: DORA keys are computed from change chains (`ChainDora`), not from raw deployment rows. A chain is one change, from commit to prod. Lead time is commit to prod; a failure is any failed prod attempt or a prod failure signal. Time to restore runs to the next successful prod delivery of that deployable. Bands follow the DORA State of DevOps thresholds. The older delivery-based scorecard stays in the summary for continuity; the dashboard's strip shows the chain-based keys.

## ADR-027: Complete Source Event Coverage

- **Decision**: the catalog covers every documented source event. Hand-written rows carry the domain semantics the twin uses; everything else gets a generated row with a deterministic type, domain event and bounded context (`SourceEventTypes`). That means `twin.github.{event}.{action}` for GitHub, and `twin.octopus.{area}.{verb}` for Octopus, replacing `twin.octopus.audit.{category}`. The name lists (`SourceEventNames`) are generated from the official snapshots, and a test keeps them equal.
- **Not subscribed**: the 44 instance-level Octopus categories (logins, licences, API keys, certificates, signing keys, usage declarations, MCP OAuth) stay out of the space subscription. They describe the Octopus instance rather than delivery, and carry user names and IP addresses. They are typed if they ever arrive.

## ADR-028: Service Bus Switch Kept Behind Configuration

- **Attempt (2026-11-22)**: `az provider register -n Microsoft.ServiceBus` with the existing deploy principal returned `AuthorizationFailed` (no `Microsoft.ServiceBus/register/action`). The provider already showed `Registered`. Per instructions, no other credentials or rights were sought.
- **Decision**: the intake stays on the SQL Server transport (`deployServiceBus=false`). The switch stays implemented: managed identity, or a connection string (shared access key or emulator). It is validated at startup and covered by tests. `serviceBusAuth=SharedAccessKey` gives an Owner a Contributor-compatible option (no role assignment) besides the managed-identity mode, which needs `roleAssignments/write`.
- **Open**: the opt-in emulator test (`TWIN_TEST_SERVICEBUS=1`) could not run in the cloud agent sandbox, where the emulator container crashes when connecting to its SQL engine.

## ADR-029: Alerts Through a Configurable Outgoing Webhook

- **Decision**: alert rules (`AlertRules`) are a pure function of change chains, intake health and the latest reconciliation. `AlertService` sends each new condition once, after recording a baseline on the first evaluation. Delivery goes through the `IAlertSink` port, implemented by a new `DigitalTwin.Notifications` adapter that posts Slack, Teams (MessageCard) or generic JSON payloads to one incoming-webhook URL. The URL is empty by default, which means alerts are off; it is set only as a secure Bicep parameter and Container App secret. No channel was created and nothing is posted to a real channel.

## ADR-030: Dashboard Step-Through, Replay Speed and Before/After From the Journal

- **Decision**: the chain player, replay speed/step controls and before/after comparison are built on read models the twin already has: change chains with their signals, and point-in-time state folded from the journal (ADR-021). The comparison is two `asOf` folds diffed on the server (`TwinQueryService.CompareAsync`). It is public because it exposes only what the public dashboard already shows: versions, revisions, resource names, drift and board counts.
- **Superseded changes are not stalled**: a stalled-change alert now needs the chain to be the newest change of its deployable at that stage or beyond. Older versions skipped by a newer promotion are superseded, not stuck. The first live evaluation showed 26 such false positives at tdd.

## ADR-031: The Twin's Pipeline as Code, Applied by the Octopus Owner

- **Decision**: the deploy logic lives in `deploy/scripts`, run by both GitHub Actions and the Octopus process. Each `main` build produces a release candidate: an ACR image, plus an Octopus package with the compiled ARM template so workers need no Bicep. The Octopus project, environment, lifecycle, variables and process are Terraform in `deploy/octopus/terraform`, following cmdemo1-system's Octopus Terraform. CI checks it with `fmt` and `validate` only.
- **Not applied here**: Octopus space `Spaces-355` belongs to cmdemo1's owner, so the definitions are documented (docs/octopus-apply.md) rather than applied. Pushing packages and creating releases (`TWIN_OCTOPUS_RELEASES`) and handing deploys to Octopus (`TWIN_DEPLOY_VIA_OCTOPUS`) are repository variables, unset by default. Neither path promotes.
- **Self-observation**: the twin's own Octopus project maps to the `twin-observer` pipeline, so its deployments never count as cmdemo1 changes.

## ADR-032: One Platform Definition, Selected at Startup

- **Decision**: everything specific to cmdemo1 moved into a `PlatformDefinition`:
  - organization and repositories, the Octopus space, the subscription and resource groups;
  - pipelines and their repository and Octopus project maps;
  - stages, hosting boundaries, Azure stage rules, GitOps status feeds and automation users.

  It is loaded from JSON (`Twin:Platform:Json` or `Twin:Platform:File`) and validated, and the twin refuses to start on an invalid definition. Without one, the twin observes cmdemo1; `docs/platforms/cmdemo1.platform.json` is that default, and a test keeps them identical.
- **Static, chosen once**: normalizers, the chain builder and drift rules are static, pure functions. They read the definition through `PlatformCatalog`, which the composition root sets before the host starts, rather than through DI. Tests that switch platforms run in a non-parallel collection and restore the default afterwards. *Superseded by ADR-045: the system is now passed explicitly and `PlatformCatalog` is gone.*
- **Stages**: a change chain keeps three delivery slots (first, optional middle, production), mapped from the platform's two or three active stages in order. The API keeps the slot names `Tdd`, `Uat` and `Prod` as stable identifiers; the dashboard shows the platform's own stage names. Production is the last stage, which is where DORA metrics are measured.
- **Infrastructure**: Bicep names every twin resource from `systemSlug`. The default `cmdemo1` gives exactly today's names and unique suffix, so the live twin is unchanged. The workflow, deploy scripts, hook registration and Octopus Terraform take the same settings from repository variables or Octopus project variables.

## ADR-033: The Twin Deploys Through Octopus (tdd, uat, prod)

- **Decision**: with the owner's approval, the Terraform in `deploy/octopus/terraform` is applied by CI to Spaces-355, using the existing `ai-ops` key. It creates only the twin's own project, lifecycle, variables and process. The existing tdd, uat and prod environments, the project group, the feeds and the worker pool are looked up, not changed.
- **One instance, three environments**: the twin is a single platform-level deployment. tdd and uat are gates (the image exists, a Bicep what-if deletes nothing, the live twin is healthy); prod rolls the release out and verifies it serves the release number. The lifecycle promotes automatically after each success, so a release reaches prod with no manual step, and any failed gate stops it.
- **Not platform changes**: the twin's deployments go through cmdemo1's environment names, so the summary, DORA and stage cards exclude observer-pipeline deliveries. The twin's own pipeline row still shows them.
- **State**: Terraform state is in a private container of the twin's storage account, because it holds the sensitive project variables.

## ADR-034: Intake on Azure Service Bus With a Shared Access Key, SQL Server as Fallback

- **Decision**: `Microsoft.ServiceBus` is registered, so the Bicep now deploys `sb-cmdemo1-twin` (Standard, queue `twin-intake`) and the intake listens to it. Authentication is a Send+Listen shared access key passed as a Container App secret, because the deploy principal is Contributor and cannot create role assignments. Managed identity remains a Bicep option.
- **Fallback**: SQL Server stays the documented fallback, set by one setting (`intakeTransport`, `TWIN_INTAKE_TRANSPORT` or `Twin.IntakeTransport`) without removing the namespace. Durability does not depend on the queue: raw rows, the outbox and inbox, and dead letters are in SQL.
- **Stranded messages**: a transport switch leaves messages in the queue nobody listens to. `StrandedIntakeRecovery` re-sends raw events still unprocessed 10 minutes after capture; processing is idempotent, so a re-send is harmless.

## ADR-035: Archive and Compact the Event Journal, Keep History Complete

- **Context**: on the Basic tier (2 GB) the journal reached 620 MB in about 2.5 days: 112,855 events. Payload by kind: work items 155 MB (mostly a flapping bug, fixed separately), Azure resource sets 96.5 MB, desired config 34 MB, lifecycle events about 40 MB, plus about 2.4 KB per row of keys and indexes. A rebuild recreates every table beside the live ones, so its peak was the live database plus the whole journal again: 1,473 MB on Nov 23.
- **Decision**: once a day, after raw retention, whole UTC days (of occurrence) of the journal move to the archive. That is the same private container as the raw archive, holding one gzip JSON-lines file per day, merged with any earlier file and read back before anything is removed. Each archived day also gets a **checkpoint**: every subject's newest state observation at the end of that day, the exact input a point-in-time fold needs. SQL is then compacted:
  - State observations superseded by a newer observation of the same subject before the end of the archived day are removed. Ties are kept, and **drift history stays whole**, because its fold needs every observation.
  - Lifecycle events leave SQL unless change chains, DORA or config views read them: reviews, interventions, guided failures and failed deployments with a chain id; failed builds and jobs with a chain id; config changes.
- **Window**: `Twin:JournalRetention:Days = 14`, two weeks of every event for investigations, kept as whole days. It is paired with a size budget, `MaxJournalMb = 250`. While the journal is over budget, everything except the last hour is archived (`ArchivedThrough` in `journal-meta.json`); the day that boundary falls in is merged again, and re-checkpointed, by the next run. A single busy day therefore cannot hold the database above budget until midnight. On Nov 23 most of the 640 MB journal was that day's own data. At current volume the budget, not the window, decides, as with raw intake. Folds before `ArchivedThrough` read the archive; folds at or after it read SQL. Compaction runs in batches of 500 with low deadlock priority, so live intake writes win. Raw intake's budget drops to 350 MB, so the database targets about 650 MB and a rebuild peak well under 1,500 MB.
- **History stays complete**:
  - **`asOf` at or after the archive boundary** folds SQL alone. The removed rows are each superseded by a kept one, so the newest observation per subject at any later instant is unchanged.
  - **`asOf` inside an archived day** folds the checkpoint of the day before, that day's file, and SQL.
  - **Every other view** (change chains, DORA, before/after, state-at, MCP) is built on those folds plus the lifecycle events SQL keeps.
  - **History start** is recorded in the archive (`journal-meta.json`), because compaction can remove the very first observations.
  - **Raw journal browsing** of archived days (every webhook or poll event, not only the kept ones) reads the day files. `/api/events` answers from SQL.
- **Late rows**: lifecycle events can arrive with old timestamps (backfills). A run finds archived days that still hold removable rows, merges them into the day's file and compacts again. Re-archiving a day (late rows, the open day, or a run cut short before compaction finished) reads from SQL only the rows the day file lacks. Day files hold one entry per idempotency key. The re-delivered rows above had added up to 19 duplicate entries per day file before Nov 24, and those are dropped when the day is next merged.
- **Compaction on Basic**: a `DELETE TOP (500) … WHERE EXISTS (newer observation)` read the whole clustered index once per batch. Payloads are in-row, about 53k page reads for 500 rows, so physical IO sat at 100% for hours on Nov 23. Superseded ids now come from the narrow state index, and rows are deleted by clustered key in chunks of 500. Basic allows only about 15–20 physical reads a second (`IO_QUEUE_LIMIT`), so a window function over that index (sort or spool in tempdb) still outlived its timeout when the index was not cached. The index is therefore streamed in its own (subject, time) order, and "newest per subject" is worked out in the app: one ordered seek, no sort, no statement that must finish within a timeout. The point-in-time fold (`state-at`, checkpoints) reads it the same way. Progress is visible on `POST /api/admin/journal-retention/run?wait=false`.
- **Verified by** `JournalArchiveTests`. It records three days of observations, lifecycle events and drift, archives two, and requires identical state-at answers and read-model dumps at six instants before and after, plus "as of now" equal to the live tables. It fails if archived days are not read.

## ADR-036: A Rebuild Only Copies What the Live Database Holds, and Pauses Intake for Seconds

- **Context**: a rebuild builds every table in a shadow schema beside the live one, so its peak is the live database plus a full copy of the journal and read models: 1,473 MB on Nov 23. Its final round, under the projection gate, also fingerprinted the whole journal of both schemas. That took 241 s of a 245 s live-intake pause.
- **Decision**:
  - **Compacted shadow:** the shadow journal is compacted to the journal archive boundary (`ArchivedThrough`) as the replay goes, every 50 pages (10,000 raw events) and once more at the end. The rule is the same as the live compaction, so the shadow never holds more than the live journal does plus one compaction interval.
  - **Journals compared outside the gate:** both schemas are fingerprinted in parallel before the final round, over everything that occurred more than 15 minutes earlier. Under the gate, only the final catch-up, the read-model fingerprints (small tables) and the schema swap run. The swap still requires identical read models. Journal equality is reported (`identical`) but does not gate the swap, as before. Lifecycle rows compaction removes before the archive boundary are left out of both fingerprints. Polls re-deliver archived events and live SQL takes them in again until its next compaction, so the first live rebuild (Nov 24) counted 118 such rows as a difference while read models and every archived `asOf` answer matched.
  - **Budget guard:** `POST /api/admin/rebuild` refuses with 409 when the projected peak exceeds `Twin:Storage:RebuildPeakBudgetMb` (1,500 MB). The projection is the live database plus a copy of every rebuilt table. `force=true` overrides. Deploys refuse the same way: the health gate in tdd, uat and prod and the GitHub deploy job check `/api/storage` `rebuild.withinBudget`. `TWIN_ALLOW_OVER_BUDGET=true` overrides it, for example to ship the fix that frees space.
- **Trade-off**: a lifecycle event that arrived after its day was archived, and that the next retention run has not merged yet, is dropped from SQL by a rebuild's compaction. It is still in the raw archive, which a rebuild replays.


## ADR-037: Many Systems, One Registry; Routing Is Derived on Read

- **Context**: the twin is a platform-level system that mirrors any number of systems (#76), each with any number of repositories and pipelines, on any cloud. Until now it observed exactly one `PlatformDefinition`.
- **Decision**:
  - **Registry:** `Twin:Systems:Json` or `Twin:Systems:File` holds a JSON array of platform definitions, one per mirrored system. Without it, the single `Twin:Platform:*` definition (default cmdemo1) is the only system. Ownership is exclusive and checked at startup: a GitHub repository, an Octopus instance + space and an Azure subscription + resource group each belong to at most one system.
  - **Router:** every fact routes to one of three scopes, matched on the GitHub repository or project board, the Octopus instance and space, or the Azure subscription and resource group. Facts that name none of these route by a pipeline id that only one system declares. An id no system declares is `Unrecognized`. An id several systems declare is `Platform`, because it's ambiguous and never guessed. A fact that names nothing at all is `Platform`.
    - `System`: the fact belongs to a registered system, with its repository and pipeline attached.
    - `Platform`: the fact is about the twin itself (its repository, pipeline or resources; ADR-002).
    - `Unrecognized`: a locator no system claims. These facts are kept and listed, never dropped.
  - **Derived, not stored:** facts are never rewritten, and no column is added. History recorded before the registry routes to cmdemo1 on read, so there is no data migration while the database is at its size cap. A persisted, indexed system id comes with connector-tagged facts (#78, #77).
  - **Surfaces:** REST `GET /api/systems`, `/api/systems/{id}/events`, `/api/platform/events`, `/api/platform/unrecognized`; MCP `list_systems`, `get_system_events`, `get_unrecognized_events`.
- **Trade-off**: per-system queries scan the journal with a bounded over-fetch (at most 5,000 rows) and filter after routing, so a very quiet system next to a very busy one can return fewer rows than asked for in a long window. Answers say so with `scanLimitReached`. The persisted system id removes that limit.
- **Next**: done in ADR-045. `PlatformCatalog` (the process-wide single system) is replaced by a system passed explicitly. The dashboard's platform and per-system views follow (#79 slice 3).

## ADR-038: Event Sources Are Connector Instances Run by One Host

- **Context**: each event source (GitHub, Octopus, Azure, health probes) was a hand-wired single instance polled by private loops in `TwinPollingHostedService`. Mirroring many systems (#76) means many instances of each kind (for example, one Octopus connector per instance + space), and one broken instance must never stop the others (#78).
- **Decision**:
  - **Contract (Core, BCL only):** `ITwinConnector` has a `ConnectorDescriptor` (instance id, kind, system, scope; never a secret), named `Schedules`, `PollAsync` and `BackfillAsync`. A poll returns `ConnectorPollResult`, whose `ShapeMayHaveChanged` flag feeds pipeline-shape discovery (#80). `ConnectorKind.Aws` is reserved; #81 is parked.
  - **Host:** `ConnectorHost` runs every schedule on its own timer, isolates each run, and keeps health per instance: Pending, Healthy or Unhealthy, with last attempt, last success, lag, consecutive failures, last error and last shape signal. Health is shown by `GET /api/connectors` and MCP `get_connector_health`. Backfill runs every connector in parallel through the same isolation. Probes run after the sources, as before.
  - **Slice 1 keeps behaviour identical:** the four cmdemo1 instances (`github:cmdemo1`, `octopus:cmdemo1`, `azure:cmdemo1`, `probes:cmdemo1`) wrap the existing sync services unchanged. Facts, idempotency keys, intervals and floors, GitHub backoff and the deferred full backfill, drift after every poll, and the backfill report and its notes all stay the same. Two small differences:
    - GitHub's "REST paused" check, which decides whether the first repository poll after startup is a full backfill, now runs at that first poll rather than just before the timers start.
    - A failing poll is now recorded as connector health as well as logged.
- **Next (slice 2):** per-instance configuration (endpoint, scope, Key Vault secret reference), `/hooks/{connectorInstanceId}` with a signature secret per instance, and normalizers that stop reading `PlatformCatalog`. That's what makes two Octopus instances at once possible. *Done in ADR-047.*

## ADR-039: At the Size Quota, Shed the Optional Raw Intake Index So Retention Can Free Space

- **Context**: on Nov 29 the Basic-tier database reached 2,046.5 of 2,048 MB (raw intake 1,219 MB, journal 767 MB). At the quota even deletes fail (row versions and ghost records need pages), so retention could not prune, webhook capture returned 503, and every startup recreated `ix_raw_intake_received` if it was missing.
- **Decision**:
  - **Shed:** `RawIntakeIndexShedder` drops `ix_raw_intake_received` when less than `Twin:IndexShedding:ShedBelowFreePercent` (5%) of the cap is free. Its pages give retention the room to start deleting.
  - **Before the host starts:** the first decision runs in `Program` right after the schema checks. At the quota, Wolverine's startup migration failed, so the new revision never became ready (Nov 29, 1.0.145). The shed has to come first.
  - **Read without it:** retention's received_at lookups use the covering `ix_raw_intake_pending` index while it is shed (a narrow scan, no payload reads). No reader requires the shed index.
  - **Prune in small batches:** 100-row deletes, and a delete that hits the quota (40544, 1105) waits 15 s to 2 min for cleanup and retries instead of abandoning the run. While shed, retention runs every `ReliefInterval` (15 min) instead of daily.
  - **Restore:** the index is recreated (online where the edition allows) only once at least `RestoreAtFreePercent` (25%) is free. Startup no longer recreates it on an existing table. The gap between 5% and 25% keeps it from flapping.
  - **Visible:** `/api/storage` reports `rawIndex` (present, last action, free percent, MB freed).
- **Trade-off**: while shed, day discovery and paging scan the narrow pending index instead of seeking. That costs seconds on the Basic tier, not the payload scans the earlier retention fixes removed.
- **Verified by** `IndexSheddingTests` (decisions, hysteresis, idempotence, quota backoff) and `RetentionArchiveTests.WithTheReceivedIndexShedRetentionStillPrunesAndTheShedderRestoresIt` (SQL Server).

## ADR-040: Infrastructure Events Are Translated into Each System's Language on Read

- **Context**: the journal holds vendor-shaped facts (CDEvents and `twin.*` types). cmdemo1 meaning was mixed into them with string heuristics, and nothing said "Work Orders UI 1.0.166 promoted to Prod" or flagged a change no one explained (#75).
- **Decision**: an anti-corruption layer in two steps.
  - **Step 1, Observe:** the normalizers write facts, as today. `ObservedFactKeys` (Core/Normalization) reads the neutral keys the fact row does not carry from the stored payload: run id and attempt, job name and times, PR number, commit, Azure resource id. It is the only translation code that touches vendor JSON.
  - **Step 2, Translate:** `DomainTranslator` (Core/Translation, BCL only) is a pure function from routed facts (#79) and each system's `PlatformDefinition` to `DomainEvent`s. Deployables come from the system's pipeline names, and stages from its stages. An architecture test keeps `System.Text.Json` and the normalizers out of Core/Translation.
  - **Every fact gets exactly one disposition:** Translated, Correlated, Ignored by an explicit rule with a reason, or Unrecognized. `TranslationRules` holds a decision for every journaled fact type, and a test fails when a new source type has none.
    - Azure writes inside a deployment to the same stage (from 2 minutes before it starts to 15 minutes after it ends) are correlated to that deployment. Any other Azure write is an `UnrecognizedInfrastructureChange` naming the resource, actor and time.
    - Octopus process, variable and project edits stay unrecognized until pipeline-shape discovery (#80) explains them.
    - Facts no system claims stay in the platform-level unrecognized bucket and are never translated into a system.
  - **Ids:** a hash of the translator version, the rule, the system and the event's logical key (for example `build:{repo}:run:{id}:{attempt}:finished`). The same occurrence delivered by webhook and by poll gives one event with both facts as evidence. Replays and rebuilds give identical lists.
  - **Derived on read:** `DomainEventQueryService` scans the window plus a 24-hour look-back for correlation (at most 5,000 facts) and translates in memory. There is no table, so nothing is written to a database at its size cap, and a rule change applies to history at once. A persisted projection, rebuilt by the shadow rebuild, can follow once storage allows.
  - **Surfaces:**
    - REST: `GET /api/domain-events`, `/api/domain-events/{id}` (with evidence facts), `/api/translation/unrecognized`, `/api/translation/rules`.
    - MCP: `query_domain_events`, `explain_domain_event`, `get_unrecognized_changes`.
- **Slice 1 scope:** the Change, Build (with steps and deciding steps), Release, Deploy (with the sign-off gate step) and Promote phases.
- **Next:**
  - Slice 2: `RolledOut` correlation (deployment + revision + healthy probe, with partial confidence), the health window, the Work and Done phases, `DriftCategory.UnexplainedChange` and the dashboard ticker.
  - Slice 3: expected vs actual steps from the discovered shape (#80) and step metrics (#82, #83).
- **Trade-off**: answers scan a bounded window, so a very busy window can miss older correlations; responses say so with `scanLimitReached`. Octopus release versions are read from the event message ("release X") until task details (#82) give them structurally.

## ADR-041: Pipeline Shape Is Discovered from the Real Tools and Compared with an Approved Baseline

- **Context**: the twin assumed one pipeline shape (build, then TDD, UAT, Prod). Mirroring many systems (#76) means each system's build steps, environments, promotion order, gates and deployment steps must come from its own tools, and any change from the agreed pipeline (a removed sign-off, a skipped environment) must be visible (#80).
- **Decision**:
  - **Discovery (read-only):** `IPipelineShapeSource` per tool. GitHub gives each active workflow file and the jobs of its latest completed default-branch run (matrix shards collapsed; the workflow running integration builds, else tests, is the integration build). Octopus gives each of the system's projects: lifecycle phases (environments in promotion order, automatic or by hand), and deployment process steps with kind (sign-off gate, restore point, migration, deploy, health check, acceptance or smoke tests, rollback), environment scope and disabled state. Dynamic workflows (Copilot, Dependabot), the twin's own projects and retired ones are excluded.
  - **Shape:** canonically ordered with a 16-hex SHA-256 fingerprint, so the same infrastructure always has the same fingerprint.
  - **When:** 3 minutes after start, every 6 hours, and within 5 minutes after a connector reports `ShapeMayHaveChanged` (ADR-038). `POST /api/admin/pipeline-shapes/discover` runs it on demand. Queries never call vendors.
  - **Incomplete sources:** a source that cannot read everything keeps its previous part of the shape instead of making it look removed, and adds a note. A first discovery only becomes the provisional baseline when every source was complete.
  - **Baseline:** `Twin:PipelineBaselines:File` or `:Json` (a JSON array as returned by `/api/pipeline-shapes/{system}/baseline-candidate`). Committing it by pull request is the approval; fingerprints are recomputed on load, and an unknown system id stops start-up. Without one, the first complete discovery is a provisional baseline, labelled as such.
  - **Drift:** `PipelineShapeComparer` reports, most severe first: sign-off gate removed and environment skipped in promotion order (High); phase now automatic, project or build missing, deployment step removed, disabled or rescoped, build step removed, integration build changed (Medium); additions (Info).
  - **Memory only:** the current shape and the last 20 shape changes per system are kept in memory. Nothing is written to the database while it is at its size cap; a restart rediscovers.
  - **Surfaces:** `GET /api/pipeline-shapes`, `GET /api/pipeline-shapes/{system}`, `GET /api/pipeline-shapes/{system}/baseline-candidate`, MCP `get_pipeline_shape` and `get_pipeline_drift`.
- **Next**: slice 2 adds Azure per environment, dashboard stages from the shape, a persisted drift store and alerts on High drift. Slice 3 moves the baseline into the GitOps config with #77.
- **Verified by** `PipelineShapeTests` (recorded cmdemo1 Octopus and GitHub responses, comparer cases, service history, baseline round-trip, MCP) and `PipelineShapeApiTests` (SQL Server).

## ADR-042: Deployment Steps Come from Octopus Task Details, Read by the Poll

- **Context**: #75 needs every deployment's steps with outcomes, and `DeploymentFailed` to name the failing step. The Octopus subscription only delivers task-level events, and the poll never read the activity tree (#82).
- **Decision**:
  - **Read:** during the existing Octopus poll, deploy tasks that finished (Success, Failed, Canceled, TimedOut) within `Twin:Octopus:StepDetails:LookbackHours` (6) get `GET /tasks/{id}/details?verbose=false&tail=0`. At most `MaxTasksPerPoll` (10) are read per poll, newest first. A task read once is not read again by the same process (bounded to 2,000 ids). A failed read is logged and retried next poll; it never fails the poll. A terminal deployment webhook already triggers a follow-up poll, so steps arrive within that poll.
  - **No log text:** `tail=0` returns no log lines, and the parser keeps only the activity name, status and times.
  - **Facts:** `OctopusTaskDetailsParser` gives one `twin.octopus.step.finished` fact per "Step N:" activity, plus "Acquire packages". The fact carries the step name, ordinal, number, status, a warning flag, times and duration in a compact payload (about 400 bytes). The key `octopus:step:{task}:{activity}` makes webhook-triggered and repeated polls idempotent. A new catalog source, `OctopusTaskDetails`, lists the row.
  - **Translation (rules 1.1.0):** `deployment.step` turns a step fact into `DeploymentStepCompleted`. Its kind comes from the step name with `DeploymentStepKinds` (#80), and its outcome is passed, failed, skipped or canceled. A passed sign-off step shares the sign-off answer's event, keeping who answered. `DeploymentFailed` names its failed steps ("… failed at Migrate database").
- **Trade-off**: about 15 journal rows per deployment. They go through the normal intake, so they're subject to retention and the size cap like every other fact.
- **Not yet**: steps of running deployments (live progress), runbook steps, and per-instance spaces (#78 slice 2).
- **Verified by** `DeploymentStepFactTests` (recorded cmdemo1 task details, the translation, and the poll against a stubbed Octopus with SQLite).

## ADR-043: The Twin Has Its Own tdd and uat Instances, Promoted on the cmdemo1 Lifecycle

- **Context**: the twin had one instance (prod) and its own all-automatic lifecycle; tdd and uat were only gates that checked prod's health. A bad release reached prod untested, and the twin did not follow the promotion path it observes (#77).
- **Decision**:
  - `infra/main.bicep` takes `environmentName` (tdd | uat | prod, default prod, which leaves prod's names unchanged). tdd and uat get their own Container App, Basic database on the shared SQL server, and intake queue on the shared Service Bus namespace, all in the twin's current resource group. They use the smallest settings: 0.5 vCPU / 1 GiB, scale to zero, no raw archive, background polling off.
  - Each non-prod instance has its own API key and webhook secret in the twin Key Vault (`twin-api-key-<env>`, `webhook-secret-<env>`), generated once on first deploy. No new GitHub or Octopus secret.
  - The Octopus project moves to the shared `cmdemo1-lifecycle` (tdd automatic, uat and prod manual). It deploys and verifies in every environment, and registers hooks only in prod. `octopus-release.sh` promotes each manual phase once the previous one succeeds.
  - tdd and uat must pass `replay-check.sh` (durable intake, then rebuild twice with identical results) before the release moves on.
- **Trade-off**: about $10–15 a month more (two Basic databases plus Container App time while a release is being proven). A release takes longer (three deploys instead of one). The non-prod instances see synthetic webhooks only, so they prove the release mechanics and replay determinism, not behavior on live data.

## ADR-044: Rollout, Health Episodes and Work Items Are Translated on Read (#75 Slice 2)

- **Context**: slice 1 stopped at "deployment succeeded". Nobody could ask "is 1.0.180 actually running healthy in Prod?", failed health probes were ignored, and issues never showed up as work (#75).
- **Decision** (rules 1.2.0, still derived on read and written nowhere):
  - **Health episodes:** failed probes (`dev.cdevents.incident.detected`) for one system, stage and deployable that are less than 10 minutes apart form one episode.
    - The episode is a `StageUnhealthy` at its first failure, with every probe as evidence. It names the deployment that succeeded in that stage within the 15 minutes before.
    - It becomes a `StageRecovered` once no probe has failed for 10 minutes.
  - **Rollout:** a `DeploymentSucceeded` becomes `RolledOut` once its stage has had no unhealthy episode for the 15-minute health window after it.
    - `Confidence` is `confirmed` when a new Container App revision was correlated inside the deployment, and `partial` when none was seen.
    - A deployment followed by an unhealthy episode is not rolled out; the episode names it instead.
  - **Work:** issue opened or closed becomes `WorkItemOpened` / `WorkItemClosed`. Edits and comments stay ignored, with that reason.
  - **The clock is an input:** windows close against `asOf` (the query service passes its clock). Without one, the translator uses the latest fact's time, so the same facts and clock always give the same events and ids.
- **Deferred:**
  - `ChangeDelivered` needs a link from release version to commit, from build information, which is not journaled as keys yet. It comes in slice 3.
  - `DriftCategory.UnexplainedChange` would write drift rows to a database at its size quota. It waits until the database is resized; until then, `/api/translation/unrecognized` serves the same list.
  - A dashboard ticker would need a public domain-event endpoint, and that is an exposure decision.
- **Trade-off**: recovery is inferred from the absence of failed probes, because passing probes are state observations, not facts. A probe outage longer than 10 minutes would therefore read as recovered.

## ADR-045: The System Is Passed Explicitly; There Is No Process-Wide Platform
- **Context**: before this change, `PlatformCatalog` was a mutable static the composition root set once (ADR-032). One process could observe only one system. Every normalizer, the chain builder, drift rules and each poller read it implicitly, so a second system in the same process would silently take on the first one's repositories, Octopus space and stages (#79).
- **Decision**: `PlatformCatalog` is deleted. Every rule that depends on a system takes that system as a value.
  - **Pure Core functions** take an optional `PlatformDefinition` argument. These are the GitHub, Octopus and Azure normalizers, the Octopus task-details parser, the intake normalizer, the drift evaluator and the change-chain signals. `ChangeChainSources.Platform` carries the system for the chain builder, and `DeliveryStageSlots` takes the system on every call.
    - Without an argument they use `PlatformDefinition.Default`. That is an immutable cmdemo1 value, not ambient state; it keeps tests short.
    - Production code always passes the system.
  - **Services** take `PlatformDefinition` through their constructor. These are the pollers, reconcilers, connectors, the query, drift and intake services, and the rebuild preflight. The composition root registers the registry's primary system. Messaging and MCP take the twin's service name from the same value.
  - **An architecture test** fails if any twin assembly declares a type named `PlatformCatalog`, or holds a static `PlatformDefinition` other than the read-only `Default`.
- **Not yet**: each running connector still observes the primary system. When connector instances get per-instance configuration (#78 slice 2), each one is built with its own system from the registry, and intake normalization picks the system from the router's locator. Neither step needs another signature change.
- **Trade-off**: the optional argument could let a new production caller forget the system and get cmdemo1. Two things guard against that: review, and the architecture test against ambient state. The contoso end-to-end test also fails if a path on the request flow falls back to the default.


## ADR-046: The Dashboard Shows the Platform and Each System
- **Context**: #79 asks for a platform view and a per-system view. The keyed `/api/systems` view includes repositories, Octopus URLs, Azure subscriptions and resource groups.
- **Decision**: the public dashboard gets a systems strip with one card per mirrored system. A card shows its stages, the version in production per deployable, events in the last 24 hours, and active drift. The strip also shows the twin's own and unrecognized event counts. Selecting a card lists that system's 25 latest events from the last 24 hours.
  - The strip is fed by two public endpoints, `GET /api/dashboard/systems` and `GET /api/dashboard/systems/{id}/events`.
  - Their shapes leave out addresses and subscription ids, which stay on the keyed `/api/systems`. The event fields are the ones the dashboard's event ticker already shows publicly.
  - The strip is always live: time travel does not apply to it. Event links open only for `http(s)` URLs.
- **Trade-off**: the per-system list reads the same bounded journal scan as the keyed query. A quiet system beside a busy one can show fewer than 25 events, and the strip says "partial count" when the scan limit is reached.

## ADR-047: Connector Instances Come from Configuration; Each Verifies Its Own Webhooks
- **Context**: each system can have its own Octopus instance and space (#78). Before this change the twin ran exactly four instances, all for the primary system, and every webhook used one shared secret.
- **Decision**:
  - **Catalog:** `ConnectorInstanceCatalog` (Core) holds the four default instances (`github:`, `octopus:`, `azure:` and `probes:` plus the primary system), which behave exactly as before.
    - Extra instances come from `Twin:Connectors:Instances`, a JSON array of `{id, kind, system, credentialSecret, webhookSecret}`.
    - Secrets are named, never inlined. Their values come from `Twin:ConnectorSecrets:{name}`, for example a Container App secret backed by Key Vault.
    - Startup fails on a duplicate or malformed id, an unknown system, a missing secret name, or a kind that cannot run as an extra yet. Octopus, Azure and GitHub can (Probe cannot). Only kinds that receive webhooks (GitHub, Octopus) need a `webhookSecret`.
  - **Extra Octopus pollers:** each extra Octopus instance polls its own system's Octopus URL and space with its own API key, and runs isolated in the connector host. A missing key shows as an unhealthy connector with that reason.
    - Its facts get idempotency keys scoped by instance (`octopus:contoso|octopus:Events-9`), because Octopus ids repeat across instances. Default keys are unchanged, so the journal does not fork.
    - It writes no read models (releases, deliveries, runbooks, packages, freezes, webhook status). Those are keyed by Octopus ids, and adding a system key to them is a schema change, held while the database is at its size quota.
    - It does not evaluate drift, which covers the primary system, and it never manages Octopus subscriptions.
  - **Extra Azure pollers (#78 slice 4):** each extra Azure instance reads its own system's subscription and resource groups with its own service principal. Its credential is one secret holding `{"tenantId","clientId","clientSecret"}`; a missing or unreadable value shows as an unhealthy connector with that reason, and the value is never echoed.
    - It journals only resource changes (Resource Graph `resourcechanges`), with keys scoped by instance. It writes no read models (resources, workloads, environments, artifacts, webhook status): they are keyed per Azure resource without a system key, held for the same database quota.
    - It registers no Event Grid subscription, so its route accepts no webhooks; the poll is the observer. It does not evaluate drift.
  - **Extra GitHub pollers (#78 slice 5):** each extra GitHub instance polls its own system's organization and repositories with its own token and its own rate-limit budget. A missing token shows as an unhealthy connector with that reason.
    - It journals pull request, release and workflow run facts with keys scoped by instance. It writes no read models (repositories, changes, runs, artifacts, webhook status), syncs no GitOps desired state or board, registers no webhooks (its hooks are added by whoever owns the repositories, pointing at `/hooks/{instanceId}`), and evaluates no drift.
  - **Per-instance webhooks:** `POST /hooks/{instanceId}` (for example `/hooks/octopus:contoso`). GitHub instances verify with HMAC and Octopus instances with a shared secret, each using its own secret. Default instances keep the twin's secret.
    - A refused webhook is recorded against the target connector (`webhookRejections`, last time and reason in `/api/connectors`). The legacy `/hooks/github` and `/hooks/octopus` routes also record refusals against their default connectors.
    - A delivery on an extra instance's route is captured with `X-Twin-Connector` and `X-Twin-System` headers. The twin sets both itself and strips them from senders. `IntakeSystemResolver` normalizes with the system recorded at receipt, so a replay still works after the instance is removed. An extra instance whose secret value is missing refuses every delivery. The header also scopes the raw dedupe key and the fact keys.
- **Trade-offs**:
  - Extra instances add facts, which feed per-system questions and domain events, but no read models yet. Change chains and DORA for a second system wait for system-keyed read models.
  - Nothing in the live twin configures an extra instance, and no credential was created for one.

## ADR-048: Build Steps Report Their Numbers Through a Check-Run Convention
- **Context**: #75 needs every build step with its numbers: tests per suite, coverage against its baseline, warnings, architecture violations and security findings. Workflow jobs give pass or fail only (#83).
- **Decision**:
  - **Convention:** CI publishes one check run per step, named `metrics / <step>`. Its output summary carries the marker `<!-- twin-build-metrics/v1 -->` and one fenced `json` block. The block holds the step, its kind (`tests`, `coverage`, `warnings`, `architecture` or `findings`), the workflow run id and attempt, and that kind's numbers. The full format is in [build-step-metrics.md](build-step-metrics.md).
    - A check run, not a job summary or artifact, because GitHub puts the summary in the `check_run` webhook the twin already receives. The twin needs no API call and no credential.
    - The marker decides, not the name, so any repository in any system is read without twin code.
  - **Facts:** a completed check run carrying the block becomes the neutral fact `twin.build.metrics.reported`. It is keyed `<repo>:metrics:<run>:<attempt>:<step>`, so the `created` and `completed` deliveries are one step. Anything malformed stays an ignored check run.
  - **Domain events:** the fact becomes a `BuildStepCompleted` of its build, using the same build id as the run's jobs, with `metrics` set. Its title states the numbers. A failed metrics step is a deciding step, so "Build failed" names it.
  - **Publisher:** `scripts/ci/build_metrics.py` publishes the checks with the job's `GITHUB_TOKEN` (`checks: write`). It reads TRX, Cobertura (the standard's G5 arithmetic and `coverage-baseline.json`), the MSBuild log, and SARIF (CodeQL or Qodana, without baselined or suppressed findings). It reports and never gates: missing inputs or a read-only token write nothing and exit 0.
- **Trade-offs**:
  - The numbers come from what the repository publishes, so a repository can misreport. This is no worse than its job conclusions, and every metrics event links its check run.
  - Check runs are not polled. A missed webhook loses that step's numbers, but the job's pass or fail still arrives.
  - The twin's own build has one test project for unit and Testcontainers tests. It reports them as one `integration` suite. Coverage and CodeQL for the twin arrive with std-ci (G5, G6).

## ADR-049: The Twin Moves to Its Own Resource Group in Place, Not by Copy (Superseded by ADR-056)
- **Context**: #74 moves the twin's Azure resources out of `rg-cmdemo1-nonprod`. The issue planned a rebuild in `rg-cmdemo1-twin` plus data copies. Meanwhile the prod database is at its 2 GB quota, and tdd and uat twins now share the same environment, SQL server, vault and namespace.
- **Decision**: move the resources in place with an ARM resource move ([plan](plans/74-twin-resource-group.md)). Names, FQDNs, data and the Terraform state stay as they are, so the move adds no cost and needs no copy. The IaC follows the move through variables:
  - `infra/twin-rg.bicep` creates the group and its role assignments.
  - `main.bicep` `nameSuffix` keeps the global names, and `deploy-twin.sh` passes the existing vault's suffix.
  - The ACR group and the Terraform state group are separate from the twin's group.
  - `Twin.ResourceGroup` follows `vars.TWIN_RESOURCE_GROUP`.
  
  Today every default resolves to `rg-cmdemo1-nonprod`, so nothing changes until the variables do.
- **Not done**: no group was created and nothing moved. The move waits on Jeffrey's go-ahead, on an Owner applying `twin-rg.bicep`, and on the prod database leaving its quota state.
- **Trade-offs**:
  - ARM locks writes on both groups while the move runs (usually minutes, up to four hours), so cmdemo1 nonprod promotions are held for the window.
  - Each container app's environment reference and the Event Grid watch on the twin's own group need a redeploy right after the move. The runbook does both in step 6. A read-only runtime identity is still a separate decision: the "read only" acceptance criterion needs it, and it is a new credential.

## ADR-050: Step 1 Resolves Azure Resources from Platform Rules; ChangeDelivered Needs a Commit (#75 Slice 3a)
- **Context**: step 1 still guessed cmdemo1 meaning from names. The Azure normalizers and the Azure sync assigned the pipeline and deployable with `Contains("ui")`, `"dashboard"` and `"twin"`, so any name containing the letters "ui" (a "build" cache, a "guid" store) was the Work Orders UI, and a twin vault (`kvcmdemo1twin…`) was only recognized by the letters "twin". The Octopus normalizer matched project slugs by substring, so `contoso-web` matched `contoso-web-beta`. `ChangeDelivered` was deferred from slice 2 for lack of a release → commit link (#75).
- **Decision** (rules 1.4.0):
  - **Rules, not names in code:** `azureResourceRules` in the platform definition, `{ pipelineId, nameTokens, nameContains, resourceGroups }`, first match wins.
    - `nameTokens` match whole tokens of the name, split on `-`, `_`, `.` and `/`.
    - `nameContains` is for compact names without separators, such as Key Vault and storage accounts.
    - A matched rule's deployable is its pipeline's `deployableName`. Anything unmatched belongs to `defaultPipelineId` with no deployable, as before.
    - A list left out of a rule is empty. A rule with no matcher, or with a blank value (which would match every resource), stops startup.
  - **One resolver:** `PlatformDefinition.ResolveAzureResource` is used by both Azure normalizer paths, by the Azure sync's resource snapshots and revision facts, and by the twin-own check (`IsTwinResource`, or the `purpose=digital-twin` tag). The Octopus message fallback uses the same whole-token match as the translator (`FindOctopusProjectInText`).
  - **The translator re-resolves Azure facts from their step-1 keys:** the resource id, or the Container App name and resource group on revision facts, whose stage stays the tag-derived one. So rows journaled before a rule change are judged by today's rules on read. The stored `PipelineId`, `DeployableName` and `StageName` stay on the row for compatibility.
  - **`ChangeDelivered`:** a `RolledOut` in the system's production stage whose release has provenance becomes one `ChangeDelivered`.
    - Provenance means `ReleaseProvenance`: system, pipeline, version and commit, read by the query service from the Octopus release projection. That is the same link the change chain uses.
    - The event carries the rollout's version, stage and confidence, the commit, and the pull request of a `ChangeMerged` whose merge commit is that commit.
    - Without provenance nothing is emitted; the `RolledOut` still stands. A release whose pipeline id more than one system declares is skipped, not guessed.
    - One delivery per commit and pipeline (`delivered:{system}:{pipeline}:{commit}`): a redeploy of a delivered version is not a second delivery, and a production rollout of a version older than one already rolled out in the window is a rollback, not a delivery.
    - A short SHA in build information matches a merge commit by prefix (7 characters or more).
  - **Catalog:** `list_systems` and `/api/systems` list observed repositories minus retired ones, plus the twin's own repository, which deploys through the system's lifecycle. Retired pipelines are not listed. `observedRepositories` is unchanged, so history, hooks and reconciliation still read retired repositories.
- **Not done**:
  - Commits between the previous production release and this one are not listed as delivered. That needs a commit-range read per release.
  - The Azure sync's workload-id fallbacks (a Container App without a deployable is keyed "ui", a Static Web App "dashboard") stay, because changing them would re-key stored workloads.
  - The pull request is found only among merges in the translated window (the query window plus 24 hours). A delivery days after its merge names its commit without "change #N" until the release projection carries the pull request.
  - Provenance comes from the 500 most recent releases, read whole from the release projection (SQLite cannot order by `DateTimeOffset` in SQL). Older production rollouts in a long window lose their delivery; this is cached with the translation for 15 seconds.
  - The twin's rule has no resource group: the twin shares `rg-cmdemo1-nonprod` with cmdemo1 (ADR-056), so a group rule would claim cmdemo1's nonprod resources. Twin child resources without "twin" in their last id segment still read as cmdemo1's.
  - Drift `UnexplainedChange` writes and a public dashboard ticker stay parked.
- **Trade-offs**:
  - Changing a rule changes how history reads, which is intended (ADR-040), and every domain event id changes with the version bump.
  - A Resource Graph read of the live cmdemo1 groups (Nov 29 2026, 61 resources) shows one resource snapshot changing deployable: `id-cmdemo1-prod-scorecard-site` now reads as the scorecard's. Resource snapshots are keyed by resource id, so nothing is re-keyed; workload ids keep their fallbacks.
  - Resources named outside the rules fall to the system's GitOps pipeline, so a new app needs a rule. The rule is data in the platform definition, not code.


## ADR-051: Terminal Builds and Deployments Carry Expected vs Actual Steps and Step Metrics (#75 Slice 3b)
- **Context**: the discovered pipeline shape (#80) says which jobs a workflow runs and which steps a release project runs in each environment. Octopus task details (#82) and GitHub job events say which steps actually ran, and build-step metrics check runs (#83) carry test, coverage and findings numbers. Step 2 emitted each step on its own, so "did this deployment run everything it should have?" took an agent several queries and its own diffing (#75).
- **Decision** (rules 1.5.0):
  - **Shapes are a translator input**, like provenance: `DomainEventQueryService` passes each system's current discovered shape from `PipelineShapeService`. The translator stays pure, and without a shape it adds nothing.
  - **`StepCoverage`** on terminal `BuildSucceeded`/`BuildFailed`/`BuildCanceled` and on terminal deployment events: the shape fingerprint, `expected`, `ran`, `missing`, `unexpected`, `notReached` and `skipped`. Names compare ignoring case.
    - Builds: expected is the shape's jobs for the build's repository and workflow. Ran is the build's job step events, with matrix shards collapsed by the same rule discovery uses (`StepNames.Collapse`). A job seen only as started ran. On a re-run of failed jobs (attempt 2+), jobs that passed, or were skipped by their condition, in an earlier attempt of the same run carry over.
    - Deployments: expected is the release project's enabled, non-rollback steps that run in the deployment's environment. A sign-off gate step is satisfied by a sign-off answer. Octopus's own "Acquire packages" is ignored. Unexpected is a step that ran but is not in the process for that environment.
    - A step skipped by its condition (a skipped job, an Octopus step whose condition was not met) is `skipped`, not `missing`, and stays out of the title. On a failed or canceled deployment, expected steps after the first failed or canceled step that did not run are `notReached`, so an always-run step at the end does not turn them into missing ones.
    - Only when at least one of the run's own step facts was observed (a job event, or a task-details step), so a run seen only by the poll, or only through sign-off webhooks, is not shown with every step missing.
    - A pipeline must have exactly one release project in the shape; with several, its deployments get no coverage rather than another project's process.
    - Missing and unexpected steps are named in the title, at most three each, then "and N more"; the fields hold every name.
  - **Deployment step kinds** come from the shape step's discovered kind (action type and condition), falling back to the name classifier. A step carries `deploymentMetrics` (`stepNumber`, `warning`) when task details report them, and "passed with warnings" in its title.
  - **Rollups:** a terminal build carries `stepMetrics`, the latest metrics report per kind, suite and findings category of its steps, summarized in the title (at most three, then "and N more"). A terminal deployment with task-details steps carries `stepTotals`: passed, failed, skipped, canceled, warnings and step seconds.
- **Not done**:
  - Shapes are not versioned in history, so a build is compared with the current shape, not the shape when it ran. The fingerprint on each coverage says which shape was used.
  - A deployment is matched to its project through its pipeline, not its own Octopus project id, which is why a pipeline with several projects gets no coverage.
  - One sign-off answer satisfies every sign-off gate step of the process in that environment; a process with two gates in one environment is not told apart.
  - Drift `UnexplainedChange` writes and a public dashboard ticker stay parked.
- **Trade-offs**: a shape change changes how past runs read, as rule changes do (ADR-040). Every domain event id changes with the version bump.


## ADR-052: Each Twin Instance Mirrors Its Own Environment
- **Status**: superseded by ADR-055 (Dec 5 2026). Kept for history.
- **Context**: Jeffrey Palermo, Dec 4 2026: "the digital twin environment should mirror the same system environment. So the prod instance should mirror prod, the UAT instance should mirror UAT, and the TDD instance should mirror TDD." Until now the prod twin (`ca-cmdemo1-twin`) mirrored every stage, and the tdd and uat twins (#77) only proved a release: no polling, no live webhooks, about 40 events each.
- **Decision**:
  - **`Twin:MirrorStage`** (`tdd`, `uat` or `prod`; Bicep `mirrorEnvironment`, default true, sets it to the instance's environment) selects an `EnvironmentScope`. Empty keeps the platform-wide view (local runs, tests, another platform).
  - **What an instance keeps**: facts and state of its own stage; facts with no stage (work items, PRs, pushes, builds, check runs, release candidates, Octopus releases and configuration changes), because they feed every stage; the twin's own resources; and shared Azure infrastructure in the resource group that hosts its stage (`rg-cmdemo1-nonprod` for tdd and uat, `rg-cmdemo1-prod` for prod). Pool slots belong to the tdd mirror. It drops deployments, interruptions, workloads, resources, probes, environment cards and drift of the other delivery stages.
  - **Where**: poller items are filtered before hashing and capture (`StateObservationPublisher`, `ObservedEventIntake`), so out-of-scope state is never stored; every normalized event is scoped again in `IntakeEventApplier` (live and rebuild), which covers webhooks and raw events captured before the scope existed. The raw intake table keeps every webhook as received, so a rebuild with a different scope is possible.
  - **Live hooks per instance**: tdd and uat poll (GitHub every 30 and 15 minutes, to share the token's quota with prod), keep one replica, archive to their own container (`raw-intake-archive-<env>`), and `deploy-twin.sh` registers their own GitHub repository hooks, Octopus subscription (`cmdemo1-digitaltwin-<env>`) and Event Grid subscription (`twin-observer-<env>`, nonprod group) with their own webhook secret. Hook registration matches a repository hook by the instance's host name, so one instance never takes over another's hook. prod is unchanged apart from the scope.
  - `/health` shows `mirrorStage`.
- **Trade-offs**:
  - Change chains and DORA in each instance only see their own stage's deployments: the prod twin's chains go work item, PR, build, release, prod. The cross-stage view is the three instances side by side.
  - Octopus webhook messages without an environment id get their stage from the message text (as before); a message naming no stage is kept everywhere.
  - Existing rows in the prod twin from tdd and uat leave only with a forced rebuild (`POST /api/admin/rebuild?force=true`), because the scoped shadow is intentionally not identical to the old live state.

## ADR-053: Pipeline Shape Changes Are Journaled as a Domain Event (#80 Slice 2)
- **Context**: #88 kept each system's shape changes in memory only (the last 20), and wrote nothing while the database was at its size cap. A restart lost them. #80 scope 3 asks for a shape change to be a domain event with its before/after diff and evidence.
- **Decision** (rules 1.6.0):
  - On a real change (not the first discovery, not an unchanged or incomplete rediscovery), `PipelineShapeService` hands the change to `IPipelineShapeChangeSink`. `JournalPipelineShapeChangeSink` captures one Twin fact `twin.pipeline.shape.changed` through `ObservedEventIntake`.
  - The fact: subject `pipeline-shape` and the system slug; key `pipeline-shape:{system}:{before}->{after}`, so rediscovering the same change never adds a row; the payload holds both fingerprints, the full difference count and at most 50 differences.
  - `SystemRouter` routes Twin `pipeline-shape` facts to the system in the subject. Rule `pipeline.shape` translates them into `PipelineShapeChanged`.
  - A failed capture is logged; the in-memory history keeps the change and discovery goes on.
- **Database size, cost kept flat**: no SKU change, no new table, column or index. A change is one row of a few KB, and shapes change a few times a week, so this adds well under 1 MB a year before journal archive and compaction (ADR-035) apply.
  - A larger tier or a separate store was rejected: either adds monthly cost.
  - Staying in memory was rejected: it loses the change on restart, which is what scope 3 fixes.
- **Trade-offs**: every domain event id changes with the version bump (ADR-040). Infrastructure per environment in the shape (scope 1) is slice 3.

## ADR-054: Infrastructure per Environment Is Part of the Pipeline Shape (#80 Slice 3)
- **Context**: #80 scope 1 asks for the shape to include the infrastructure each environment runs on, so adding or removing a resource is a shape change.
- **Decision**:
  - `AzurePipelineShapeSource` runs one Resource Graph query per discovery (every 6 hours): `resources` in the system's declared resource groups, `name`, `type` and `resourceGroup` only. It uses the twin's existing service principal; no new permission or SKU.
  - Each resource is placed in an environment by the platform's `azureStageRules` (ADR-050). A resource no rule matches goes under `defaultAzureStage`, and the shape's notes count those.
  - The shape gets `infrastructure`: per environment, `type/name` in lower case, sorted. An empty infrastructure leaves the fingerprint's canonical form unchanged, so shapes from before this change keep their fingerprints.
  - Without Azure credentials the source reports a complete, empty fragment with a note, so a twin without Azure still records a provisional baseline. A failed or paged read is incomplete and keeps the infrastructure found last time. A system in another subscription waits for its own connector (#78).
  - The comparer reports a removed resource as Medium and an added one as Info. A baseline approved before infrastructure was read has none, and is not compared on it; otherwise every resource would show as added. Re-approving the baseline brings infrastructure into the comparison.
- **Trade-offs**: the first discovery after deploy changes the live fingerprint once, which journals one `PipelineShapeChanged` (ADR-053) with no differences against a baseline without infrastructure. Resource Graph returns up to 1,000 rows per query; more is reported as incomplete.

## ADR-055: Every Twin Instance Mirrors All Environments of Every System It Watches (Supersedes ADR-052)
- **Context**: Jeffrey Palermo, Dec 5 2026: "Even if Tdd environment is Tdd, it should be pointed at a system's DevOps environment(or multiple systems). So it should track and mirror all environments of the system", and "a twin should be able to be configured to mirror multiple systems and not just one". ADR-052 (#110, #114) had made each instance keep only its own stage, so the tdd and uat twins never saw a prod deployment, change chains there could never reach Delivered, and the stalled-chain rule fired on changes that had in fact shipped. ADR-045 to ADR-047 already let one twin route facts to several systems on read, but every system shared one set of read models, so two systems' Octopus ids (`Deployments-1`, `Releases-1`) would overwrite each other.
- **Decision**:
  - **Where an instance runs is not what it watches.** `EnvironmentScope` and `Twin:MirrorStage` are deleted. Every instance (tdd, uat, prod) keeps every stage of every watched system. `Twin:EnvironmentName` only says where the instance itself runs. The Octopus stage of an event still comes from its environment id (the #114 fix): events are labelled with their stage, never filtered by it.
  - **Watched systems are configuration.** `Twin:Systems:Json` or `Twin:Systems:File` (ADR-046) lists the systems; the first is the primary. Each system has its own source mappings: GitHub org and repositories, Octopus server, space and projects, Azure subscription and resource groups, stages and pipelines. With nothing configured the twin watches `cmdemo1`, all environments. Only `cmdemo1` is configured live today; `docs/platforms/contoso.platform.json` is the second system in tests.
  - **One storage partition per system.** The primary system keeps the `dbo` tables. Every other system gets the same tables in its own SQL schema `twin_<slug>` (its own database file on SQLite), created from the EF model at startup (`SystemPartitionStores`). Read models, journal and change chains of two systems never share a row.
  - **Intake routes each fact to its system.** `IntakePartitioner` normalizes a raw event and splits its facts by the system that owns their repository, Octopus space and project, or Azure scope (`SystemRouter`). A record that names its system (`X-Twin-System`, or a connector instance bound to a system) goes there whole, state observations included. A webhook that as a whole belongs to another system is normalized again with that system's rules. Platform and unrecognized facts stay with the receiving (primary) system, where ADR-047 lists them. Every journal row carries `SystemId` (new nullable column; rows from before have none until a forced rebuild).
  - **System identity in every answer.** `/health` shows `deployStage`, `mirrorStage: "all"` and `watchedSystems` (id, name, environments). Every query endpoint, the dashboard state and every system-scoped MCP tool take an optional `system` (default the primary); an unknown system is 404 (API) or an error (MCP). Summaries, change chains, DORA, causal explanations, point-in-time state, environment comparisons and events carry `systemId`. The dashboard takes `?system=`. Alerts are evaluated per system from that system's chains; a non-primary system's deploy-failed and stalled alerts are keyed `<slug>:` and titled `[System name]`. `/api/systems` counts events and drift per partition.
  - **Every instance receives every event.** The Octopus subscriptions of all three instances (`Subscriptions-41`, `-42`, `-21`) have no environment or project filter. GitHub hooks are per instance on every non-archived repository (#114). Event Grid: `register-hooks.sh` now subscribes every instance to both resource groups (`twin-observer-<env>` on the nonprod and prod system topics), not only the group of its own stage.
- **Trade-offs and limits**:
  - The tdd and uat twins now hold as much as prod (each has its own small database); a forced rebuild (`POST /api/admin/rebuild?force=true`) is needed once per instance to bring back the rows ADR-052 dropped.
  - **Release replay check after a semantic change**: live state built under ADR-052 cannot equal a rebuild under ADR-055, so a plain replay check failed the first tdd deployment of 1.0.273 and Octopus reverted it. Journal rows from before ADR-055 name no system; `GET /api/admin/rebuild/semantics` counts them, and while any are left `replay-check.sh` makes pass 1 a forced rebuild that must swap with no failed raw events. Pass 2 must still be identical in every fingerprint, so a real replay defect still fails the release. Once every instance has been rebuilt, the count is zero and the check is back to its strict form. A filtered index (`IX_ObservedEvents_LegacyNoSystem`) keeps the count instant, and an unreadable count keeps the strict check. Since every instance now holds every stage, a full rebuild takes 20-30 minutes, and a Basic (5 DTU) database timed out on the uat rebuild's journal fingerprint (Deployments-61153). The twin databases stay on Basic (decided Nov 22, 2026), so the fix is query and index work, not a bigger tier: the fingerprint is one pass over a narrow covering index (`IX_ObservedEvents_Fingerprint`: `OccurredAt` including type, subject, key, chain and outcome) on the live, shadow and partition journals, with a 15-minute command timeout. `infra/main.bicep` only ever sets Basic 2 GB, and `deploy-twin.sh` never keeps or passes another tier. The prod database has been S0 since an operator scaled it on Nov 29 to recover a full database; the deploy leaves an off-Basic prod database untouched with a warning, because shrinking it needs a decision. On the shadow the index is built once replay has finished (one pass, about a minute), not maintained row by row during replay, which made the tdd rebuild of 1.0.292 run past 45 minutes. All-stage rebuilds on Basic took 36-50 minutes on Dec 5, so the replay check waits for each rebuild by the clock (`REPLAY_REBUILD_MINUTES`, default 75).
  - Non-primary partitions have no blob archive time travel or journal retention yet, and their rebuild re-applies their facts idempotently instead of swapping a shadow.
  - GitHub and Azure connector instances of a non-primary system journal into its partition but do not write its read models yet; Octopus instances do.
  - List endpoints (work items, deployments, drift) name the system only through the request's `system`.

## ADR-056: The Twin Stays in cmdemo1's Existing Resource Groups (#74; Supersedes ADR-049)
- **Context**: #74 planned a dedicated `rg-cmdemo1-twin`. Creating it needs subscription-scope rights and new role assignments that the deploy principal does not have. On Dec 5, 2026 (11:45 AM CT) Jeffrey decided: "Go ahead and use the existing CM demo one resource groups rather than creating new ones."
- **Decision**:
  - Every twin instance stays in **`rg-cmdemo1-nonprod`**: `cae-cmdemo1-twin`, `ca-cmdemo1-twin` (mirrors prod), `ca-cmdemo1-twin-tdd`, `ca-cmdemo1-twin-uat`, `sql-cmdemo1-twin-*` and its databases, the Key Vault, archive storage (which also holds the Octopus Terraform state), `sb-cmdemo1-twin` and `log-cmdemo1-twin`. The twin is an observer, so no instance lives in `rg-cmdemo1-prod`; that group holds only the Event Grid system topic that watches it.
  - `infra/main.bicep` deploys at resource-group scope into `resourceGroup()` and tags every resource `platform=clear-measure`, `purpose=digital-twin`, `system=cmdemo1` and `layer=platform-observer`. Names are unchanged.
  - Removed: `infra/twin-rg.bicep` (subscription scope), `twin-rg-access.bicep` (Contributor on the new group) and `twin-observed-reader.bicep` (Reader on the observed groups). The twin creates no resource group and no role assignment.
  - Defaults stay as they are: `TWIN_RESOURCE_GROUP`, `Twin.ResourceGroup` and the Terraform state group all resolve to `rg-cmdemo1-nonprod`.
- **Trade-offs**:
  - The twin's lifecycle, RBAC and cost stay tied to cmdemo1 nonprod. ADR-003's separate Container Apps environment still keeps it clear of the cmdemo1 deployment-stack deny assignments.
  - The deploy and runtime principal keeps Contributor on both cmdemo1 groups, so the "read only on cmdemo1" goal from #74 is not met. Narrowing it needs a role change, which is out of scope here.


## ADR-057: The Per-Merge tdd Replay Check Runs on a Bounded Window; the Full Double Rebuild Moves to uat
- **Context**: Every merge to `main` deploys to tdd, and tdd's verify ran the full replay check: two complete rebuilds of about 70k raw events. On the Basic SQL tier each rebuild takes 20–25 minutes, so the verify took 60–80 minutes. That held up every merge, and it outlived the GitHub job's one-hour Octopus OIDC token. On Dec 5, 2026 (6:19 PM CT) Jeffrey approved making the tdd check faster.
- **Decision**:
  - In tdd, replay check 2 is `POST /api/admin/replay-check?window=N` (default 2000, max 20000). It reads the newest N processed, not dead-lettered raw events and normalizes them twice with `IntakePartitioner`, the same path the intake and a rebuild use. The two passes must give identical facts (a sorted SHA-256 over every fact's system, keys, type, subject, time and payload), and every raw event must normalize. That is the determinism guarantee for the bounded set, and it fails the release if it breaks.
  - The response also says whether the primary system's facts in the window are already in the live journal (`journalComplete`, `missingFromJournal`). State observations are counted on their own, because journal compaction may fold them. For now a gap is a warning, not a failure. It becomes a failure once tdd has shown it at zero.
  - Replay check 1 (signed webhooks captured, processed and settled with no dead letters) is unchanged.
  - uat (`TWIN_ENVIRONMENT=uat`), or `REPLAY_MODE=full` anywhere, keeps the full double rebuild: pass 1 swaps with identical read models, and pass 2 is identical in every fingerprint. Every promotion to uat, and so to prod, still proves a full replay.
  - A nightly full rebuild from GitHub is not added. It would need the tdd API key in GitHub, and no new secrets are allowed. If a nightly run is wanted, it belongs in an Octopus runbook that uses the variables Octopus already holds.
- **Trade-offs**:
  - A merge to `main` no longer proves that a full rebuild reproduces the read models. A defect that only shows on older events, or only in projection rebuild (not normalization), is caught at the next uat promotion, not at merge.
  - The tdd verify drops from about an hour to a few minutes, so merges no longer queue behind it.

## ADR-058: uat (and Any Environment) Gates on the Bounded Replay Check; One Forced Semantic Rebuild First While Legacy Rows Remain (Rebuild Part Superseded by ADR-064)
- **Context**: ADR-057 kept the full double rebuild in uat. With every stage mirrored (ADR-055) on the Basic tier (decided Nov 22, 2026), the full double rebuild takes 75-105 minutes and saturates the database (97-100% DTU, bound by data reads). On Dec 5, 2026, uat failed it on SQL timeouts (Deployments-61153, -61156, -61167) while tdd passed it once in 104 minutes (Deployments-61164). Jeffrey chose to keep Basic and bound the uat check instead (Dec 5, 8:05 PM CT).
- **Decision**:
  - `replay-check.sh` runs the bounded check in every environment by default: tdd's window is 2000 raw events, uat's 5000. `REPLAY_MODE=full` keeps the full double rebuild as an operator run.
  - While journal rows from before ADR-055 remain (`/api/admin/rebuild/semantics`), the bounded check first runs one forced semantic rebuild, which must swap with no failed raw events. That includes rows written by a revert to an older build.
  - Journal compaction reads lifecycle candidates one UTC day per query, with longer command timeouts. A rebuild compacts from the start of history, and a single scan timed out at 5 minutes on a saturated Basic database.
  - prod's Verify step has no replay check. After a prod rollout, the operator runs the forced rebuild and the bounded check against prod.
- **Trade-offs**: A full replay is no longer proven at every promotion. A defect that only shows in projection rebuild of old events is caught by the forced semantic rebuild (which must replay every raw event without failure) or by an operator full run, not by the identical-twice comparison of the whole history.

## ADR-059: A Twin Config Reconciler Reads twin-config from the Twin Repository and Keeps the Last Good Revision (#77)
- **Context**: #77 asks for the twin's systems and connectors to be managed as code. `twin-config/` and its validator (#124) check a pull request. The running twin still had no view of which revision it follows, who added each system, or whether a bad revision was kept out.
- **Decision**:
  - `TwinConfigReconciler` runs two minutes after start and then every ten minutes. It can also be run on demand with `POST /api/admin/config/reconcile`.
  - `GitHubTwinConfigSource` reads the latest commit that touched `twin-config/` on the twin repository's default branch. At that commit it reads every `*.system.json` file and the platform file each one names. It takes the oldest commit for each system file as the revision that added it (the author and the commit time).
  - Every revision is validated with `TwinConfigValidator`.
    - A valid revision becomes the last good config. It is stored in the `twin-config` ingestion cursor, so it survives restarts, and it is compared with the systems the twin runs. The result is a plan: systems to add, to retire, and to keep.
    - An invalid revision is `rejected` with its problems, each naming the file and connector, and the last good config stays.
    - If GitHub cannot be read, the state is `unreachable` and the last good config stays.
  - `GET /api/config` shows the state, the last good revision, each system with the revision that added it, the plan, and any rejected revision.
- **Trade-offs**:
  - "Added by" is the commit author of the system file's first commit. For a squash merge, that is the pull request's author at the merge time, not the person who pressed merge.
  - In this slice the plan is reported, not yet applied. The next slices add retirement (stop observing, keep history readable) and the start of newly added systems.

## ADR-060: A System Removed from twin-config Is Retired at Once: No Longer Observed, History Kept (#77)
- **Context**: #77 says that when a merged change removes a system from the config, the twin stops observing it and its history stays readable as a retired system. The reconciler (ADR-059) already plans retirements.
- **Decision**:
  - `SystemLifecycle` holds the set of retired systems. The reconciler sets it from the last good config each time it runs. At startup it is set from the stored last good config, before the first poll. A system that is configured again is un-retired the same way.
  - A retired system's connectors stop polling and backfilling. They stay listed in connector health with the status `Retired`.
  - A retired system stays in the registry, in its partition and in every read model. `GET /api/systems` and the dashboard list it with `retired: true`, and its events, releases, drift and chains stay readable.
  - The primary system is never retired. A revision that drops it is rejected with a problem that names it, and the last good config stays. Ids that the registry does not know are ignored.
  - Webhooks that still arrive for a retired system are captured as raw events as before (nothing is lost). Removing the system's hooks is left to whoever removes the system.
- **Trade-offs**:
  - Retirement is in memory and is rebuilt from the stored last good config at each start. That costs nothing new in storage, but a twin with background workers off never applies it.
  - A newly added system still starts at the next deploy (next slice).

## ADR-061: A System Added to twin-config Starts with One Restart, Read from the Stored Last Good Config (#77)
- **Context**: #77 says that once a pull request adding a system is merged, the twin starts mirroring it without being redeployed. The system registry, the partitions and the connector instances are built once, at startup. Making all of them change at run time would touch most of the service.
- **Decision**:
  - The last good config (ADR-059) also stores each system's platform file.
  - At startup, `TwinConfigCursorReader` reads it before the service container is built. `TwinConfigReconciler.WithStoredSystems` adds the configured systems the deployment does not have, each built from its platform file with `PlatformDefinition.FromJson`, after the deployed systems, so the primary does not change. If anything fails (no stored config, an unreadable platform, a registry conflict), the twin starts with its deployed systems, and `GET /api/config` shows the reason under `startup`.
  - When a valid revision adds systems that do build, the reconciler stores the revision as `restartedFor` and stops the process once. Container Apps starts it again with the added systems, and their partitions are created at startup as usual. One restart per revision means a system that still does not start cannot cause a restart loop. `Twin:Config:RestartToApply=false` turns the restart off, and the system then starts at the next deploy.
  - A system file can say `"active": false`. The system stays in the config but is not started, and it is retired if it was running (ADR-060). `contoso` is marked inactive because it is an example system and must not start anywhere.
  - Configured systems still need their extra connector instances in deployment config (ADR-047) to poll with their own credentials. Until then, they are mirrored from the default connectors' facts that route to them.
- **Trade-offs**:
  - A restart drops in-flight work. Intake is durable (raw events and queues), so nothing is lost, but the twin is unavailable for a moment.
  - Startup makes one more short database read.

## ADR-062: twin-config Overrides Apply Without a Restart, and Each Revision Names Who Merged It (#77)
- **Context**: Two #77 acceptance criteria were still open. First, an override such as a 30-minute production health window must change when the twin reports a rollout. Second, the twin must show who merged the revision that added a system, not only who wrote the commit.
- **Decision**:
  - `TwinConfigSystem` carries `overrides.healthWindowMinutes`. The validator requires window overrides to be whole minutes from 1 to 1440.
  - `TwinOverrides` is a singleton that holds each system's health window from the last good config. The reconciler refreshes it on every run and at startup from the stored config.
  - `DomainEventQueryService` passes it to `DomainTranslator.Translate(healthWindows:)`. A system with an override is rolled out (and delivered) only after that many healthy minutes; other systems keep the 15-minute default. The translation is recomputed on each query, so a new value applies on the next query, with no restart.
  - `GitHubTwinConfigSource` asks GitHub for the merged pull request of each revision (`commits/{sha}/pulls`, then `pulls/{n}`). `TwinConfigRevision` gains `PullRequest` and `MergedBy`. A commit pushed directly, or one GitHub cannot answer for, keeps its author only.
  - `integrationBuild` and `correlationWindowMinutes` stay validated but are not applied yet. The integration build is discovered (#80), and the correlation window keeps its default.
- **Trade-offs**:
  - Changing the health window changes when rollouts already in the record are reported, because translation is recomputed from facts. This is intended: the config is the single source.
  - Each config read makes up to two more GitHub calls per revision.

## ADR-063: The Default System Is the Platform File in Git, Shipped with the App (#77)
- **Context**: #77 migration says `docs/platforms/cmdemo1.platform.json` becomes the first system entry and the built-in `PlatformDefinition.Cmdemo1()` default goes away. A twin started without `Twin:Platform` or `Twin:Systems` settings still took its system from C# code.
- **Decision**: The Api project embeds `docs/platforms/cmdemo1.platform.json`. `PlatformConfiguration.Load` uses it when no platform or systems setting exists, so the running twin's default system comes from the file in git and fails to start if the file is missing from the build. A test keeps the file and the code definition identical.
- **Trade-offs**: `PlatformDefinition.Cmdemo1()` and `PlatformDefinition.Default` stay in Core as the fixture that unit tests and normalizers use when a caller passes no system (about 90 uses, almost all tests). Removing them is a test refactor with no effect on the running twin, so it is not part of this change.

## ADR-064: Rebuilds Run Only as an Operator Maintenance Job; a Deploy or Revert Cancels a Running Rebuild (Supersedes the Rebuild Parts of ADR-057/058)
- **Context**: On Dec 6, 2026 the prod Verify step's forced semantic rebuild (ADR-058) replayed 574k raw events from 12 archived days and took 2 h 54 min on S0. While it ran, the next prod deploy waited out its 60-minute defer and failed, and the automatic revert failed the same way. Cancelling the Octopus task did not stop the rebuild, which runs inside the twin. A release path that a maintenance job can block, including its own revert, is not acceptable.
- **Decision**:
  - No deploy step starts a rebuild. `replay-check.sh` (Verify twin, every environment) runs the signed-webhook intake check and the bounded replay check (ADR-058) only. Journal rows from before ADR-055 are reported as a warning with a pointer to the maintenance job, and `REPLAY_MODE=full` is refused there. The GitHub deploy loses its `verify_rebuild` input.
  - Rebuilds are an operator job: `deploy/scripts/twin-rebuild.sh status|semantic|full|cancel`, run on demand by the "Twin maintenance" workflow (`workflow_dispatch`, one instance or all three). `semantic` is the forced rebuild that clears rows from before ADR-055; `full` is the former double rebuild. The workflow reads each instance's key from its container app, masked.
  - A deploy, and so a revert (a deploy of the previous release), is never blocked by a rebuild. `deploy-twin.sh` probes `/api/admin/rebuild/status`; if a rebuild is running it calls `/api/admin/rebuild/cancel`, waits up to `REBUILD_CANCEL_WAIT_SECONDS` (default 300) for it to stop, then deploys either way. This is safe: a rebuild writes only shadow tables, which a cancel discards, and the swap is one `ALTER SCHEMA … TRANSFER` transaction, so a cancel or a restart mid-swap rolls back and live state is untouched. Leftover shadow tables are dropped at startup.
  - A GitHub workflow was chosen over an Octopus runbook so the Octopus project's process (owned by cmdemo1-system, ADR in its repo) does not change.
- **Trade-offs**:
  - A rollout cancels a maintenance rebuild in progress, so long rebuilds should be run when no release is rolling out; the operator reruns it afterwards.
  - Releases are no longer proven by a full replay anywhere in the pipeline. The bounded check covers the newest raw events in each environment; the full replay is an operator check.

## ADR-065: The Raw Archive Keeps a Bounded Window (`Twin:Retention:ArchiveDays`, 2 Days on Every Twin)
- **Context**: Raw archive day files were never deleted. By Dec 6, 2026 prod's archive held 13 day files (Nov 21–Dec 5, about 480k raw events), against about 2 on tdd and uat, whose archives started later. Prod's forced semantic rebuild replayed 574k raw events and ran 2 h 54 min on S0, and the 12 archive days were most of it. ADR-064 moves rebuilds out of the release path; this bounds how long one takes.
- **Decision**:
  - `RetentionOptions.ArchiveDays` (`Twin__Retention__ArchiveDays`, Bicep `retentionArchiveDays`, default 2 on every twin) is the raw archive's window. The daily retention run (and `POST /api/admin/retention/run`) deletes day files older than today (UTC) minus that many days, oldest first, one blob per call, after it has moved old SQL rows to the archive day by day in chunked deletes as before. 0 keeps every file. The report lists `archiveDaysDeleted` and `archiveKeptFrom`. A second run deletes nothing.
  - Retention holds the maintenance lock, so it never deletes a file while a rebuild is replaying it.
  - `IRawIntakeArchive.DeleteDayAsync` and `IArchiveFiles.DeleteAsync` are the only deletes; the container's 7-day blob soft delete keeps a deleted day recoverable for a week.
- **Trade-offs**:
  - A rebuild now replays only the raw horizon (the kept archive days plus SQL). Read models older than it are not reproduced, so an unforced rebuild aborts with differences and a forced one keeps only the horizon. The history backfill re-reads older Octopus and GitHub history afterwards, and the event journal and its archive (ADR-035) keep every normalized fact.
  - Raw payloads older than the window are gone after soft delete expires. Webhook bodies cannot be re-fetched from the source; polled sources can.

## ADR-066: A Reconciliation Backfill Re-Reads Octopus History, Idempotently, So Every Twin Holds the Same Change Chains
- **Context**: After ADR-055 every twin mirrors every environment, but each had been filtering to its own environment before. A poll reads only the newest page of each Octopus list (60 deployments, 50 releases, 50 interruptions, 50 audit events), so deployments older than that page were never recorded on the twins that had filtered them out. On Dec 6, 2026, 35 of the newest 100 change chains differed between tdd, uat and prod, mostly older dashboard, ui and system releases missing their other environments. A poll also recorded a deployment of a release older than the release page with the release id as its version.
- **Decision**:
  - `POST /api/admin/backfill/history?days=N` (default 14, at most 60; `wait=false` and `GET /api/admin/backfill/history/status`, detached from the caller) opens a `HistoryBackfillWindow` and runs the full backfill of the Octopus and GitHub connectors. Inside the window, Octopus pages its deployments, releases, deploy tasks, interruptions and audit events (100 a page, at most 50 pages, 200 for audit events) back to the window's start. Everything else is the poll's own code: deliveries and releases are state upserts that publish only changed content, and audit events are deduped by idempotency key, so a run can be repeated safely and a second run publishes nothing new.
  - Every poll reads, by id, the releases its deployments name that are not on the release page (at most 40 a poll, cached in the process), so a delivery always carries its version and a later poll cannot flip it back.
  - The "Twin maintenance" workflow runs it (`history-backfill`) on one twin or all three.
- **Trade-offs**:
  - A run reads more of Octopus: about 15 pages per list for 14 days at current volume. It is an operator job, not a poll.
  - Webhook-only facts from before a twin's raw horizon cannot be re-read; only polled sources are reconciled.
  - The first live backfill (1.0.340, Dec 6, 2026) made the Octopus stages of all chains equal on tdd, uat and prod, but 35 of the newest 100 chains still differed in their WorkItem and PullRequest stages: prod had seen those pull requests as they merged, while tdd and uat read only the newest 15 a repository. Inside a history window the GitHub backfill therefore also pages each repository's pull requests (GraphQL, 50 a page, newest update first, at most 20 pages) back to the window's start and publishes them as the poll's own `SourceChangeSnapshot` upserts; a chain's work item follows from its pull request's linked issue.
  - Octopus answered 429 to the first live backfill on tdd (Dec 6, 2026). Every Octopus read now waits and retries on 429 (Retry-After, else 5, 10, 20, 40 s; 5 tries), and history pages are 300 ms apart, so the backfill slows down instead of failing.


## ADR-067: Journal Retention Runs One Day per Operator Call, Never Moves Its Mark Back, and Can Reorganize the Journal's Pages
- **Context**: On Dec 6, 2026 the journal was over its 250 MB budget on uat (351 MB, 93,453 rows) and prod (495 MB, 53,719 rows); tdd was at 196 MB. uat's archived-through mark had stood at Nov 26 since at least Dec 5. Every scheduled run archived the same one-row day (Nov 25) as its backlog day, set the mark to the start of the next day it found (the same Nov 26), and reported days left over, so Nov 26 to Dec 6 were never compacted (66,558 GitHub lifecycle rows, against 13,460 on tdd). Prod's mark was current (Dec 6), yet the state, drift and lifecycle payloads it keeps add up to about 75 MB of the 495 MB. Compaction deletes most rows of a day, but SQL Server keeps their pages until the indexes are reorganized.
- **Decision**:
  - `POST /api/admin/journal-retention/run?maxDays=1` caps the backlog days of a call (late days keep their scheduled budget). `reorganize=true` reorganizes every journal index after the call, one at a time (`ALTER INDEX … REORGANIZE WITH (LOB_COMPACTION = ON)`, online, 20 min each; work finished before a timeout is kept). The before and after MB are in the report, and a failure there is reported, never fatal. `GET /api/admin/journal-retention/status` follows a detached run. Both run inside the shared maintenance lock; a call made while another job holds it is skipped and says so.
  - The backlog only considers days from the mark's own day on. A day before the mark is a late day, and archiving it as the backlog is what left uat's mark in place. The mark never moves back: a run that gets no further leaves it where it was.
  - Every report carries `archivedThroughBefore`, `archivedThroughAfter` and `target`, so a mark that stops moving shows in one call.
  - The "Twin maintenance" workflow runs it (`journal-retention`, `calls` one-day calls, then `reorganize`) through `deploy/scripts/journal-retention.sh`. That script retries a skipped call and stops early when no backlog is left.
- **Trade-offs**:
  - Reorganizing reads and rewrites the journal's pages. On S0 and Basic that saturates IO for minutes, so it is an operator choice and scheduled runs never do it.
  - Each subject's newest state observation stays in SQL by design (pipeline runs and artifacts are subjects too), so the floor of the journal grows with the number of subjects, not days. If prod is still over budget after reorganizing, that floor is the next thing to bound.

## ADR-068: Weekly Journal Compaction Runs as an Octopus Runbook of the Twin's Own Project
- **Context**: On Dec 6, 2026 ADR-067's operator job brought every journal under its 250 MB budget, (tdd 196.4 to 155.1 MB, uat 351.3 to 136.3 MB, prod 509.3 to 197.4 MB), and on prod the reorganize did most of the work (491.7 to 197.4 MB). Prod keeps about 50 MB of headroom, and compaction leaves half-empty pages behind again. Jeffrey approved a weekly run (Dec 6, 18:22 CT).
- **Decision**:
  - The twin's project (Projects-1121) has a runbook, "Journal compaction", in tdd, uat and prod. One Bash step runs `deploy/scripts/journal-retention.sh 30 true`: one day per call until no backlog is left, then reorganize. It then runs `deploy/scripts/raw-retention.sh`.
  - Both scripts are embedded in the step at apply time (base64, so Octopus substitutes nothing in them), so the runbook needs no package.
  - The step signs in with the project's `Azure.*` variables and reads the instance's API key from its container app into a variable, never printed.
  - Every call honors the maintenance lock. A call that stays skipped after 4 tries, an error, or a failed reorganize fails the run with a message naming the environment.
  - Three scheduled triggers run it on Sundays, in Central time (`Central Standard Time`, which follows daylight saving): tdd 02:45, uat 03:15, prod 03:45. The gaps let tdd prove each week's run first. The times stay clear of cmdemo1-system's schedules (the hourly health report at :36 and the Sunday restore test at 04:36 CT) and of working-hours deploys.
  - The runbook, its process and its triggers belong to `deploy/octopus/terraform` (runbook.tf), applied by the octopus-config workflow. That workflow publishes a snapshot after every apply, because a schedule runs the published snapshot. The project and its deployment process stay with cmdemo1-system `octopus/twin.tf`, and nothing outside Projects-1121 changes.
  - The "Twin maintenance" workflow (`journal-retention`, `raw-retention`) stays the manual fallback. Its `raw-retention` now runs the same `raw-retention.sh`.
- **Also**: the twin's former own lifecycle (`octopusdeploy_lifecycle.twin`, unused since #77) was deleted outside this module by Dec 6, 2026. It is now a `removed` block (destroy = false), so the apply forgets it instead of recreating a space-level object.
- **Trade-offs**:
  - The scripts in a published snapshot are the ones from the last octopus-config apply, not from the newest twin release. A change to either script reaches the schedule when that workflow next applies (it runs on changes under `deploy/octopus/terraform` or by dispatch).
  - A deploy that restarts the instance mid-run fails that week's run (its status calls fail), and the next Sunday catches up. Archiving is verified per day, so nothing is lost.

## ADR-069: A Bounded Journal Payload Keeps the Keys the Translation Reads
- **Context**: Validating a real dashboard change (PR to tdd, uat and prod) on Dec 6, 2026 showed that every GitHub build step translated as "build step 'job 146375985524'" with step kind `other` and no build id, and that builds carried no pull request, workflow name or duration. `JournalPayload.Bound` (commit 9816d25, Nov 22) replaces any source payload over 4,096 characters with a stub, and GitHub `workflow_job`, `workflow_run` and `check_run` deliveries are 5 to 25 KB. `ObservedFactKeys.Extract` read those keys from the journaled payload, so for each large fact it found nothing. A build-step metrics check over 4,096 characters was dropped from translation entirely, and a build's step coverage was never computed.
- **Decision**: `Bound` reads the keys (`FactKeys`) from the original payload before it drops it and writes them into the stub as a `keys` member (null members left out). `ObservedFactKeys.Extract` returns the stub's keys when the payload is a stub. Payloads at or under the bound, state observations and the raw intake table are unchanged, and a stub without keys gives no keys.
- **Consequences**: Journal rows written after this change translate with names, build ids, pull requests, durations and metrics. A stub adds about 150 to 400 bytes. Rows written earlier keep their old stubs until a rebuild from the raw table writes them again (the raw table keeps 2 days).

## ADR-070: Cost Floor: Warning-Level Logs, a 1 GB Daily Cap, Hourly Probes, and Release-Proving tdd, uat and staging Twins
- **Context**: On Dec 9, 2026 Jeffrey asked for the cmdemo1 Azure bill to be as low as possible. log-cmdemo1-twin was the largest cost of the system (about 25 GB of console logs a week, USD 56 a week), mostly EF Core SQL command text and HttpClient request lines at Information. The twin probed every watched app every 45 seconds, so those apps never scaled to zero, and the tdd, uat and staging twins kept one replica each to mirror every environment live (ADR-055).
- **Decision**: Console logs default to Warning (Microsoft.Hosting.Lifetime stays Information); errors and warnings are kept. log-cmdemo1-twin has a 1 GB daily ingestion cap. The health probe of the watched apps runs once an hour (`Twin__ProbeIntervalSeconds=3600`). `mirrorEnvironment` defaults to false and deploy-twin.sh passes false unless `TWIN_MIRROR_ENVIRONMENT=true`: tdd, uat and staging prove releases only (no background workers, polling or live webhooks) and scale to zero, and their deploy removes the hooks an earlier mirroring release registered (scripts/unregister-hooks.sh). prod is unchanged: one replica, it mirrors every environment.
- **Consequences**: Information-level logs are no longer in Log Analytics; above 1 GB in a day, the rest of the day's logs are dropped. The apps' health in the twin is at most an hour old between events. The tdd, uat and staging twins show no live state; the first call after idle waits for a cold start (deploy-twin.sh already allows 150 s). Setting `TWIN_MIRROR_ENVIRONMENT=true` brings live mirroring back for an instance.
