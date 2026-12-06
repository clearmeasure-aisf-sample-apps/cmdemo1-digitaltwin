using DigitalTwin.Application.Configuration;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Application.Pipelines;
using System.Globalization;
using System.Reflection;
using DigitalTwin.Api.Auth;
using DigitalTwin.Api.Realtime;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Core.Ports;
using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Services;
using DigitalTwin.Application.Workers;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using Microsoft.AspNetCore.Mvc;
using DigitalTwin.Core.Systems;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Api.Endpoints;

public static class TwinApiEndpoints
{
    /// <summary>ADR-055: a <c>system</c> the twin does not watch.</summary>
    private static IResult UnknownSystem(string? system) => Results.NotFound(new { error = $"No mirrored system '{system}'." });

    private static object JournalStatus(JournalRetentionService journal)
        => new { running = journal.Running, progress = journal.Progress, lastReport = journal.LastReport, lastError = journal.LastError };

    public static void MapTwinEndpoints(this WebApplication app)
    {
        var platform = app.Services.GetRequiredService<PlatformDefinition>();
        // Health checks for Container Apps & probes
        // ADR-055: every instance mirrors every environment of every watched system. deployStage is only where this
        // instance itself runs (tdd, uat or prod of the twin's own pipeline); mirrorStage "all" replaces ADR-052's single stage.
        var registry = app.Services.GetRequiredService<SystemRegistry>();
        var deployStage = app.Configuration["Twin:EnvironmentName"] is { Length: > 0 } stageName ? stageName : null;
        var watchedSystems = registry.Systems
            .Select(s => new { id = s.SystemSlug, name = s.SystemName, environments = s.Stages.Select(st => st.Name).ToList() })
            .ToList();
        app.MapGet("/health", () => Results.Ok(new
        {
            status = "Healthy",
            service = platform.TwinServiceName,
            version = BuildVersion,
            deployStage,
            mirrorStage = "all",
            watchedSystems
        }));
        app.MapGet("/_healthcheck", () => Results.Text("Healthy\n"));

        // Public dashboard hydration + SignalR/SSE stream + public summary/graph
        app.MapGet("/api/dashboard/state", async (DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetDashboardStateAsync(asOf, ct)));

        // Platform view (#79): every mirrored system at a glance, and one system's recent events. Public like the dashboard
        // state; repositories, Octopus and Azure addresses stay on the keyed /api/systems.
        app.MapGet("/api/dashboard/systems", async (SystemQueryService systems, CancellationToken ct)
            => Results.Ok(await systems.GetDashboardSystemsAsync(ct)));

        app.MapGet("/api/dashboard/systems/{systemId}/events", async (string systemId, SystemQueryService systems, CancellationToken ct)
            => await systems.GetDashboardSystemEventsAsync(systemId, ct) is { } events
                ? Results.Ok(events)
                : Results.NotFound(new { error = $"No mirrored system '{systemId}'." }));

        // Connector health for the dashboard (#78): public like the platform view, without scopes or error text.
        app.MapGet("/api/dashboard/connectors", (ConnectorHost connectors)
            => Results.Ok(connectors.GetHealth().Select(DashboardConnector.From).ToList()));

        app.MapGet("/api/twin/summary", async (DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetSummaryAsync(asOf, ct)))
            .AddEndpointFilter(TwinKeyAuth.ValidateOptionalTwinKey());

        app.MapGet("/api/twin/graph", async (DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetGraphAsync(asOf, ct)))
            .AddEndpointFilter(TwinKeyAuth.ValidateOptionalTwinKey());

        app.MapGet("/api/reconciliation/status", (ReconciliationService reconciliation) => Results.Ok(reconciliation.LastReport is { } r
            ? new { r.FinishedAt, r.DriftCount, r.ErrorCount, checks = r.Checks.Count, drifted = r.Checks.Where(c => c.Error is null && !c.InSync).Select(c => $"{c.Source} {c.Name} ({c.Scope})").ToList() }
            : null));

        // Public like the dashboard: what changed per environment between two instants (from the event journal).
        app.MapGet("/api/environments/compare", async (DateTimeOffset from, DateTimeOffset? to, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.CompareAsync(from, to, ct)));

        // Public like the dashboard: sizes and budgets only.
        app.MapGet("/api/storage", async (StorageReadout readout, CancellationToken ct) => Results.Ok(await readout.GetAsync(detail: false, ct)));

        app.MapGet("/api/alerts/status", (AlertService alerts) =>
        {
            var snapshot = alerts.Snapshot();
            return Results.Ok(new { snapshot.SinkEnabled, snapshot.LastEvaluatedAt, active = snapshot.Active.Count, critical = snapshot.Active.Count(a => a.Severity == "critical"), titles = snapshot.Active.Select(a => a.Title).Take(5).ToList() });
        });

        app.MapGet("/api/intake/status", async (string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetIntakeQueueAsync(ct)));

        app.MapGet("/api/stream", async (HttpContext context, RealtimeEventPublisher publisher, CancellationToken ct) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            var (subId, reader) = publisher.SubscribeSse();
            try
            {
                await context.Response.WriteAsync(": connected\n\n", ct);
                await context.Response.Body.FlushAsync(ct);

                await foreach (var msg in reader.ReadAllAsync(ct))
                {
                    await context.Response.WriteAsync($"event: {msg.EventName}\ndata: {msg.PayloadJson}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // client disconnected
            }
            finally
            {
                publisher.UnsubscribeSse(subId);
            }
        });

        // Protected Query & Admin API (requires X-Twin-Key: TWIN_API_KEY)
        var protectedApi = app.MapGroup("/api")
            .AddEndpointFilter(TwinKeyAuth.RequireTwinKey());

        // Multi-system (#79): the platform view and per-system questions.
        protectedApi.MapGet("/systems", async (SystemQueryService systems, CancellationToken ct)
            => Results.Ok(await systems.ListSystemsAsync(ct)));

        protectedApi.MapGet("/systems/{systemId}/events", async (string systemId, DateTimeOffset? since, string? stage, int? limit, SystemQueryService systems, CancellationToken ct)
            => await systems.GetSystemEventsAsync(systemId, since, stage, limit ?? 100, ct) is { } events
                ? Results.Ok(events)
                : Results.NotFound(new { error = $"No mirrored system '{systemId}'." }));

        protectedApi.MapGet("/platform/events", async (DateTimeOffset? since, string? stage, int? limit, SystemQueryService systems, CancellationToken ct)
            => Results.Ok(await systems.GetPlatformEventsAsync(since, stage, limit ?? 50, ct)));

        protectedApi.MapGet("/platform/unrecognized", async (DateTimeOffset? since, int? limit, SystemQueryService systems, CancellationToken ct)
            => Results.Ok(await systems.GetUnrecognizedEventsAsync(since, limit ?? 100, ct)));

        // Domain events (#75): journal facts translated into each system's language.
        protectedApi.MapGet("/domain-events", async (DateTimeOffset? since, string? system, string? deployable, string? stage, string? type, int? limit, DomainEventQueryService domain, CancellationToken ct)
            => Results.Ok(await domain.QueryAsync(since, system, deployable, stage, type, limit ?? 100, ct)));

        protectedApi.MapGet("/domain-events/{id}", async (string id, DateTimeOffset? since, DomainEventQueryService domain, CancellationToken ct)
            => await domain.ExplainAsync(id, since, ct) is { } explained
                ? Results.Ok(explained)
                : Results.NotFound(new { error = $"No domain event '{id}' in the window; pass an earlier since." }));

        protectedApi.MapGet("/translation/unrecognized", async (DateTimeOffset? since, string? system, int? limit, DomainEventQueryService domain, CancellationToken ct)
            => Results.Ok(await domain.GetUnrecognizedAsync(since, system, limit ?? 100, ct)));

        protectedApi.MapGet("/translation/rules", () => Results.Ok(DomainEventQueryService.GetRules()));

        // Discovered pipeline shapes and pipeline drift (#80).
        protectedApi.MapGet("/pipeline-shapes", (PipelineShapeService shapes) => Results.Ok(shapes.List()));

        protectedApi.MapGet("/pipeline-shapes/{systemId}", (string systemId, PipelineShapeService shapes)
            => shapes.Get(systemId) is { } view ? Results.Ok(view) : Results.NotFound(new { error = $"No mirrored system '{systemId}'." }));

        protectedApi.MapGet("/pipeline-shapes/{systemId}/baseline-candidate", (string systemId, PipelineShapeService shapes)
            => shapes.BaselineCandidate(systemId) is { } candidate
                ? Results.Ok(candidate)
                : Results.NotFound(new { error = $"No discovered shape for '{systemId}' yet." }));

        protectedApi.MapPost("/admin/pipeline-shapes/discover", async (string? system, PipelineShapeService shapes, CancellationToken ct) =>
        {
            await shapes.DiscoverAsync(system, ct);
            return Results.Ok(shapes.List());
        });

        // Connector instances and their health (#78).
        protectedApi.MapGet("/connectors", (ConnectorHost connectors) => Results.Ok(connectors.GetHealth()));

        protectedApi.MapGet("/events", async (
            DateTimeOffset? since,
            DateTimeOffset? until,
            DateTimeOffset? asOf,
            EventSourceKind? source,
            string? pipeline,
            string? stage,
            string? eventType,
            int? limit,
            string? system, SystemViews views,
            CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.QueryEventsAsync(since, until ?? asOf, source, pipeline, stage, eventType, limit ?? 100, ct)));

        protectedApi.MapGet("/pipelines", async (DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct) =>
        {
            if (views.Queries(system) is not { } queries)
            {
                return UnknownSystem(system);
            }
            var summary = await queries.GetSummaryAsync(asOf, ct);
            return Results.Ok(summary.Pipelines);
        });

        protectedApi.MapGet("/pipelines/{id}", async (string id, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct) =>
        {
            if (views.Queries(system) is not { } queries)
            {
                return UnknownSystem(system);
            }
            var summary = await queries.GetSummaryAsync(asOf, ct);
            var pipeline = summary.Pipelines.FirstOrDefault(p => p.Definition.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return pipeline is null ? Results.NotFound() : Results.Ok(pipeline);
        });

        protectedApi.MapGet("/environments/{env}", async (string env, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct) =>
        {
            if (views.Queries(system) is not { } queries)
            {
                return UnknownSystem(system);
            }
            var stage = await queries.GetEnvironmentAsync(env, asOf, ct);
            return stage is null ? Results.NotFound() : Results.Ok(stage);
        });

        protectedApi.MapGet("/drift", async (bool? includeResolved, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetDriftAsync(includeResolved ?? false, asOf, ct)));

        protectedApi.MapGet("/workitems", async (string? column, string? worker, int? limit, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetWorkItemsAsync(column, worker, limit ?? 100, asOf, ct)));

        protectedApi.MapGet("/deployments", async (string? stage, string? deployable, int? limit, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetDeploymentsAsync(stage, deployable, limit ?? 100, asOf, ct)));

        protectedApi.MapGet("/metrics", async (int? windowDays, string? stage, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetMetricsAsync(windowDays ?? 7, stage ?? queries.ProductionStage, asOf, ct)));

        protectedApi.MapGet("/explain", async (string q, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.ExplainItemAsync(q, asOf, ct)));

        protectedApi.MapGet("/change-chains", async (string? q, int? limit, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetChangeChainsAsync(q, limit ?? 20, asOf, ct)));

        protectedApi.MapGet("/alerts", (AlertService alerts) => Results.Ok(alerts.Snapshot()));

        protectedApi.MapPost("/admin/alerts/evaluate", async (AlertService alerts, CancellationToken ct) => Results.Ok(await alerts.EvaluateAsync(ct)));

        protectedApi.MapPost("/admin/alerts/test", async (AlertService alerts, CancellationToken ct) => Results.Ok(await alerts.SendTestAsync(ct)));

        protectedApi.MapGet("/dora", async (int? windowDays, string? deployable, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetChainDoraAsync(windowDays ?? 28, deployable, asOf, ct)));

        protectedApi.MapGet("/reconciliation", (ReconciliationService reconciliation)
            => Results.Ok(reconciliation.LastReport is { } report ? report : new { message = "No reconciliation has run yet; POST /api/admin/reconciliation/run." }));

        protectedApi.MapPost("/admin/reconciliation/run", async (ReconciliationService reconciliation, CancellationToken ct)
            => Results.Ok(await reconciliation.RunAsync(ct)));

        protectedApi.MapGet("/config-changes", async (DateTimeOffset? since, int? limit, DateTimeOffset? asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetConfigChangesAsync(since, limit ?? 50, asOf, ct)));

        protectedApi.MapGet("/state-at", async (DateTimeOffset asOf, string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetStateAtAsync(asOf, ct)));

        // Full rebuild of the journal and every read model from the raw intake store.
        // Refuses (Aborted) when the raw store cannot reproduce every live row, unless force=true.
        protectedApi.MapPost("/admin/rebuild", async (bool? wait, bool? force, IntakeRebuildService rebuild, StorageReadout storage) =>
        {
            // Budget guard: a rebuild builds a shadow copy beside the live tables; refuse when that would not fit (force overrides).
            if (force != true && !rebuild.IsRunning)
            {
                var readout = await storage.Refresh();
                if (!readout.Rebuild.WithinBudget)
                {
                    return Results.Conflict(new
                    {
                        error = $"A rebuild would peak at {readout.Rebuild.ProjectedPeakMb} MB, over the {readout.Rebuild.BudgetMb} MB budget. Archive the journal first (POST /api/admin/journal-retention/run) or pass force=true.",
                        readout.Rebuild
                    });
                }
            }
            var running = rebuild.StartOrJoin(force ?? false);
            return wait == false ? Results.Accepted("/api/admin/rebuild/status", rebuild.GetStatus()) : Results.Ok(await running);
        });

        // Raw intake retention: archive whole days older than the window (default Twin:Retention:Days), then prune SQL.
        protectedApi.MapPost("/admin/retention/run", async (double? olderThanDays, bool? wait, RawIntakeRetentionService retention) =>
        {
            var running = retention.StartOrJoin(olderThanDays is null ? null : Math.Max(0, olderThanDays.Value));
            return wait == false ? Results.Accepted("/api/admin/storage", new { running = retention.Running }) : Results.Ok(await running);
        });

        // Journal retention: archive whole days (age or size budget), checkpoint them, compact SQL (ADR-035).
        // ADR-067: maxDays caps the backlog days of this call (1 = one day per call); reorganize gives compacted pages back.
        protectedApi.MapPost("/admin/journal-retention/run", async (double? olderThanDays, int? maxDays, bool? reorganize, bool? wait, JournalRetentionService journal) =>
        {
            var request = new JournalRetentionRequest(olderThanDays is null ? null : Math.Max(0, olderThanDays.Value), maxDays is null ? null : Math.Max(1, maxDays.Value), reorganize == true);
            var running = journal.StartOrJoin(request);
            return wait == false
                ? Results.Accepted("/api/admin/journal-retention/status", JournalStatus(journal))
                : Results.Ok(await running);
        });
        protectedApi.MapGet("/admin/journal-retention/status", (JournalRetentionService journal) => Results.Ok(JournalStatus(journal)));

        protectedApi.MapGet("/admin/storage", async (bool? detail, RawIntakeRetentionService retention, JournalRetentionService journalRetention, IRawIntakeArchive archive, IRawIntakeStore rawStore, ITwinStore store, StorageReadout readout, CancellationToken ct) =>
        {
            var days = await archive.ListDaysAsync(ct);
            // The health gate reads this right after a deploy: journal figures come from the background readout, never awaited here.
            var storage = detail == true ? await readout.GetAsync(detail: true, ct) : readout.Cached;
            if (detail != true)
            {
                _ = readout.Refresh();
            }
            return Results.Ok(new
            {
                database = await store.GetDatabaseUsageAsync(ct),
                rawIntake = await rawStore.GetStatsAsync(ct),
                journal = storage?.Journal,
                rebuild = storage?.Rebuild,
                readoutAt = storage?.At,
                readoutTimingsMs = storage?.TimingsMs,
                archive = new { enabled = archive.IsEnabled, location = archive.Location, days = days.Count, oldestDay = days.Count > 0 ? days[0] : (DateOnly?)null, newestDay = days.Count > 0 ? days[^1] : (DateOnly?)null },
                retention = new { running = retention.Running, lastReport = retention.LastReport, lastError = retention.LastError },
                journalRetention = new { running = journalRetention.Running, lastReport = journalRetention.LastReport, lastError = journalRetention.LastError }
            });
        });

        protectedApi.MapGet("/admin/rebuild/preflight", async (RebuildPreflight preflight, CancellationToken ct)
            => Results.Ok(await preflight.RunAsync(ct)));

        // ADR-055: live state written under the old semantics (journal rows that name no system) cannot equal a rebuild under
        // the new ones; the replay check forces its first pass while any are left, then requires identical passes as usual.
        protectedApi.MapGet("/admin/rebuild/semantics", async (ITwinStore store, CancellationToken ct) =>
        {
            var legacy = await store.CountJournalRowsWithoutSystemAsync(ct);
            return Results.Ok(new { legacyJournalRows = legacy, semanticRebuildRequired = legacy > 0 });
        });

        // #77, ADR-059: the twin's GitOps config: last good revision, its systems and who added them, and the plan against this twin.
        protectedApi.MapGet("/config", async (TwinConfigReconciler reconciler, CancellationToken ct) => Results.Ok(await reconciler.GetStatusAsync(ct)));
        protectedApi.MapPost("/admin/config/reconcile", async (TwinConfigReconciler reconciler, CancellationToken ct) => Results.Ok(await reconciler.RunAsync(ct)));

        // ADR-057: the per-release replay check on a bounded window (newest raw events normalized twice, facts in the journal).
        protectedApi.MapPost("/admin/replay-check", async (int? window, BoundedReplayCheck check, CancellationToken ct)
            => Results.Ok(await check.RunAsync(window ?? BoundedReplayCheck.DefaultWindow, ct)));

        protectedApi.MapPost("/admin/rebuild/cancel", (IntakeRebuildService rebuild)
            => Results.Ok(new { cancelled = rebuild.Cancel() }));

        protectedApi.MapGet("/admin/rebuild/status", (IntakeRebuildService rebuild) => Results.Ok(rebuild.GetStatus()));

        // Re-poll every source now (publishes state observations through the intake).
        protectedApi.MapPost("/admin/backfill", async (IBackfillCoordinator backfill, CancellationToken ct)
            => Results.Ok(await backfill.RebuildAllAsync("manual-admin-backfill", ct)));

        // Reconciliation backfill (ADR-066): Octopus history back `days` days plus GitHub's full backfill. Idempotent; detached.
        protectedApi.MapPost("/admin/backfill/history", async (int? days, bool? wait, HistoryBackfillService history) =>
        {
            var running = history.StartOrJoin(days ?? 14);
            return wait == false
                ? Results.Accepted("/api/admin/backfill/history/status", new { running = history.Running })
                : Results.Ok(await running);
        });

        protectedApi.MapGet("/admin/backfill/history/status", (HistoryBackfillService history)
            => Results.Ok(new { running = history.Running, lastReport = history.LastReport, lastError = history.LastError }));

        protectedApi.MapGet("/intake", async (string? system, SystemViews views, CancellationToken ct)
            => views.Queries(system) is not { } queries ? UnknownSystem(system) : Results.Ok(await queries.GetIntakeQueueAsync(ct)));

        protectedApi.MapGet("/admin/deadletters", async (int? limit, IDeadLetterAdmin deadLetters, CancellationToken ct)
            => Results.Ok(await deadLetters.ListAsync(limit ?? 100, ct)));

        protectedApi.MapPost("/admin/deadletters/replay", async (
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DeadLetterReplayRequest? request,
            IDeadLetterAdmin deadLetters,
            CancellationToken ct) =>
        {
            var replayed = await deadLetters.ReplayAsync(request?.Ids, ct);
            return Results.Ok(new { replayed });
        });

        protectedApi.MapPost("/admin/rebuild-from-raw", async (IntakeRebuildService rebuild) => Results.Ok(await rebuild.StartOrJoin()));

        protectedApi.MapPost("/admin/register-hooks", async (
            string? publicBaseUrl,
            IOptions<TwinHostOptions> options,
            IGitHubSyncService gitHub,
            IOctopusSyncService octopus,
            IAzureSyncService azure,
            CancellationToken ct) =>
        {
            var baseUrl = string.IsNullOrWhiteSpace(publicBaseUrl) ? options.Value.TwinPublicUrl : publicBaseUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return Results.BadRequest(new { error = "TWIN_PUBLIC_URL or publicBaseUrl query parameter required." });
            }

            var ghHooks = await gitHub.EnsureWebhooksRegisteredAsync(baseUrl, ct);
            var octoHook = await octopus.EnsureSubscriptionRegisteredAsync(baseUrl, ct);
            var azHook = await azure.TryEnsureEventGridSubscriptionsAsync(baseUrl, ct);
            return Results.Ok(new { baseUrl, github = ghHooks, octopus = octoHook, azure = azHook });
        });

        app.MapGet("/llms.txt", (HttpContext ctx) =>
        {
            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return Results.Text(BuildLlmsTxt(baseUrl, platform), "text/plain; charset=utf-8");
        });
    }

    private static readonly string BuildVersion =
        typeof(TwinApiEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";

    private static string BuildLlmsTxt(string baseUrl, PlatformDefinition platform)
    {
        return string.Create(CultureInfo.InvariantCulture, $$"""
            # cmdemo1-digitaltwin — Platform DevOps Digital Twin

            Platform: {{platform.PlatformName}}
            Observed System: {{platform.SystemSlug}} ({{platform.SystemName}})
            GitOps Repository: https://github.com/{{platform.GitHub.Org}}/{{platform.GitHub.SystemRepository}}
            Octopus Space: {{platform.Octopus.Url}}/app#/{{platform.Octopus.SpaceId}} ({{platform.Octopus.SpaceSlug}})

            ## Architecture Intent
            This digital twin sits ONE LEVEL ABOVE cmdemo1 (it observes cmdemo1 and is not a cmdemo1 deployable).
            Hierarchy: Platform > System (cmdemo1) > Pipelines > DeploymentStages (tdd, uat, prod, pool) > HostingBoundaries > Workloads/Revisions/AzureResources.
            Every webhook and poller observation is durably captured in a raw intake table plus a Wolverine queue (transactional outbox) before it is acknowledged, then applied idempotently by a separate processor.

            ## Authentication
            - Dashboard (`/`, `/api/dashboard/state`, `/api/dashboard/systems`, `/api/dashboard/systems/{id}/events`, `/api/twin/summary`, `/api/twin/graph`, `/llms.txt`) is public read.
            - Protected Query API and MCP endpoints require header `X-Twin-Key: <TWIN_API_KEY>` (or `Authorization: Bearer <TWIN_API_KEY>`).

            ## REST Endpoints
            - GET {{baseUrl}}/api/twin/summary — System summary, pipelines, stages, DORA metrics, active drift, ingestion cursors
            - GET {{baseUrl}}/api/twin/graph — Typed entity & relationship graph (Platform -> System -> Pipelines -> Stages -> Workloads)
            - GET {{baseUrl}}/api/events?since=&until=&source=&pipeline=&stage=&limit= — Append-only normalized CloudEvents/CDEvents journal [X-Twin-Key]
            - GET {{baseUrl}}/api/systems — Every mirrored system: repositories, pipelines, Octopus space, Azure scope, production versions [X-Twin-Key]
            - GET {{baseUrl}}/api/systems/{systemId}/events?since=&stage=&limit= — One system's events only [X-Twin-Key]
            - GET {{baseUrl}}/api/platform/events?since=&stage=&limit= — Events grouped by system, plus the twin's own [X-Twin-Key]
            - GET {{baseUrl}}/api/platform/unrecognized?since=&limit= — Events no mirrored system claims (kept, never dropped) [X-Twin-Key]
            - GET {{baseUrl}}/api/domain-events?since=&system=&deployable=&stage=&type=&limit= — Domain events in each system's language (WorkItemOpened, BuildFailed, DeploymentSucceeded, ReleasePromoted, RolledOut with confidence, ChangeDelivered, StageUnhealthy/StageRecovered, UnrecognizedInfrastructureChange, ...); terminal builds and deployments carry stepCoverage (expected vs actual steps) and step metrics [X-Twin-Key]
            - GET {{baseUrl}}/api/domain-events/{id}?since= — One domain event with its evidence facts [X-Twin-Key]
            - GET {{baseUrl}}/api/translation/unrecognized?since=&system=&limit= — Infrastructure changes no translation rule explains (kept, never dropped) [X-Twin-Key]
            - GET {{baseUrl}}/api/translation/rules — Active translation rule set, its version and the domain event catalog [X-Twin-Key]
            - GET {{baseUrl}}/api/pipeline-shapes — Every system's discovered pipeline shape: environments in order, builds, release projects, pipeline drift counts [X-Twin-Key]
            - GET {{baseUrl}}/api/pipeline-shapes/{systemId} — One system's shape, approved baseline, pipeline drift (e.g. "Prod sign-off gate removed") and recent shape changes [X-Twin-Key]
            - GET {{baseUrl}}/api/pipeline-shapes/{systemId}/baseline-candidate — The current shape as baseline JSON to commit (Twin:PipelineBaselines); committing it is the approval [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/pipeline-shapes/discover?system= — Rediscover now (read-only calls to GitHub and Octopus) [X-Twin-Key]
            - GET {{baseUrl}}/api/connectors — Every connector instance (GitHub, Octopus, Azure, probes) with its system, scope and health [X-Twin-Key]
            - GET {{baseUrl}}/api/pipelines — Pipeline definitions, stage versions, latest CI runs, open PRs [X-Twin-Key]
            - GET {{baseUrl}}/api/environments/{env} — Stage details (tdd|uat|prod|pool), workloads, revisions, probes, drift [X-Twin-Key]
            - GET {{baseUrl}}/api/drift?includeResolved=false — Desired vs observed drift findings [X-Twin-Key]
            - GET {{baseUrl}}/api/workitems?column=&worker=&limit= — GitHub Project 679 work items and bot/team flow [X-Twin-Key]
            - GET {{baseUrl}}/api/deployments?stage=&deployable=&limit= — Octopus releases, deployments, sign-offs, guided failures [X-Twin-Key]
            - GET {{baseUrl}}/api/metrics?windowDays=7&stage=prod — DORA 5-metric delivery scorecard [X-Twin-Key]
            - GET {{baseUrl}}/api/explain?q=<issue|pr|version|sha|task> — Causal trace across work -> PR -> build -> release -> deploy -> runtime [X-Twin-Key]
            - GET {{baseUrl}}/api/change-chains?q=<issue|pr|sha|version|release>&limit=&asOf= — Change chains: work item -> PR -> build -> RC -> Octopus release -> tdd -> uat -> prod with stage timings and failures [X-Twin-Key]
            - GET {{baseUrl}}/api/environments/compare?from=&to= — Before/after: versions and revisions per environment, Azure resources added/removed, drift and board changes between two instants (public)
            - GET {{baseUrl}}/api/alerts — Active alerts (deploy failures, stalled changes, dead letters, reconciliation drift) and recently sent ones [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/alerts/test — Send a test alert to the configured webhook (Twin:Alerts:WebhookUrl; off when empty) [X-Twin-Key]
            - GET {{baseUrl}}/api/dora?windowDays=28&deployable=&asOf= — DORA keys from change chains: deployment frequency, lead time, change failure rate, time to restore, with performance bands [X-Twin-Key]
            - GET {{baseUrl}}/api/reconciliation — Latest daily comparison of the twin against GitHub and Octopus: drifted checks with what the twin is missing [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/reconciliation/run — Reconcile now (drifted repositories and Octopus are refreshed) [X-Twin-Key]
            - GET {{baseUrl}}/api/config-changes?since=&limit=&asOf= — Octopus deployment process, variable, project, trigger and runbook changes [X-Twin-Key]
            - GET {{baseUrl}}/api/state-at?asOf=<ISO-8601> — Time travel: versions per environment, Azure resources, board columns and drift at that instant [X-Twin-Key]
            - GET {{baseUrl}}/api/intake — Durable intake queue: depth, oldest pending age, dead letters, transport [X-Twin-Key]
            - GET {{baseUrl}}/api/admin/deadletters — Dead-lettered intake messages [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/deadletters/replay — Replay dead letters (all, or ids in the JSON body) [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/rebuild[?force=true&wait=false] — Rebuild the journal and ALL read models from the raw history into shadow tables without pausing intake (the shadow journal is compacted to the archive boundary); swaps them in atomically only when the read models match live (or force); refuses with 409 when the projected peak exceeds Twin:Storage:RebuildPeakBudgetMb (force overrides) [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/retention/run[?olderThanDays=&wait=false] — Archive whole days of processed raw events to Blob Storage, then prune them from SQL [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/journal-retention/run[?olderThanDays=&maxDays=1&reorganize=true&wait=false] — Archive whole journal days to Blob with end-of-day state checkpoints, then compact SQL; maxDays caps the days per call, reorganize gives compacted pages back (ADR-067) [X-Twin-Key]
            - GET {{baseUrl}}/api/admin/journal-retention/status — The running journal retention pass (progress) and the last report [X-Twin-Key]
            - GET {{baseUrl}}/api/storage — Database MB against its cap, raw intake and journal sizes, archive days, and the projected rebuild peak against its budget (public)
            - GET {{baseUrl}}/api/admin/storage[?detail=true] — Database usage, raw intake counts, journal composition (detail: payload MB per kind), archive days, last retention run [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/backfill/history?days=14&wait=false — Reconciliation backfill: Octopus history back that many days and GitHub's full backfill; idempotent (status: GET /api/admin/backfill/history/status) [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/rebuild/cancel — Stop a running rebuild; its shadow tables are discarded and live state is untouched [X-Twin-Key]
            - GET {{baseUrl}}/api/admin/rebuild/preflight — What a rebuild would produce versus the live read models, per kind [X-Twin-Key]
            - GET {{baseUrl}}/api/config — Twin config (#77): last good revision, its systems with the revision that added each, and the add/retire plan [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/config/reconcile — Read and validate the latest twin-config revision now [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/replay-check[?window=2000] — Bounded replay check (ADR-057): the newest processed raw events normalized twice must give identical facts, already in the journal [X-Twin-Key]
            - GET {{baseUrl}}/api/admin/rebuild/semantics — Journal rows from before ADR-055 (no system); the replay check forces its first pass while any are left [X-Twin-Key]
            - POST {{baseUrl}}/api/admin/backfill — Re-poll GitHub, Octopus, Azure and probes now [X-Twin-Key]

            ## Time Travel
            Every read endpoint above (summary, graph, dashboard state, pipelines, environments, drift, workitems, deployments, metrics, explain, change-chains) accepts `asOf=<ISO-8601>`
            and answers from the state reconstructed from the event journal at that instant. State history starts at the first state observation.

            ## MCP Server (Streamable HTTP)
            Endpoint: {{baseUrl}}/mcp (requires `X-Twin-Key` header)
            Tools: get_summary, get_alerts, get_dora_metrics, get_change_chain, get_config_changes, get_reconciliation, get_state_at, query_events, get_environment, get_drift, get_pipeline, explain_item, get_intake_queue (read tools accept `asOf`), list_systems, get_system_events, get_unrecognized_events, get_connector_health, query_domain_events, explain_domain_event, get_unrecognized_changes, get_pipeline_shape, get_pipeline_drift
            """);
    }
}

public sealed record DeadLetterReplayRequest(Guid[]? Ids);
